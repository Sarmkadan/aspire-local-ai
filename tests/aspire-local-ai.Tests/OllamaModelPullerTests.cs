using System.Net;
using System.Text.Json;

namespace AspireLocalAI.Tests;

public class OllamaModelPullerTests
{
    private static readonly Uri Endpoint = new("http://127.0.0.1:11434/");
    private const string Tags = "/api/tags";
    private const string Pull = "/api/pull";

    [Fact]
    public async Task PullMissingAsync_AllModelsAlreadyInstalled_PostsNothingAndReportsNothing()
    {
        var handler = new StubHttpMessageHandler()
            .Respond(Tags, HttpStatusCode.OK, """{"models":[{"name":"llama3.2:latest"},{"name":"nomic-embed-text:latest"}]}""");
        using var client = new HttpClient(handler);
        var statuses = new List<string>();

        await OllamaModelPuller.PullMissingAsync(Endpoint, ["llama3.2", "nomic-embed-text"], client, statuses.Add, CancellationToken.None);

        Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Post);
        Assert.Empty(statuses);
    }

    [Fact]
    public async Task PullMissingAsync_OneModelMissing_PostsOnePullWithNameAndStreamEnabled()
    {
        var handler = new StubHttpMessageHandler()
            .Respond(Tags, HttpStatusCode.OK, """{"models":[{"name":"llama3.2:latest"}]}""")
            .Respond(Pull, HttpStatusCode.OK, """{"status":"success"}""");
        using var client = new HttpClient(handler);
        var statuses = new List<string>();

        await OllamaModelPuller.PullMissingAsync(Endpoint, ["llama3.2", "nomic-embed-text"], client, statuses.Add, CancellationToken.None);

        var pulls = handler.Requests.Where(r => r.Method == HttpMethod.Post).ToList();
        var pull = Assert.Single(pulls);
        Assert.Equal(Pull, pull.Path);
        using var body = JsonDocument.Parse(pull.Body!);
        Assert.Equal("nomic-embed-text", body.RootElement.GetProperty("name").GetString());
        Assert.True(body.RootElement.GetProperty("stream").GetBoolean());
        Assert.Equal(["Pulling nomic-embed-text", "Pulled nomic-embed-text"], statuses);
    }

    [Fact]
    public async Task PullMissingAsync_MultiLineNdjson_ReportsEachWholePercentChangeOnly()
    {
        var handler = new StubHttpMessageHandler()
            .Respond(Tags, HttpStatusCode.OK, """{"models":[]}""")
            .Respond(Pull, HttpStatusCode.OK, Ndjson(
                """{"status":"pulling manifest"}""",
                """{"status":"downloading","digest":"sha256:a","total":300,"completed":0}""",
                """{"status":"downloading","digest":"sha256:a","total":300,"completed":1}""",
                """{"status":"downloading","digest":"sha256:a","total":300,"completed":2}""",
                """{"status":"downloading","digest":"sha256:a","total":300,"completed":3}""",
                """{"status":"downloading","digest":"sha256:a","total":300,"completed":150}""",
                """{"status":"downloading","digest":"sha256:a","total":300,"completed":300}""",
                """{"status":"verifying sha256 digest"}""",
                """{"status":"success"}"""));
        using var client = new HttpClient(handler);
        var statuses = new List<string>();

        await OllamaModelPuller.PullMissingAsync(Endpoint, ["llama3.2"], client, statuses.Add, CancellationToken.None);

        Assert.Equal(
            [
                "Pulling llama3.2",
                "Pulling llama3.2 0%",
                "Pulling llama3.2 1%",
                "Pulling llama3.2 50%",
                "Pulling llama3.2 100%",
                "Pulled llama3.2",
            ],
            statuses);
    }

    [Fact]
    public async Task PullMissingAsync_StreamContainsErrorLine_ThrowsWithServerMessageAndDoesNotReportPulled()
    {
        const string errorMessage = "pull model manifest: file does not exist";
        var handler = new StubHttpMessageHandler()
            .Respond(Tags, HttpStatusCode.OK, """{"models":[]}""")
            .Respond(Pull, HttpStatusCode.OK, Ndjson(
                """{"status":"pulling manifest"}""",
                $$"""{"error":"{{errorMessage}}"}"""));
        using var client = new HttpClient(handler);
        var statuses = new List<string>();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            OllamaModelPuller.PullMissingAsync(Endpoint, ["missing:1b"], client, statuses.Add, CancellationToken.None));

        Assert.Equal(errorMessage, ex.Message);
        Assert.Equal(["Pulling missing:1b"], statuses);
    }

    [Fact]
    public async Task PullMissingAsync_StreamEndsWithoutSuccess_ThrowsInvalidOperationException()
    {
        var handler = new StubHttpMessageHandler()
            .Respond(Tags, HttpStatusCode.OK, """{"models":[]}""")
            .Respond(Pull, HttpStatusCode.OK, Ndjson(
                """{"status":"pulling manifest"}""",
                """{"status":"downloading","total":100,"completed":50}"""));
        using var client = new HttpClient(handler);
        var statuses = new List<string>();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            OllamaModelPuller.PullMissingAsync(Endpoint, ["llama3.2"], client, statuses.Add, CancellationToken.None));

        Assert.Contains("llama3.2", ex.Message);
        Assert.Equal(["Pulling llama3.2", "Pulling llama3.2 50%"], statuses);
    }

    [Fact]
    public async Task PullMissingAsync_BlankLinesInStream_AreIgnored()
    {
        var handler = new StubHttpMessageHandler()
            .Respond(Tags, HttpStatusCode.OK, """{"models":[]}""")
            .Respond(Pull, HttpStatusCode.OK, "\n{\"status\":\"pulling manifest\"}\n\n   \n{\"status\":\"success\"}\n\n");
        using var client = new HttpClient(handler);
        var statuses = new List<string>();

        await OllamaModelPuller.PullMissingAsync(Endpoint, ["llama3.2"], client, statuses.Add, CancellationToken.None);

        Assert.Equal(["Pulling llama3.2", "Pulled llama3.2"], statuses);
    }

    [Fact]
    public async Task PullMissingAsync_PullReturnsServerError_ThrowsWithResponseBody()
    {
        const string errorBody = """{"error":"pull model manifest: file does not exist"}""";
        var handler = new StubHttpMessageHandler()
            .Respond(Tags, HttpStatusCode.OK, """{"models":[]}""")
            .Respond(Pull, HttpStatusCode.InternalServerError, errorBody);
        using var client = new HttpClient(handler);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            OllamaModelPuller.PullMissingAsync(Endpoint, ["missing:1b"], client, _ => { }, CancellationToken.None));

        Assert.Contains(errorBody, ex.Message);
    }

    [Fact]
    public async Task PullMissingAsync_BareNameAndInstalledLatestTag_DoesNotPull()
    {
        var handler = new StubHttpMessageHandler()
            .Respond(Tags, HttpStatusCode.OK, """{"models":[{"name":"foo:latest"}]}""");
        using var client = new HttpClient(handler);
        var statuses = new List<string>();

        await OllamaModelPuller.PullMissingAsync(Endpoint, ["foo"], client, statuses.Add, CancellationToken.None);

        Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Post);
        Assert.Empty(statuses);
    }

    [Fact]
    public async Task PullMissingAsync_CancellationAlreadyRequested_ThrowsOperationCanceledException()
    {
        var handler = new StubHttpMessageHandler()
            .Respond(Tags, HttpStatusCode.OK, """{"models":[]}""")
            .Respond(Pull, HttpStatusCode.OK, """{"status":"success"}""");
        using var client = new HttpClient(handler);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            OllamaModelPuller.PullMissingAsync(Endpoint, ["llama3.2"], client, _ => { }, cts.Token));

        Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task PullMissingAsync_LatestAliasAndBareDeclaredTwice_PullsOnce()
    {
        var handler = new StubHttpMessageHandler()
            .Respond(Tags, HttpStatusCode.OK, """{"models":[]}""")
            .Respond(Pull, HttpStatusCode.OK, """{"status":"success"}""");
        using var client = new HttpClient(handler);

        await OllamaModelPuller.PullMissingAsync(Endpoint, ["llama3.2", "llama3.2:latest"], client, _ => { }, CancellationToken.None);

        Assert.Equal(["llama3.2"], PostedModelNames(handler));
        Assert.Equal([Tags, Pull], handler.Requests.Select(r => r.Path).ToList());
    }

    [Fact]
    public async Task PullMissingAsync_SameExplicitTagDeclaredTwice_PullsOnce()
    {
        var handler = new StubHttpMessageHandler()
            .Respond(Tags, HttpStatusCode.OK, """{"models":[]}""")
            .Respond(Pull, HttpStatusCode.OK, """{"status":"success"}""");
        using var client = new HttpClient(handler);

        await OllamaModelPuller.PullMissingAsync(Endpoint, ["llama3.2:1b", "llama3.2:1b"], client, _ => { }, CancellationToken.None);

        Assert.Equal(["llama3.2:1b"], PostedModelNames(handler));
    }

    [Fact]
    public async Task PullMissingAsync_DeclaredLatestAndServerListsBareName_DoesNotPull()
    {
        var handler = new StubHttpMessageHandler()
            .Respond(Tags, HttpStatusCode.OK, """{"models":[{"name":"llama3.2"}]}""");
        using var client = new HttpClient(handler);
        var statuses = new List<string>();

        await OllamaModelPuller.PullMissingAsync(Endpoint, ["llama3.2:latest"], client, statuses.Add, CancellationToken.None);

        Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Post);
        Assert.Empty(statuses);
    }

    [Fact]
    public async Task PullMissingAsync_ExplicitNonLatestTagAndLatestInstalled_PullsDeclaredTag()
    {
        var handler = new StubHttpMessageHandler()
            .Respond(Tags, HttpStatusCode.OK, """{"models":[{"name":"llama3.2:latest"}]}""")
            .Respond(Pull, HttpStatusCode.OK, """{"status":"success"}""");
        using var client = new HttpClient(handler);

        await OllamaModelPuller.PullMissingAsync(Endpoint, ["llama3.2:1b"], client, _ => { }, CancellationToken.None);

        Assert.Equal(["llama3.2:1b"], PostedModelNames(handler));
    }

    [Fact]
    public async Task PullMissingAsync_TagsReturnServerError_ThrowsWithStatusAndBodyWithoutPulling()
    {
        const string errorBody = """{"error":"server busy"}""";
        var handler = new StubHttpMessageHandler()
            .Respond(Tags, HttpStatusCode.InternalServerError, errorBody)
            .Respond(Pull, HttpStatusCode.OK, """{"status":"success"}""");
        using var client = new HttpClient(handler);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            OllamaModelPuller.PullMissingAsync(Endpoint, ["llama3.2"], client, _ => { }, CancellationToken.None));

        Assert.Contains("list models", ex.Message);
        Assert.Contains("500", ex.Message);
        Assert.Contains(errorBody, ex.Message);
        Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Post);
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"models":{"name":"llama3.2:latest"}}""")]
    [InlineData("""{"models":[{"name":5},{"size":1}]}""")]
    public async Task PullMissingAsync_TagsPayloadWithoutUsableNames_PullsEveryDeclaredModel(string tagsJson)
    {
        var handler = new StubHttpMessageHandler()
            .Respond(Tags, HttpStatusCode.OK, tagsJson)
            .Respond(Pull, HttpStatusCode.OK, """{"status":"success"}""");
        using var client = new HttpClient(handler);

        await OllamaModelPuller.PullMissingAsync(Endpoint, ["llama3.2", "nomic-embed-text"], client, _ => { }, CancellationToken.None);

        Assert.Equal(["llama3.2", "nomic-embed-text"], PostedModelNames(handler));
    }

    [Fact]
    public async Task PullMissingAsync_SeveralMissingModels_PullsInDeclarationOrderAndReportsEachStep()
    {
        var handler = new StubHttpMessageHandler()
            .Respond(Tags, HttpStatusCode.OK, """{"models":[]}""")
            .Respond(Pull, HttpStatusCode.OK, """{"status":"success"}""");
        using var client = new HttpClient(handler);
        var statuses = new List<string>();

        await OllamaModelPuller.PullMissingAsync(Endpoint, ["a", "b"], client, statuses.Add, CancellationToken.None);

        Assert.Equal(["a", "b"], PostedModelNames(handler));
        Assert.Equal(["Pulling a", "Pulled a", "Pulling b", "Pulled b"], statuses);
    }

    [Fact]
    public async Task PullMissingAsync_SecondPullFails_ReportsFirstPulledAndNeverRequestsThird()
    {
        var stub = new StubHttpMessageHandler()
            .Respond(Tags, HttpStatusCode.OK, """{"models":[]}""")
            .Respond(Pull, HttpStatusCode.OK, """{"status":"success"}""");
        using var client = new HttpClient(new FailPullForModelHandler(stub, "b"));
        var statuses = new List<string>();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            OllamaModelPuller.PullMissingAsync(Endpoint, ["a", "b", "c"], client, statuses.Add, CancellationToken.None));

        Assert.Equal(["Pulling a", "Pulled a", "Pulling b"], statuses);
        Assert.Equal(["a", "b"], PostedModelNames(stub));
    }

    [Fact]
    public async Task PullMissingAsync_NullEndpoint_ThrowsArgumentNullExceptionForEndpoint()
    {
        using var client = new HttpClient(new StubHttpMessageHandler());

        var ex = await Assert.ThrowsAsync<ArgumentNullException>(() =>
            OllamaModelPuller.PullMissingAsync(null!, ["llama3.2"], client, _ => { }, CancellationToken.None));

        Assert.Equal("endpoint", ex.ParamName);
    }

    [Fact]
    public async Task PullMissingAsync_NullModels_ThrowsArgumentNullExceptionForModels()
    {
        using var client = new HttpClient(new StubHttpMessageHandler());

        var ex = await Assert.ThrowsAsync<ArgumentNullException>(() =>
            OllamaModelPuller.PullMissingAsync(Endpoint, null!, client, _ => { }, CancellationToken.None));

        Assert.Equal("models", ex.ParamName);
    }

    [Fact]
    public async Task PullMissingAsync_NullHttpClient_ThrowsArgumentNullExceptionForHttp()
    {
        var ex = await Assert.ThrowsAsync<ArgumentNullException>(() =>
            OllamaModelPuller.PullMissingAsync(Endpoint, ["llama3.2"], null!, _ => { }, CancellationToken.None));

        Assert.Equal("http", ex.ParamName);
    }

    [Fact]
    public async Task PullMissingAsync_NullReportStatus_ThrowsArgumentNullExceptionForReportStatus()
    {
        using var client = new HttpClient(new StubHttpMessageHandler());

        var ex = await Assert.ThrowsAsync<ArgumentNullException>(() =>
            OllamaModelPuller.PullMissingAsync(Endpoint, ["llama3.2"], client, null!, CancellationToken.None));

        Assert.Equal("reportStatus", ex.ParamName);
    }

    [Theory]
    [InlineData("http://127.0.0.1:11434/")]
    [InlineData("http://127.0.0.1:11434")]
    public async Task PullMissingAsync_EndpointWithOrWithoutTrailingSlash_UsesApiTagsAndApiPull(string endpoint)
    {
        var handler = new StubHttpMessageHandler()
            .Respond(Tags, HttpStatusCode.OK, """{"models":[]}""")
            .Respond(Pull, HttpStatusCode.OK, """{"status":"success"}""");
        using var client = new HttpClient(handler);

        await OllamaModelPuller.PullMissingAsync(new Uri(endpoint), ["llama3.2"], client, _ => { }, CancellationToken.None);

        Assert.Equal([Tags, Pull], handler.Requests.Select(r => r.Path).ToList());
    }

    private static string Ndjson(params string[] lines) => string.Join('\n', lines);

    private static List<string> PostedModelNames(StubHttpMessageHandler handler) =>
        handler.Requests
            .Where(r => r.Method == HttpMethod.Post)
            .Select(r =>
            {
                using var body = JsonDocument.Parse(r.Body!);
                return body.RootElement.GetProperty("name").GetString()!;
            })
            .ToList();

    /// <summary>Forwards to the stub and answers 500 for a pull of <c>failingModel</c>, so a later pull can be made to fail.</summary>
    private sealed class FailPullForModelHandler(StubHttpMessageHandler inner, string failingModel) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct).ConfigureAwait(false);
            if (request.RequestUri?.AbsolutePath != Pull || request.Content is null)
            {
                return response;
            }

            using var body = JsonDocument.Parse(await request.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            if (body.RootElement.GetProperty("name").GetString() != failingModel)
            {
                return response;
            }

            response.Dispose();
            return new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent("""{"error":"pull failed"}""", System.Text.Encoding.UTF8, "application/json"),
            };
        }
    }
}
