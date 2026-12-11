using System.Globalization;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;

namespace AspireLocalAI;

/// <summary>
/// Extension methods for adding and configuring local LLM resources in an Aspire AppHost.
/// </summary>
public static class LocalAIResourceBuilderExtensions
{
    /// <summary>
    /// Adds an Ollama container resource to the application model.
    /// </summary>
    /// <param name="builder">The distributed application builder.</param>
    /// <param name="name">Resource name.</param>
    /// <param name="port">Optional host port to bind the HTTP endpoint to; a random port is used when <see langword="null"/>.</param>
    /// <returns>A resource builder for further configuration.</returns>
    public static IResourceBuilder<OllamaResource> AddOllama(
        this IDistributedApplicationBuilder builder,
        string name,
        int? port = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        if (port is { } p)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(p, nameof(port));
            ArgumentOutOfRangeException.ThrowIfGreaterThan(p, 65535, nameof(port));
        }

        var resource = new OllamaResource(name);

        var resourceBuilder = builder.AddResource(resource)
            .WithImage(LocalAIContainerImageTags.OllamaImage)
            .WithImageRegistry(LocalAIContainerImageTags.OllamaRegistry)
            .WithImageTag(LocalAIContainerImageTags.OllamaTag)
            .WithHttpEndpoint(
                port: port,
                targetPort: OllamaResource.DefaultPort,
                name: OllamaResource.PrimaryEndpointName);

        // Not ResourceReadyEvent: the health check stays Degraded until the pull finishes, so waiting for Ready deadlocks.
        // The orchestrator awaits subscribers before starting the container, so the pull runs in a background task.
        builder.Eventing.Subscribe<ResourceEndpointsAllocatedEvent>(resource, (evt, eventToken) =>
        {
            var services = evt.Services;
            var stopping = services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
            // The helper reports its own failures as resource state, so the returned task is intentionally not awaited.
            _ = PullModelsWhenRunningAsync(resource, services, stopping);
            return Task.CompletedTask;
        });

