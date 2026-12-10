using System.Net;

namespace AspireLocalAI.Tests;

public class OllamaServerProbeTests
{
    private static readonly Uri Endpoint = new("http://127.0.0.1:11434/");
    private const string Tags = "/api/tags";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMilliseconds(1);

    [Fact]
    public async Task WaitUntilReachableAsync_ServerAnswersImmediately_SendsOneRequest()
    {
        var handler = new StubHttpMessageHandler()
            .Respond(Tags, HttpStatusCode.OK, """{"models":[]}""");
        using var client = new HttpClient(handler);

        await OllamaServerProbe.WaitUntilReachableAsync(Endpoint, client, Timeout, RetryInterval, CancellationToken.None);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal(Tags, request.Path);
    }

    [Fact]
    public async Task WaitUntilReachableAsync_ConnectionRefusedThenAnswers_RetriesUntilReachable()
    {
        var inner = new StubHttpMessageHandler()
            .Respond(Tags, HttpStatusCode.OK, """{"models":[]}""");
        using var client = new HttpClient(new FailFirstAttemptsHandler(2, new HttpRequestException("connection refused"), inner));

        await OllamaServerProbe.WaitUntilReachableAsync(Endpoint, client, Timeout, RetryInterval, CancellationToken.None);

        // Two refused attempts are not forwarded; the third reaches the stub.
        Assert.Single(inner.Requests);
    }

    [Fact]
    public async Task WaitUntilReachableAsync_ServerNeverAnswers_ThrowsTimeoutAfterRetrying()
    {
        var handler = new StubHttpMessageHandler()
            .Throw(Tags, new HttpRequestException("connection refused"));
        using var client = new HttpClient(handler);

        var ex = await Assert.ThrowsAsync<TimeoutException>(() =>
            OllamaServerProbe.WaitUntilReachableAsync(Endpoint, client, TimeSpan.FromMilliseconds(100), RetryInterval, CancellationToken.None));

        Assert.Contains("did not answer", ex.Message);
        Assert.True(handler.Requests.Count > 1, "The probe should retry before giving up.");
    }

    [Fact]
    public async Task WaitUntilReachableAsync_ServerReturnsErrorStatus_KeepsRetryingUntilTimeout()
    {
        var handler = new StubHttpMessageHandler()
            .Respond(Tags, HttpStatusCode.ServiceUnavailable, "{}");
        using var client = new HttpClient(handler);

        var ex = await Assert.ThrowsAsync<TimeoutException>(() =>
            OllamaServerProbe.WaitUntilReachableAsync(Endpoint, client, TimeSpan.FromMilliseconds(100), RetryInterval, CancellationToken.None));

        Assert.Contains("HTTP 503", ex.Message);
    }

    [Fact]
    public async Task WaitUntilReachableAsync_CancellationRequested_ThrowsOperationCanceledWithoutRequests()
    {
        var handler = new StubHttpMessageHandler()
            .Respond(Tags, HttpStatusCode.OK, """{"models":[]}""");
        using var client = new HttpClient(handler);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            OllamaServerProbe.WaitUntilReachableAsync(Endpoint, client, Timeout, RetryInterval, cts.Token));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task WaitUntilReachableAsync_CancelledDuringRetryDelay_ThrowsOperationCanceled()
    {
        var handler = new StubHttpMessageHandler()
            .Throw(Tags, new HttpRequestException("connection refused"));
        using var client = new HttpClient(handler);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            OllamaServerProbe.WaitUntilReachableAsync(Endpoint, client, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), cts.Token));
    }

    [Fact]
    public async Task WaitUntilReachableAsync_ZeroTimeout_ThrowsArgumentOutOfRange()
    {
        using var client = new HttpClient(new StubHttpMessageHandler());

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            OllamaServerProbe.WaitUntilReachableAsync(Endpoint, client, TimeSpan.Zero, RetryInterval, CancellationToken.None));
    }

    // Fails the first N sends with the given exception, then forwards to the inner handler.
    private sealed class FailFirstAttemptsHandler : DelegatingHandler
    {
        private readonly Exception _failure;
        private int _remainingFailures;

        public FailFirstAttemptsHandler(int failures, Exception failure, HttpMessageHandler inner) : base(inner)
        {
            _remainingFailures = failures;
            _failure = failure;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (_remainingFailures > 0)
            {
                _remainingFailures--;
                return Task.FromException<HttpResponseMessage>(_failure);
            }

            return base.SendAsync(request, cancellationToken);
        }
    }
}
