using Aspire.Hosting.ApplicationModel;

namespace AspireLocalAI;

/// <summary>
/// Marks a local model server whose model health check was registered by
/// <see cref="LocalAIResourceBuilderExtensions.WithModelHealthCheck{T}"/>, so that a repeated call on the same resource
/// does not register a second health check under the same key.
/// </summary>
internal sealed record ModelHealthCheckAnnotation : IResourceAnnotation;