        return resourceBuilder;
    }

    // Pulls can run for many minutes on large models, so no request timeout; cancellation comes from the app lifetime.
    private static readonly HttpClient PullClient = new() { Timeout = Timeout.InfiniteTimeSpan };

    private static readonly TimeSpan PullReadyTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan PullRetryInterval = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Waits for the Ollama container to be running, pulls the declared models that are missing, and then restores the
    /// resource state that was shown before the pull. A failed pull is published as an error state instead of being
    /// thrown, because nothing awaits this task.
    /// </summary>
    private static async Task PullModelsWhenRunningAsync(OllamaResource resource, IServiceProvider services, CancellationToken ct)
    {
        if (resource.Models.Count == 0)
        {
            return;
        }

        var notifications = services.GetRequiredService<ResourceNotificationService>();

        try
        {
            await notifications.WaitForResourceAsync(resource.Name, KnownResourceStates.Running, ct).ConfigureAwait(false);

            var value = await resource.PrimaryEndpoint.GetValueAsync(ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"Endpoint of Ollama resource '{resource.Name}' is not allocated.");
            var endpoint = new Uri(value);

            var previousState = notifications.TryGetCurrentState(resource.Name, out var current)
                ? current.Snapshot.State
                : null;

            // Status callbacks come from the puller's sync Action; every publish is kept and awaited before the restore.
            var publishes = new List<Task>();
            void ReportStatus(string text) =>
                publishes.Add(notifications.PublishUpdateAsync(resource, s => s with
                {
                    State = new ResourceStateSnapshot(text, KnownResourceStateStyles.Info),
                }));

            await OllamaServerProbe.WaitUntilReachableAsync(endpoint, PullClient, PullReadyTimeout, PullRetryInterval, ct)
                .ConfigureAwait(false);

            await OllamaModelPuller.PullMissingAsync(endpoint, resource.Models, PullClient, ReportStatus, ct)
                .ConfigureAwait(false);

            await Task.WhenAll(publishes).ConfigureAwait(false);

            if (publishes.Count > 0)
            {
                await notifications.PublishUpdateAsync(resource, s => s with { State = previousState }).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // App is shutting down; nothing to report.
        }
        catch (Exception ex)
        {
            await notifications.PublishUpdateAsync(resource, s => s with
            {
                State = new ResourceStateSnapshot($"Model pull failed: {ex.Message}", KnownResourceStateStyles.Error),
            }).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Adds a vLLM container resource serving a single model to the application model.
    /// </summary>
    /// <param name="builder">The distributed application builder.</param>
    /// <param name="name">Resource name.</param>
    /// <param name="modelName">Hugging Face model id, e.g. <c>Qwen/Qwen2.5-7B-Instruct</c>.</param>
    /// <param name="port">Optional host port to bind the HTTP endpoint to; must be in the range 1–65535 when specified.</param>
    /// <returns>A resource builder for further configuration.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="name"/> or <paramref name="modelName"/> is null, empty or whitespace.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="port"/> is outside the range 1–65535.</exception>
    public static IResourceBuilder<VllmResource> AddVllm(
        this IDistributedApplicationBuilder builder,
        string name,
        string modelName,
        int? port = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);

        if (port is { } p)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(p, nameof(port));
            ArgumentOutOfRangeException.ThrowIfGreaterThan(p, 65535, nameof(port));
        }

        var resource = new VllmResource(name, modelName);

        return builder.AddResource(resource)
            .WithImage(LocalAIContainerImageTags.VllmImage)
            .WithImageRegistry(LocalAIContainerImageTags.VllmRegistry)
            .WithImageTag(LocalAIContainerImageTags.VllmTag)
            .WithHttpEndpoint(
                port: port,
                targetPort: VllmResource.DefaultPort,
                name: VllmResource.PrimaryEndpointName)
            .WithArgs("--model", modelName);
    }

    /// <summary>
    /// Declares a model that must be present on the server. For Ollama the model is pulled on startup
    /// and the resource is not reported healthy until the pull completes.
    /// </summary>
    /// <typeparam name="T">Resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="modelName">Model tag.</param>
    /// <returns>The same builder for chaining.</returns>
    /// <exception cref="InvalidOperationException">
    /// Thrown for <see cref="VllmResource"/>, which serves exactly the model passed to <see cref="AddVllm"/>.
    /// </exception>
    public static IResourceBuilder<T> WithModel<T>(this IResourceBuilder<T> builder, string modelName)
        where T : ContainerResource, ILocalModelServer
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);

        if (builder.Resource is OllamaResource ollama)
        {
            ollama.AddModel(modelName);
        }
        else if (builder.Resource is VllmResource)
        {
            throw new InvalidOperationException(
                $"vLLM resource '{builder.Resource.Name}' serves exactly the model passed to AddVllm; " +
                $"WithModel('{modelName}') is not supported. Create a separate vLLM resource for another model.");
        }

        return builder.WithAnnotation(new ModelAnnotation(modelName));
    }

    /// <summary>
    /// Mounts a persistent volume for downloaded model weights so they survive container restarts.
    /// </summary>
    /// <typeparam name="T">Resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="name">Optional volume name; derived from the resource name when <see langword="null"/>.</param>
    /// <returns>The same builder for chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is non-null but empty or whitespace.</exception>
    public static IResourceBuilder<T> WithDataVolume<T>(this IResourceBuilder<T> builder, string? name = null)
        where T : ContainerResource, ILocalModelServer
    {
        ArgumentNullException.ThrowIfNull(builder);

        if (name is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
        }

        var targetPath = GetDataMountPath(builder.Resource);
        ThrowIfDataPathAlreadyMounted(builder.Resource, targetPath);

        return builder.WithVolume(name ?? $"{builder.Resource.Name}-data", targetPath, isReadOnly: false);
    }

    /// <summary>
    /// Mounts a host directory over the model data path so weights already on the host (for example
    /// <c>~/.ollama</c> from a native Ollama install or <c>~/.cache/huggingface</c>) are reused without a re-download.
    /// </summary>
    /// <remarks>
    /// For Ollama, a read-only mount prevents model pulls: the mount is applied as given, and a model declared with
    /// <see cref="WithModel{T}"/> that is not already present on the host will fail to pull. Read-only is not checked
    /// against declared models because <see cref="WithModel{T}"/> may be called after this method.
    /// </remarks>
    /// <typeparam name="T">Resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="source">Absolute path of the host directory to mount.</param>
    /// <param name="isReadOnly">When <see langword="true"/>, the container cannot write to the mounted directory.</param>
    /// <returns>The same builder for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="source"/> is <see langword="null"/>, empty, or whitespace.</exception>
    /// <exception cref="InvalidOperationException">
    /// The resource already mounts something at its data path, for example via <see cref="WithDataVolume{T}"/>.
    /// </exception>
    public static IResourceBuilder<T> WithDataBindMount<T>(this IResourceBuilder<T> builder, string source, bool isReadOnly = false)
        where T : ContainerResource, ILocalModelServer
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(source);

        var targetPath = GetDataMountPath(builder.Resource);
        ThrowIfDataPathAlreadyMounted(builder.Resource, targetPath);

        return builder.WithBindMount(source, targetPath, isReadOnly);
    }

    private static string GetDataMountPath(IResource resource) => resource switch
    {
        OllamaResource => OllamaResource.DataMountPath,
        VllmResource => VllmResource.DataMountPath,
        _ => throw new InvalidOperationException(
            $"No data mount path is known for resource type '{resource.GetType().Name}'."),
    };

    private static void ThrowIfDataPathAlreadyMounted(IResource resource, string targetPath)
    {
        if (resource.Annotations.OfType<ContainerMountAnnotation>().Any(mount => mount.Target == targetPath))
        {
            throw new InvalidOperationException(
                $"Resource '{resource.Name}' already mounts a volume or bind mount at '{targetPath}'. " +
                "Use either WithDataVolume or WithDataBindMount for the model data path, not both.");
        }
    }

    /// <summary>
    /// Passes a Hugging Face token to the vLLM container as <c>HF_TOKEN</c> and <c>HUGGING_FACE_HUB_TOKEN</c>, which
    /// gated models (for example Llama, Gemma and Mistral checkpoints) need in order to download. The parameter is
    /// referenced rather than copied, so its value stays secret in the application model and the publish manifest.
    /// A later call replaces the earlier token.
    /// </summary>
    /// <param name="builder">The vLLM resource builder.</param>
    /// <param name="token">Parameter holding the token, typically created with <c>AddParameter(name, secret: true)</c>.</param>
    /// <returns>The same builder for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> or <paramref name="token"/> is null.</exception>
    public static IResourceBuilder<VllmResource> WithHuggingFaceToken(
        this IResourceBuilder<VllmResource> builder,
        IResourceBuilder<ParameterResource> token)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(token);

        // The environment callback is registered once and reads the current annotation when the container is started.
        var isFirstRequest = !builder.Resource.Annotations.OfType<HuggingFaceTokenAnnotation>().Any();
        builder.WithAnnotation(new HuggingFaceTokenAnnotation(token.Resource), ResourceAnnotationMutationBehavior.Replace);

        if (isFirstRequest)
        {
            var resource = builder.Resource;
            builder.WithEnvironment(context => ApplyHuggingFaceToken(resource, context.EnvironmentVariables));
        }

        return builder;
    }

    private static void ApplyHuggingFaceToken(IResource resource, IDictionary<string, object> environment)
    {
        var token = resource.Annotations.OfType<HuggingFaceTokenAnnotation>().LastOrDefault();
        if (token is null)
        {
            return;
        }

        environment["HF_TOKEN"] = token.Token;
        environment["HUGGING_FACE_HUB_TOKEN"] = token.Token;
    }

    /// <summary>
    /// Requests GPU passthrough for the container (equivalent to <c>--gpus</c> in Docker). A later call replaces the
    /// earlier request. For Ollama with <see cref="GpuVendor.Amd"/>, an image tag is switched to its ROCm variant
    /// (<c>latest</c> becomes <c>rocm</c>, <c>X</c> becomes <c>X-rocm</c>); switching back to NVIDIA reverts that change.
    /// </summary>
    /// <typeparam name="T">Resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="vendor">GPU vendor to target.</param>
    /// <param name="count">Number of devices, or <see langword="null"/> for all. Must be <see langword="null"/> for AMD.</param>
    /// <returns>The same builder for chaining.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="vendor"/> is unknown, or <paramref name="count"/> is less than 1.</exception>
    /// <exception cref="ArgumentException"><paramref name="count"/> is non-null for <see cref="GpuVendor.Amd"/>, because device nodes cannot be counted.</exception>
    public static IResourceBuilder<T> WithGpu<T>(
        this IResourceBuilder<T> builder,
        GpuVendor vendor = GpuVendor.Nvidia,
        int? count = null)
        where T : ContainerResource, ILocalModelServer
    {
        ArgumentNullException.ThrowIfNull(builder);

        if (!Enum.IsDefined(vendor))
        {
            throw new ArgumentOutOfRangeException(nameof(vendor), vendor, "Unknown GPU vendor.");
        }

        if (count is { } c)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(c, 1, nameof(count));
        }

        if (vendor == GpuVendor.Amd && count is not null)
        {
            throw new ArgumentException("AMD device nodes cannot be counted; pass null to expose all of them.", nameof(count));
        }

        // The runtime-args callback is registered once and reads the current GpuAnnotation when the container is started.
        var isFirstRequest = !builder.Resource.Annotations.OfType<GpuAnnotation>().Any();
        builder.WithAnnotation(new GpuAnnotation(vendor, count), ResourceAnnotationMutationBehavior.Replace);

        if (isFirstRequest)
        {
            var resource = builder.Resource;
            builder.WithContainerRuntimeArgs(context => AddGpuRuntimeArgs(resource, context.Args));
        }

        if (builder.Resource is OllamaResource)
        {
            ApplyOllamaRocmTag(builder, vendor);
        }

        return builder;
    }

    private static void AddGpuRuntimeArgs(IResource resource, IList<object> args)
    {
        var gpu = resource.Annotations.OfType<GpuAnnotation>().LastOrDefault();
        if (gpu is null)
        {
            return;
        }

        string[] runtimeArgs = gpu.Vendor switch
        {
            GpuVendor.Nvidia => ["--gpus", gpu.Count is null ? "all" : gpu.Count.Value.ToString(CultureInfo.InvariantCulture)],
            GpuVendor.Amd => ["--device", "/dev/kfd", "--device", "/dev/dri"],
            _ => throw new ArgumentOutOfRangeException(nameof(gpu), gpu.Vendor, "Unknown GPU vendor."),
        };

        foreach (var arg in runtimeArgs)
        {
            args.Add(arg);
        }
    }

    /// <summary>
    /// Switches the Ollama image tag to its ROCm variant for AMD, and reverts a switch made here when the vendor is NVIDIA.
    /// A tag that the user pinned to a ROCm variant, or that was changed after the switch, is left alone.
    /// </summary>
    private static void ApplyOllamaRocmTag<T>(IResourceBuilder<T> builder, GpuVendor vendor)
        where T : ContainerResource
    {
        var resource = builder.Resource;
        var currentTag = resource.Annotations.OfType<ContainerImageAnnotation>().LastOrDefault()?.Tag;
        var applied = resource.Annotations.OfType<OllamaRocmTagAnnotation>().LastOrDefault();

        if (vendor == GpuVendor.Amd)
        {
            if (currentTag is null || currentTag.EndsWith(LocalAIContainerImageTags.OllamaRocmTag, StringComparison.Ordinal))
            {
                return;
            }

            var rocmTag = currentTag == LocalAIContainerImageTags.OllamaTag
                ? LocalAIContainerImageTags.OllamaRocmTag
                : $"{currentTag}-rocm";

            builder.WithImageTag(rocmTag);
            builder.WithAnnotation(new OllamaRocmTagAnnotation(currentTag, rocmTag), ResourceAnnotationMutationBehavior.Replace);
        }
        else if (applied is not null && currentTag == applied.AppliedTag)
        {
            builder.WithImageTag(applied.OriginalTag);
            resource.Annotations.Remove(applied);
        }
    }

    /// <summary>
    /// Registers a health check that verifies the server responds and all declared models are loaded.
    /// Calling this again on the same resource is a no-op; options passed to later calls are ignored.
    /// </summary>
    /// <typeparam name="T">Resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="options">Optional health check tuning.</param>
    /// <returns>The same builder for chaining.</returns>
    public static IResourceBuilder<T> WithModelHealthCheck<T>(
        this IResourceBuilder<T> builder,
        LocalAIHealthCheckOptions? options = null)
        where T : ContainerResource, ILocalModelServer
    {
        ArgumentNullException.ThrowIfNull(builder);

        options ??= new();
        options.Validate();

        // Idempotent: a second registration would reuse the same key and fail when the HealthCheckService is built.
        if (builder.Resource.Annotations.OfType<ModelHealthCheckAnnotation>().Any())
        {
            return builder;
        }

        builder.WithAnnotation(new ModelHealthCheckAnnotation());

        var key = $"{builder.Resource.Name}_model_check";
        var isOllama = builder.Resource is OllamaResource;

        // Resolved at check time so the endpoint and model list reflect the final application model.
        async Task<Uri?> ResolveEndpointAsync(CancellationToken ct)
        {
            var value = await builder.Resource.PrimaryEndpoint.GetValueAsync(ct).ConfigureAwait(false);
            return value is null ? null : new Uri(value);
        }

        // Single instance per registration: the warm-up flag must outlive individual check runs.
        var check = new Lazy<LocalModelHealthCheck>(() => new LocalModelHealthCheck(
            ResolveEndpointAsync,
            builder.Resource.Models,
            options,
            SharedProbeClient,
            isOllama));

        builder.ApplicationBuilder.Services.AddHealthChecks().Add(new HealthCheckRegistration(
            key,
            _ => check.Value,
            failureStatus: null,
            tags: null));

        return builder.WithHealthCheck(key);
    }

    private static readonly HttpClient SharedProbeClient = new();

    /// <summary>
    /// Enables OpenTelemetry export from the server into the Aspire dashboard (metrics: tokens/sec,
    /// queue depth, loaded models; traces: per-request spans where the backend supports them).
    /// </summary>
    /// <typeparam name="T">Resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <returns>The same builder for chaining.</returns>
    public static IResourceBuilder<T> WithOpenTelemetry<T>(this IResourceBuilder<T> builder)
        where T : ContainerResource, ILocalModelServer
    {
        return builder.WithOpenTelemetry(new LocalAIOpenTelemetryOptions());
    }

    /// <summary>
    /// Enables OpenTelemetry export from the server into the Aspire dashboard, using the given identity and signal options.
    /// Calling this again on the same resource is a no-op; options passed to later calls are ignored.
    /// </summary>
    /// <typeparam name="T">Resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="options">Service name, signal toggles and extra resource attributes.</param>
    /// <returns>The same builder for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> or <paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="options"/> fails <see cref="LocalAIOpenTelemetryOptions.Validate"/>.</exception>
    public static IResourceBuilder<T> WithOpenTelemetry<T>(
        this IResourceBuilder<T> builder,
        LocalAIOpenTelemetryOptions options)
        where T : ContainerResource, ILocalModelServer
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();

        // Idempotent: a second call would otherwise add duplicate OTLP env vars and CLI args.
        if (builder.Resource.Annotations.OfType<OpenTelemetryAnnotation>().Any())
        {
            return builder;
        }

        builder.WithAnnotation(new OpenTelemetryAnnotation());
        builder.WithOtlpExporter();
        builder.WithEnvironment("OTEL_SERVICE_NAME", options.ServiceName ?? builder.Resource.Name);

        if (options.ResourceAttributes.Count > 0)
        {
            var attributes = string.Join(',', options.ResourceAttributes.Select(kv => $"{kv.Key}={Uri.EscapeDataString(kv.Value)}"));

            // WithOtlpExporter already sets OTEL_RESOURCE_ATTRIBUTES (service.instance.id), so append rather than replace.
            // The existing value may be a non-string expression, in which case the result is composed as a ReferenceExpression.
            builder.WithEnvironment(context =>
            {
                context.EnvironmentVariables.TryGetValue("OTEL_RESOURCE_ATTRIBUTES", out var existing);
                context.EnvironmentVariables["OTEL_RESOURCE_ATTRIBUTES"] = existing switch
                {
                    null or string { Length: 0 } => attributes,
                    string current => $"{current},{attributes}",
                    IValueProvider => ComposeWithValueProvider(existing, attributes),
                    _ => $"{Convert.ToString(existing, CultureInfo.InvariantCulture)},{attributes}",
                };
            });
        }

        if (!options.EnableTraces)
        {
            builder.WithEnvironment("OTEL_TRACES_EXPORTER", "none");
        }

        if (!options.EnableMetrics)
        {
            builder.WithEnvironment("OTEL_METRICS_EXPORTER", "none");
        }

        if (builder.Resource is VllmResource && options.EnableTraces)
        {
            // vLLM takes its trace endpoint from --otlp-traces-endpoint, so the OTLP endpoint injected
            // by WithOtlpExporter is mirrored into a variable the arg callback can read.
            object? tracesEndpoint = null;

            builder.WithEnvironment("VLLM_OTEL_TRACES_ENABLED", "1");
            builder.WithEnvironment(context =>
            {
                if (context.EnvironmentVariables.TryGetValue("OTEL_EXPORTER_OTLP_ENDPOINT", out var endpoint))
                {
                    tracesEndpoint = endpoint;
                    context.EnvironmentVariables["OTEL_EXPORTER_OTLP_TRACES_ENDPOINT"] = endpoint;
                }
            });
            builder.WithArgs(context =>
            {
                if (tracesEndpoint is not null)
                {
                    context.Args.Add("--otlp-traces-endpoint");
                    context.Args.Add(tracesEndpoint);
                }
            });
        }

        return builder;
    }

    /// <summary>
    /// Appends a literal comma-separated suffix to a value provider, keeping the provider so it is resolved at run time.
    /// </summary>
    private static ReferenceExpression ComposeWithValueProvider(object existing, string suffix)
    {
        var expression = new ReferenceExpressionBuilder();
        expression.AppendValueProvider(existing, null);
        expression.AppendLiteral($",{suffix}");
        return expression.Build();
    }
}

/// <summary>GPU vendors supported by <see cref="LocalAIResourceBuilderExtensions.WithGpu{T}"/>.</summary>
public enum GpuVendor
{
    /// <summary>NVIDIA via the NVIDIA Container Toolkit.</summary>
    Nvidia,

    /// <summary>AMD via ROCm.</summary>
    Amd,
}
