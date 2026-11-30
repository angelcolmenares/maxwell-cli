using System.Collections.Concurrent;
using System.Text.Json;

namespace Maxwell.Agents.Context;

/// <summary>
/// Asks a llama.cpp server how big its context window is (<c>GET /props</c>, the server's runtime
/// <c>n_ctx</c> - what <c>-c</c>/<c>--ctx-size</c> set, per slot). Sends the connection's API key, like the
/// chat requests do: a server started with <c>--api-key</c> answers 401 to <c>/props</c> without it.
/// Other OpenAI-compatible servers don't have that endpoint; then the answer is null and
/// <c>contextWindow</c> in agents.json is the way to tell Maxwell.
/// </summary>
internal static class ContextWindowProbe
{
    private static readonly ConcurrentDictionary<string, int?> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static async Task<int?> ProbeAsync(string endpoint, string? apiKey = null, CancellationToken cancellationToken = default)
    {
        if (Cache.TryGetValue(endpoint, out var cached))
        {
            return cached;
        }

        if (PropsUri(endpoint) is not { } uri)
        {
            return null;
        }

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            if (!string.IsNullOrWhiteSpace(apiKey))
            {
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey.Trim());
            }

            using var response = await http.SendAsync(request, cancellationToken);
            if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
            {
                return null; // a wrong or missing key: not a definite answer, so don't remember it
            }

            // Remembered for this endpoint: the size, or that this server can't say (no /props, not JSON).
            var size = response.IsSuccessStatusCode
                ? ParseContextSize(await response.Content.ReadAsStringAsync(cancellationToken))
                : null;
            Cache[endpoint] = size;
            return size;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Not reachable right now (or too slow): unknown this time; the next session asks again.
            return null;
        }
    }

    /// <summary><c>http://host:8080/v1</c> → <c>http://host:8080/props</c>.</summary>
    internal static Uri? PropsUri(string endpoint)
    {
        if (!Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            return null;
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
        {
            path = path[..^3];
        }

        return new UriBuilder(uri) { Path = $"{path}/props", Query = string.Empty }.Uri;
    }

    /// <summary>Reads <c>default_generation_settings.n_ctx</c> (current llama.cpp) or a top-level <c>n_ctx</c> (older builds).</summary>
    internal static int? ParseContextSize(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (root.TryGetProperty("default_generation_settings", out var settings)
                && settings.ValueKind == JsonValueKind.Object
                && TryReadSize(settings, out var size))
            {
                return size;
            }

            return TryReadSize(root, out size) ? size : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool TryReadSize(JsonElement element, out int size)
    {
        size = 0;
        return element.TryGetProperty("n_ctx", out var value)
               && value.ValueKind == JsonValueKind.Number
               && value.TryGetInt32(out size)
               && size > 0;
    }
}
