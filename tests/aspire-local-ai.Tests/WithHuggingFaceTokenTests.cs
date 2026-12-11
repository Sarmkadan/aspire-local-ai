using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;

namespace AspireLocalAI.Tests;

public class WithHuggingFaceTokenTests
{
    private const string TokenValue = "hf_test_token_value";

    [Fact]
    public async Task WithHuggingFaceToken_SetsBothVariablesToParameterValue()
    {
        var appBuilder = DistributedApplication.CreateBuilder();
        var token = appBuilder.AddParameter("hf-token", TokenValue, secret: true);
        var vllm = appBuilder.AddVllm("vllm", "meta-llama/Llama-3.1-8B-Instruct").WithHuggingFaceToken(token);

        var env = await GetEnvironmentAsync(vllm);

        Assert.Equal(TokenValue, env["HF_TOKEN"]);
        Assert.Equal(TokenValue, env["HUGGING_FACE_HUB_TOKEN"]);
    }

    [Fact]
    public async Task WithHuggingFaceToken_ReferencesParameterRatherThanCopyingValue()
    {
        var appBuilder = DistributedApplication.CreateBuilder();
        var token = appBuilder.AddParameter("hf-token", TokenValue, secret: true);
        var vllm = appBuilder.AddVllm("vllm", "meta-llama/Llama-3.1-8B-Instruct").WithHuggingFaceToken(token);

        var env = await GetRawEnvironmentAsync(vllm);

        Assert.Same(token.Resource, env["HF_TOKEN"]);
        Assert.Same(token.Resource, env["HUGGING_FACE_HUB_TOKEN"]);
    }

    [Fact]
    public async Task WithHuggingFaceToken_CalledTwice_UsesLatestParameter()
    {
        var appBuilder = DistributedApplication.CreateBuilder();
        var first = appBuilder.AddParameter("hf-token-old", "hf_old_value", secret: true);
        var second = appBuilder.AddParameter("hf-token-new", "hf_new_value", secret: true);
        var vllm = appBuilder.AddVllm("vllm", "meta-llama/Llama-3.1-8B-Instruct")
            .WithHuggingFaceToken(first)
            .WithHuggingFaceToken(second);

        var env = await GetEnvironmentAsync(vllm);

        Assert.Equal("hf_new_value", env["HF_TOKEN"]);
        Assert.Equal("hf_new_value", env["HUGGING_FACE_HUB_TOKEN"]);
        Assert.Single(vllm.Resource.Annotations.OfType<HuggingFaceTokenAnnotation>());
        Assert.Single(vllm.Resource.Annotations.OfType<EnvironmentCallbackAnnotation>());
    }

    [Fact]
    public void WithHuggingFaceToken_ReturnsSameBuilder()
    {
        var appBuilder = DistributedApplication.CreateBuilder();
        var token = appBuilder.AddParameter("hf-token", TokenValue, secret: true);
        var vllm = appBuilder.AddVllm("vllm", "meta-llama/Llama-3.1-8B-Instruct");

        var result = vllm.WithHuggingFaceToken(token);

        Assert.Same(vllm, result);
    }

    [Fact]
    public void WithHuggingFaceToken_NullBuilder_ThrowsWithParamName()
    {
        var appBuilder = DistributedApplication.CreateBuilder();
        var token = appBuilder.AddParameter("hf-token", TokenValue, secret: true);

        var ex = Assert.Throws<ArgumentNullException>(() =>
            LocalAIResourceBuilderExtensions.WithHuggingFaceToken(null!, token));

        Assert.Equal("builder", ex.ParamName);
    }

    [Fact]
    public void WithHuggingFaceToken_NullToken_ThrowsWithParamName()
    {
        var appBuilder = DistributedApplication.CreateBuilder();
        var vllm = appBuilder.AddVllm("vllm", "meta-llama/Llama-3.1-8B-Instruct");

        var ex = Assert.Throws<ArgumentNullException>(() => vllm.WithHuggingFaceToken(null!));

        Assert.Equal("token", ex.ParamName);
    }

    private static async Task<Dictionary<string, string>> GetEnvironmentAsync<T>(IResourceBuilder<T> builder)
        where T : IResource
    {
        var raw = await GetRawEnvironmentAsync(builder);
        var resolved = new Dictionary<string, string>();
        foreach (var (key, value) in raw)
        {
            resolved[key] = value is ParameterResource parameter
                ? await parameter.GetValueAsync(CancellationToken.None) ?? string.Empty
                : (string)value;
        }

        return resolved;
    }

    private static async Task<Dictionary<string, object>> GetRawEnvironmentAsync<T>(IResourceBuilder<T> builder)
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

        return env.Where(kv => kv.Value is string or ParameterResource)
            .ToDictionary(kv => kv.Key, kv => kv.Value);
    }
}
