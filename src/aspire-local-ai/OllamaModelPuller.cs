using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AspireLocalAI;

/// <summary>
/// Pulls the models declared on an Ollama server that are not yet present in its local store.
/// </summary>
/// <remarks>
/// Uses <c>GET /api/tags</c> to list installed models and <c>POST /api/pull</c> (streaming NDJSON) to fetch missing ones,
/// one at a time. Tags are compared with an optional <c>:latest</c> suffix ignored on both sides.
/// </remarks>
internal sealed class OllamaModelPuller
{
    private const string TagsPath = "api/tags";
    private const string PullPath = "api/pull";
    private const string LatestTag = ":latest";

    /// <summary>
    /// Pulls every tag in <paramref name="models"/> that the server does not already have.
    /// </summary>
    /// <param name="endpoint">Base URI of the Ollama server.</param>
    /// <param name="models">Declared model tags.</param>
    /// <param name="http">Client used for the requests.</param>
    /// <param name="reportStatus">Receives a progress message before and after each pull.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="InvalidOperationException">The server returned a non-success status, an error line in the pull stream, or a stream that ended before success.</exception>
    public static async Task PullMissingAsync(
        Uri endpoint,
        IReadOnlyList<string> models,
        HttpClient http,
        Action<string> reportStatus,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(models);
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(reportStatus);

        // Tracks normalized tags that are present or already requested, so duplicates in `models` pull once.
        var available = await ListInstalledAsync(endpoint, http, ct).ConfigureAwait(false);

        foreach (var tag in models)
        {
            if (!available.Add(TrimLatest(tag)))
            {
                continue;
            }

            reportStatus($"Pulling {tag}");
            await PullAsync(endpoint, tag, http, reportStatus, ct).ConfigureAwait(false);
            reportStatus($"Pulled {tag}");
        }
    }

    private static async Task<HashSet<string>> ListInstalledAsync(Uri endpoint, HttpClient http, CancellationToken ct)
    {
        using var response = await http.GetAsync(new Uri(endpoint, TagsPath), ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "list models", ct).ConfigureAwait(false);

        await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(body, cancellationToken: ct).ConfigureAwait(false);

        var installed = new HashSet<string>(StringComparer.Ordinal);
        if (document.RootElement.TryGetProperty("models", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                if (item.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
                {
                    installed.Add(TrimLatest(name.GetString()!));
                }
            }
        }

        return installed;
    }

    private static async Task PullAsync(
        Uri endpoint,
        string tag,
        HttpClient http,
        Action<string> reportStatus,
        CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(new PullRequest(tag, Stream: true));
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(endpoint, PullPath)) { Content = content };

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, $"pull {tag}", ct).ConfigureAwait(false);

        await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(body, Encoding.UTF8);

        var lastPercent = -1;
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;

            // Ollama reports streaming failures as a 200 response carrying an error line.
            if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
            {
                throw new InvalidOperationException(error.GetString() ?? "Ollama reported an unspecified pull error.");
            }

            if (root.TryGetProperty("status", out var status)
                && status.ValueKind == JsonValueKind.String
                && status.GetString() == "success")
            {
                return;
            }

            if (TryGetPercent(root, out var percent) && percent != lastPercent)
            {
                lastPercent = percent;
                reportStatus($"Pulling {tag} {percent}%");
            }
        }

        throw new InvalidOperationException($"Ollama pull of {tag} ended before reporting success.");
    }

    private static bool TryGetPercent(JsonElement line, out int percent)
    {
        percent = 0;
        if (line.TryGetProperty("total", out var total)
            && line.TryGetProperty("completed", out var completed)
            && total.TryGetInt64(out var totalBytes)
            && completed.TryGetInt64(out var completedBytes)
            && totalBytes > 0)
        {
            percent = (int)Math.Clamp(completedBytes * 100 / totalBytes, 0, 100);
            return true;
        }

        return false;
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, string operation, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var details = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        throw new InvalidOperationException(
            $"Ollama failed to {operation}: {(int)response.StatusCode} {response.ReasonPhrase}. {details}");
    }

    private static string TrimLatest(string tag) =>
        tag.EndsWith(LatestTag, StringComparison.Ordinal) ? tag[..^LatestTag.Length] : tag;

    private sealed record PullRequest(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("stream")] bool Stream);
}
