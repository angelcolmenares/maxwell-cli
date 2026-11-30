using System.Collections.Concurrent;
using System.Text.Json;

namespace Maxwell.Agents.Context;

/// <summary>
/// Asks a llama.cpp server how big its context window is (<c>GET /props</c>, the server's runtime
/// <c>n_ctx</c> - what <c>-c</c>/<c>--ctx-size</c> set, per slot). Other OpenAI-compatible servers don't
/// have that endpoint; then the answer is null and <c>contextWindow</c> in agents.json is the way to
/// tell Maxwell.
/// </summary>
internal static class ContextWindowProbe
{
    private static readonly ConcurrentDictionary<string, int?> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static async Task<int?> ProbeAsync(string endpoint, CancellationToken cancellationToken = default)
    {
        if (Cache.TryGetValue(endpoint, out var cached))
        {
            return cached;
        }

        int? size = null;
        if (PropsUri(endpoint) is { } uri)
        {
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
                using var response = await http.GetAsync(uri, cancellationToken);
                if (response.IsSuccessStatusCode)
                {
                    size = ParseContextSize(await response.Content.ReadAsStringAsync(cancellationToken));
                }
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // Not llama.cpp, or not reachable right now: the size stays unknown.
            }
        }

        Cache[endpoint] = size;
        return size;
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
