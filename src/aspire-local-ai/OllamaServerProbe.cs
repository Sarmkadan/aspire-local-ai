using System.Diagnostics;

namespace AspireLocalAI;

/// <summary>
/// Waits for an Ollama server to start answering HTTP requests after its container has been started.
/// </summary>
internal static class OllamaServerProbe
{
    private const string TagsPath = "api/tags";

    /// <summary>
    /// Polls <c>GET /api/tags</c> until it returns a success status code. Connection failures, timed-out attempts and
    /// non-success responses are retried every <paramref name="retryInterval"/>.
    /// </summary>
    /// <param name="endpoint">Base URI of the Ollama server.</param>
    /// <param name="http">Client used for the probe requests.</param>
    /// <param name="timeout">Upper bound for the whole wait. Each attempt is also cut off at the time left.</param>
    /// <param name="retryInterval">Delay between attempts; must not be negative.</param>
    /// <param name="ct">Cancellation token. Cancellation by the caller is not retried.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is zero or negative, or <paramref name="retryInterval"/> is negative.</exception>
    /// <exception cref="TimeoutException">The server did not answer successfully within <paramref name="timeout"/>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    public static async Task WaitUntilReachableAsync(
        Uri endpoint,
        HttpClient http,
        TimeSpan timeout,
        TimeSpan retryInterval,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(http);
        if (timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "Timeout must be positive.");
        }

        if (retryInterval < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(retryInterval), retryInterval, "Retry interval must not be negative.");
        }

        var start = Stopwatch.GetTimestamp();
        var lastFailure = "no attempt completed";

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            var remaining = timeout - Stopwatch.GetElapsedTime(start);
            if (remaining <= TimeSpan.Zero)
            {
                throw new TimeoutException(
                    $"Ollama at {endpoint} did not answer {TagsPath} within {timeout}. Last failure: {lastFailure}.");
            }

            try
            {
                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attemptCts.CancelAfter(remaining);

                using var response = await http.GetAsync(new Uri(endpoint, TagsPath), attemptCts.Token).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    return;
                }

                lastFailure = $"HTTP {(int)response.StatusCode}";
            }
            catch (HttpRequestException ex)
            {
                lastFailure = ex.Message;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // The per-attempt timeout fired, not the caller's token.
                lastFailure = "attempt timed out";
            }

            await Task.Delay(retryInterval, ct).ConfigureAwait(false);
        }
    }
}
