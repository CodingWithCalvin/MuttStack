using System.Net;
using System.Text.Json.Nodes;

namespace Scout.Core.Subtitles;

internal sealed class SubSourcePauseException(string message, DateTimeOffset until) : IOException(message) {
    public DateTimeOffset Until { get; } = until;
}

internal sealed class SubSourceApi : IDisposable {
    private readonly HttpClient http;
    private readonly string key;

    public SubSourceApi(string apiKey, HttpMessageHandler? handler) {
        if (apiKey.Length is 0 or >4096 || apiKey.Any(c => c < '!' || c > '~'))
            throw new ArgumentException("Enter a valid SubSource API key.");
        key = apiKey;
        http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false }) {
            BaseAddress = new Uri("https://api.subsource.net/api/v1/"),
            Timeout = TimeSpan.FromSeconds(45)
        };
    }

    public async Task<JsonObject> Query(string relativePath, CancellationToken ct) {
        var bytes = await Read(relativePath, 4 * 1024 * 1024, ct);
        var result = JsonNode.Parse(bytes) as JsonObject;
        if (result?["data"] is not JsonArray { Count: <= 100 } || result["success"] != null && !result.Bool("success"))
            throw new InvalidDataException("SubSource returned an invalid search result.");
        return result;
    }

    public Task<byte[]> Download(int releaseId, CancellationToken ct) =>
        Read($"subtitles/{releaseId}/download", 12 * 1024 * 1024, ct);

    private async Task<byte[]> Read(string path, int maxBytes, CancellationToken ct) {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(http.Timeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("X-API-Key", key);
        request.Headers.UserAgent.ParseAdd("Scout/1.0");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (response.StatusCode == HttpStatusCode.TooManyRequests) {
            var now = DateTimeOffset.UtcNow;
            var retry = response.Headers.RetryAfter;
            var reset = retry?.Date ?? now + (retry?.Delta ?? TimeSpan.FromMinutes(1));
            if (retry == null && response.Headers.TryGetValues("X-RateLimit-Reset", out var values) &&
                DateTimeOffset.TryParse(values.FirstOrDefault(), out var declared)) reset = declared;
            throw new SubSourcePauseException("SubSource rate limit reached.", reset);
        }
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new SubSourcePauseException("SubSource rejected the API key. Check the saved key and account access.", DateTimeOffset.UtcNow.AddMinutes(15));
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > maxBytes) throw new InvalidDataException("SubSource response exceeds the size limit.");
        await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
        return await SubdlApi.Bounded(input, maxBytes, timeout.Token);
    }

    public void Dispose() => http.Dispose();
}
