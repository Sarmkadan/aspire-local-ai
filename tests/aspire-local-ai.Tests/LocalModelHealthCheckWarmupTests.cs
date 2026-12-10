using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace AspireLocalAI.Tests;

public class LocalModelHealthCheckWarmupTests
{
    private static readonly Uri Endpoint = new("http://127.0.0.1:11434/");
    private const string OllamaTags = "/api/tags";
    private const string OllamaGenerate = "/api/generate";
    private const string OpenAiModels = "/v1/models";
    private const string OpenAiCompletions = "/v1/completions";
    private const string Prompt = "Reply with one word.";

    [Fact]
    public async Task CheckHealthAsync_OllamaModelsPresent_PostsGenerateWithFirstModelAndNumPredictOne()
    {
        var handler = new StubHttpMessageHandler()
            .Respond(OllamaTags, HttpStatusCode.OK, """{"models":[{"name":"llama3.2:latest"}]}""")
            .Respond(OllamaGenerate, HttpStatusCode.OK, "{}");
        using var client = new HttpClient(handler);
        var check = CreateCheck(["llama3.2"], client, isOllama: true);

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Equal("done", Assert.IsType<string>(result.Data["warmup"]));
        var warmup = Assert.Single(Posts(handler));
        Assert.Equal(OllamaGenerate, warmup.Path);

        Assert.NotNull(warmup.Body);
        using var document = JsonDocument.Parse(warmup.Body);
        var root = document.RootElement;
        Assert.Equal("llama3.2", root.GetProperty("model").GetString());
        Assert.Equal(Prompt, root.GetProperty("prompt").GetString());
        Assert.False(root.GetProperty("stream").GetBoolean());
        Assert.Equal(1, root.GetProperty("options").GetProperty("num_predict").GetInt32());
    }

    [Fact]
    public async Task CheckHealthAsync_VllmModelsPresent_PostsCompletionsWithModelPromptAndMaxTokensOne()
    {
        var handler = new StubHttpMessageHandler()
            .Respond(OpenAiModels, HttpStatusCode.OK, """{"object":"list","data":[{"id":"Qwen/Qwen2.5-0.5B-Instruct"}]}""")
            .Respond(OpenAiCompletions, HttpStatusCode.OK, "{}");
        using var client = new HttpClient(handler);
        var check = CreateCheck(["Qwen/Qwen2.5-0.5B-Instruct"], client, isOllama: false);

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Equal("done", Assert.IsType<string>(result.Data["warmup"]));
        var warmup = Assert.Single(Posts(handler));
        Assert.Equal(OpenAiCompletions, warmup.Path);

        Assert.NotNull(warmup.Body);
        using var document = JsonDocument.Parse(warmup.Body);
        var root = document.RootElement;
        Assert.Equal("Qwen/Qwen2.5-0.5B-Instruct", root.GetProperty("model").GetString());
        Assert.Equal(Prompt, root.GetProperty("prompt").GetString());
        Assert.Equal(1, root.GetProperty("max_tokens").GetInt32());
    }

