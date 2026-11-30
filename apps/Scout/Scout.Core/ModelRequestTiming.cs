using System.Text.Json.Nodes;

namespace Scout.Core;

// Optional, numeric-only diagnostics from the pinned managed runtime. Missing or
// malformed telemetry must never change a model request or its matching outcome.
public sealed record ModelRequestTiming(double? InputSeconds, double? GenerationSeconds,
    long? CachedInputTokens, long? InputTokens, long? ProcessedInputTokens, long? OutputTokens)
{
    public string Detail {
        get {
            var parts = new List<string>();
            if (InputSeconds is double input) parts.Add($"input {input:0.0}s");
            if (GenerationSeconds is double generation) parts.Add($"answer {generation:0.0}s");
            if (CachedInputTokens is long cached) parts.Add(InputTokens is long total
                ? $"reused {cached:N0}/{total:N0} input tokens" : $"reused {cached:N0} input tokens");
            return string.Join(" · ", parts);
        }
    }

    internal static ModelRequestTiming? Read(JsonNode body) {
        var root = body as JsonObject;
        var timings = root?["timings"] as JsonObject;
        var usage = root?["usage"] as JsonObject;
        var details = usage?["prompt_tokens_details"] as JsonObject;
        static long? Count(JsonNode? value) => value is JsonValue number && number.TryGetValue<long>(out var n) && n >= 0 ? n : null;
        static double? Seconds(JsonNode? value) => value is JsonValue number && number.TryGetValue<double>(out var n) && double.IsFinite(n) && n >= 0 ? n / 1000 : null;
        var input = Count(usage?["prompt_tokens"]);
        var cached = Count(details?["cached_tokens"]) ?? Count(timings?["cache_n"]);
        var processed = Count(timings?["prompt_n"]);
        if (input == null && cached is long c && processed is long p && p <= long.MaxValue - c) input = c + p;
        if (input is long total && cached > total) cached = null;
        var result = new ModelRequestTiming(Seconds(timings?["prompt_ms"]), Seconds(timings?["predicted_ms"]),
            cached, input, processed, Count(usage?["completion_tokens"]) ?? Count(timings?["predicted_n"]));
        return result.Detail.Length == 0 ? null : result;
    }
}
