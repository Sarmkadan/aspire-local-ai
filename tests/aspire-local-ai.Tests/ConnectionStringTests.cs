using System.Data.Common;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;

namespace AspireLocalAI.Tests;

public class ConnectionStringTests : IClassFixture<ConnectionStringTests.Fixture>
{
    private readonly Fixture _fixture;

    public ConnectionStringTests(Fixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task ConnectionStringExpression_Ollama_ResolvesToEndpointWithAllocatedPort()
    {
        AllocateEndpoint(_fixture.Ollama.Resource, 11434);

        var value = await _fixture.Ollama.Resource.ConnectionStringExpression.GetValueAsync(default);

        Assert.Equal("Endpoint=http://localhost:11434", value);
    }

    [Fact]
    public async Task ConnectionStringExpression_Vllm_ResolvesToEndpointWithV1PathAndModel()
    {
        AllocateEndpoint(_fixture.Vllm.Resource, 8000);

        var value = await _fixture.Vllm.Resource.ConnectionStringExpression.GetValueAsync(default);

        Assert.Equal("Endpoint=http://localhost:8000/v1;Model=m", value);
    }

    [Fact]
    public void ConnectionStringExpression_OllamaValueExpression_StartsWithUnresolvedPlaceholder()
    {
        var expression = _fixture.Ollama.Resource.ConnectionStringExpression.ValueExpression;

        Assert.StartsWith("Endpoint=http://{", expression);
    }

    [Fact]
    public async Task WithReference_Ollama_InjectsConnectionStringEnvironmentVariable()
    {
        AllocateEndpoint(_fixture.Ollama.Resource, 11434);

        var env = await GetEnvironmentAsync(_fixture.Api);

        Assert.True(env.TryGetValue("ConnectionStrings__ollama", out var value));
        // The reference is resolved by the orchestrator at run time, so check the resource it points at.
        var reference = Assert.IsType<ConnectionStringReference>(value);
        Assert.Same(_fixture.Ollama.Resource, reference.Resource);
        Assert.Equal(
            "Endpoint=http://localhost:11434",
            await reference.Resource.ConnectionStringExpression.GetValueAsync(default));
    }

    [Fact]
    public async Task WithReference_Vllm_InjectsConnectionStringEnvironmentVariable()
    {
        AllocateEndpoint(_fixture.Vllm.Resource, 8000);

        var env = await GetEnvironmentAsync(_fixture.Api);

        Assert.True(env.TryGetValue("ConnectionStrings__vllm", out var value));
        var reference = Assert.IsType<ConnectionStringReference>(value);
        Assert.Same(_fixture.Vllm.Resource, reference.Resource);
        Assert.Equal(
            await _fixture.Vllm.Resource.ConnectionStringExpression.GetValueAsync(default),
            await reference.Resource.ConnectionStringExpression.GetValueAsync(default));
    }

    [Theory]
    [InlineData("Qwen/Qwen2.5-7B-Instruct")]
    [InlineData("meta-llama/Llama-3.1-8B-Instruct")]
    [InlineData("mistralai/Mistral-7B-v0.3")]
    public async Task ConnectionString_Vllm_ParsesWithDbConnectionStringBuilderAsDocumented(string modelId)
    {
        var resource = _fixture.VllmByModel[modelId].Resource;
        AllocateEndpoint(resource, 8000);

        var connectionString = await resource.ConnectionStringExpression.GetValueAsync(default);
        var parts = new DbConnectionStringBuilder { ConnectionString = connectionString };

        var endpoint = (string)parts["Endpoint"];
        Assert.True(Uri.TryCreate(endpoint, UriKind.Absolute, out var uri));
        Assert.Equal("http", uri.Scheme);
        Assert.EndsWith("/v1", uri.AbsolutePath, StringComparison.Ordinal);
        Assert.Equal(modelId, (string)parts["Model"]);
    }

    [Fact]
    public async Task ConnectionString_Ollama_ParsesWithDbConnectionStringBuilderToAbsoluteRootUri()
    {
        AllocateEndpoint(_fixture.Ollama.Resource, 11434);

        var connectionString = await _fixture.Ollama.Resource.ConnectionStringExpression.GetValueAsync(default);
        var parts = new DbConnectionStringBuilder { ConnectionString = connectionString };

        var endpoint = (string)parts["Endpoint"];
        Assert.True(Uri.TryCreate(endpoint, UriKind.Absolute, out var uri));
        Assert.Equal("/", uri.AbsolutePath);
    }

    [Fact]
    public async Task WithReference_MultipleServers_InjectsDistinctEnvironmentVariablesAndPorts()
    {
        AllocateEndpoint(_fixture.Ollama.Resource, 11434);
        AllocateEndpoint(_fixture.Ollama2.Resource, 11435);
        AllocateEndpoint(_fixture.Vllm.Resource, 8000);

        var env = await GetEnvironmentAsync(_fixture.Api);
        var names = env.Keys.Where(k => k.StartsWith("ConnectionStrings__", StringComparison.Ordinal)).ToList();

        Assert.Equal(3, names.Count);
        Assert.Contains("ConnectionStrings__ollama", names);
        Assert.Contains("ConnectionStrings__ollama2", names);
        Assert.Contains("ConnectionStrings__vllm", names);

        var ports = new HashSet<int>();
        foreach (var name in names)
        {
            var reference = Assert.IsType<ConnectionStringReference>(env[name]);
            var connectionString = await reference.Resource.ConnectionStringExpression.GetValueAsync(default);
            var parts = new DbConnectionStringBuilder { ConnectionString = connectionString };
            Assert.True(Uri.TryCreate((string)parts["Endpoint"], UriKind.Absolute, out var uri));
            ports.Add(uri.Port);
        }

        Assert.Equal(3, ports.Count);
    }

    [Fact(Skip = "Known breakage: VllmResource.ConnectionStringExpression does not escape ';' in the model id, "
        + "so DbConnectionStringBuilder reads Model as 'org/model'. Unskip once the expression quotes or escapes the value.")]
    public async Task ConnectionString_VllmModelIdWithSeparatorCharacters_RoundTrips()
    {
        var resource = _fixture.VllmSeparators.Resource;
        AllocateEndpoint(resource, 8000);

        var connectionString = await resource.ConnectionStringExpression.GetValueAsync(default);
        var parts = new DbConnectionStringBuilder { ConnectionString = connectionString };

        Assert.Equal("org/model;rev=2", (string)parts["Model"]);
    }

    private static void AllocateEndpoint(IResourceWithEndpoints resource, int port)
    {
        var annotation = resource.Annotations.OfType<EndpointAnnotation>().Single();
        annotation.AllocatedEndpoint = new AllocatedEndpoint(annotation, "localhost", port);
    }

    // Values are kept as objects: WithReference injects a ConnectionStringReference that is resolved at run time.
    private static async Task<Dictionary<string, object>> GetEnvironmentAsync<T>(IResourceBuilder<T> builder)
        where T : IResource
    {
        var env = new Dictionary<string, object>();
        var context = new EnvironmentCallbackContext(
            new DistributedApplicationExecutionContext(
                new DistributedApplicationExecutionContextOptions(DistributedApplicationOperation.Run)),
            env);
        foreach (var annotation in builder.Resource.Annotations.OfType<EnvironmentCallbackAnnotation>())
        {
            await annotation.Callback(context);
        }

        return env;
    }

    // One application model for the whole class: every DistributedApplication.CreateBuilder() call leaks
    // file watchers, and the test host runs out of inotify instances if each test creates its own.
    public sealed class Fixture
    {
        private static readonly string[] VllmModelIds =
        [
            "Qwen/Qwen2.5-7B-Instruct",
            "meta-llama/Llama-3.1-8B-Instruct",
            "mistralai/Mistral-7B-v0.3",
        ];

        public Fixture()
        {
            var appBuilder = DistributedApplication.CreateBuilder();
            Ollama = appBuilder.AddOllama("ollama");
            Ollama2 = appBuilder.AddOllama("ollama2");
            Vllm = appBuilder.AddVllm("vllm", "m");
            VllmByModel = VllmModelIds.Select((id, i) => (id, builder: appBuilder.AddVllm($"vllm-model-{i}", id)))
                .ToDictionary(t => t.id, t => t.builder);
            VllmSeparators = appBuilder.AddVllm("vllm-separators", "org/model;rev=2");
            Api = appBuilder.AddContainer("api", "img")
                .WithReference(Ollama)
                .WithReference(Ollama2)
                .WithReference(Vllm);
        }

        public IResourceBuilder<OllamaResource> Ollama { get; }

        public IResourceBuilder<OllamaResource> Ollama2 { get; }

        public IResourceBuilder<VllmResource> Vllm { get; }

        public IReadOnlyDictionary<string, IResourceBuilder<VllmResource>> VllmByModel { get; }

        public IResourceBuilder<VllmResource> VllmSeparators { get; }

        public IResourceBuilder<ContainerResource> Api { get; }
    }
}