    [Fact]
    public async Task CheckHealthAsync_SecondRunAfterSuccessfulWarmup_SendsNoFurtherWarmupButReportsDone()
    {
        var handler = new StubHttpMessageHandler()
            .Respond(OllamaTags, HttpStatusCode.OK, """{"models":[{"name":"llama3.2:latest"}]}""")
            .Respond(OllamaGenerate, HttpStatusCode.OK, "{}");
        using var client = new HttpClient(handler);
        var check = CreateCheck(["llama3.2"], client, isOllama: true);

        await check.CheckHealthAsync(new HealthCheckContext());
        var second = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Healthy, second.Status);
        Assert.Equal("done", Assert.IsType<string>(second.Data["warmup"]));
        Assert.Single(Posts(handler));
    }

    [Fact]
    public async Task CheckHealthAsync_WarmupReturnsHttp500_ReportsFailedButStaysHealthyAndRetriesNextRun()
    {
        var handler = new StubHttpMessageHandler()
            .Respond(OllamaTags, HttpStatusCode.OK, """{"models":[{"name":"llama3.2:latest"}]}""")
            .Respond(OllamaGenerate, HttpStatusCode.InternalServerError, "{}");
        using var client = new HttpClient(handler);
        var check = CreateCheck(["llama3.2"], client, isOllama: true);

        var first = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Healthy, first.Status);
        Assert.StartsWith("failed:", Assert.IsType<string>(first.Data["warmup"]));
        Assert.Single(Posts(handler));

        var second = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Healthy, second.Status);
        Assert.StartsWith("failed:", Assert.IsType<string>(second.Data["warmup"]));
        Assert.Equal(2, Posts(handler).Count);
    }

    [Theory]
    [InlineData(true, HealthStatus.Degraded)]
    [InlineData(false, HealthStatus.Healthy)]
    public async Task CheckHealthAsync_RequiredModelMissing_SendsNoWarmupAndOmitsWarmupKey(bool requireAllModels, HealthStatus expectedStatus)
    {
        var handler = new StubHttpMessageHandler()
            .Respond(OllamaTags, HttpStatusCode.OK, """{"models":[{"name":"llama3.2:latest"}]}""")
            .Respond(OllamaGenerate, HttpStatusCode.OK, "{}");
        using var client = new HttpClient(handler);
        var check = CreateCheck(["llama3.2", "nomic-embed-text"], client, isOllama: true, requireAllModels: requireAllModels);

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(expectedStatus, result.Status);
        Assert.False(result.Data.ContainsKey("warmup"));
        Assert.Empty(Posts(handler));
    }

    [Fact]
    public async Task CheckHealthAsync_NoRequiredModels_SendsNoWarmupAndOmitsWarmupKey()
    {
        var handler = new StubHttpMessageHandler()
            .Respond(OllamaTags, HttpStatusCode.OK, """{"models":[{"name":"llama3.2:latest"}]}""")
            .Respond(OllamaGenerate, HttpStatusCode.OK, "{}");
        using var client = new HttpClient(handler);
        var check = CreateCheck([], client, isOllama: true);

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.False(result.Data.ContainsKey("warmup"));
        Assert.Empty(Posts(handler));
    }

    [Fact]
    public async Task CheckHealthAsync_TwoDeclaredModels_WarmsOnlyFirstModel()
    {
        // Known limitation: warm-up targets only _requiredModels[0]. The second declared model is never warmed,
        // so this test pins the current behaviour rather than the behaviour that would be ideal.
        var handler = new StubHttpMessageHandler()
            .Respond(OllamaTags, HttpStatusCode.OK, """{"models":[{"name":"llama3.2:latest"},{"name":"nomic-embed-text:latest"}]}""")
            .Respond(OllamaGenerate, HttpStatusCode.OK, "{}");
        using var client = new HttpClient(handler);
        var check = CreateCheck(["llama3.2", "nomic-embed-text"], client, isOllama: true);

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Equal("done", Assert.IsType<string>(result.Data["warmup"]));
        var warmup = Assert.Single(Posts(handler));
        Assert.NotNull(warmup.Body);
        using var document = JsonDocument.Parse(warmup.Body);
        Assert.Equal("llama3.2", document.RootElement.GetProperty("model").GetString());
    }

    [Fact]
    public async Task CheckHealthAsync_CallerCancelledDuringWarmup_ThrowsInsteadOfReportingFailed()
    {
        var handler = new StubHttpMessageHandler()
            .Respond(OllamaTags, HttpStatusCode.OK, """{"models":[{"name":"llama3.2:latest"}]}""")
            .Stall(OllamaGenerate, TimeSpan.FromSeconds(10));
        using var client = new HttpClient(handler);
        var check = CreateCheck(["llama3.2"], client, isOllama: true);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => check.CheckHealthAsync(new HealthCheckContext(), cts.Token));

        // Guard against the cancellation firing before the warm-up was sent: the POST must have reached the stub.
        Assert.Single(Posts(handler));
    }

    private static List<StubHttpMessageHandler.RecordedRequest> Posts(StubHttpMessageHandler handler) =>
        handler.Requests.Where(request => request.Method == HttpMethod.Post).ToList();

    private static LocalModelHealthCheck CreateCheck(
        IReadOnlyList<string> requiredModels,
        HttpClient client,
        bool isOllama,
        bool requireAllModels = true) =>
        new(
            _ => Task.FromResult<Uri?>(Endpoint),
            requiredModels,
            new LocalAIHealthCheckOptions { RequireAllModels = requireAllModels, WarmupPrompt = Prompt },
            client,
            isOllama);
}
