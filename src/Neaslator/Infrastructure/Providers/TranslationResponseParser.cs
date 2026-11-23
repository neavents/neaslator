using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Neaslator.Observability;

namespace Neaslator.Infrastructure.Providers;

/// <summary>
/// Shared parser and HTTP outcome classifier for LLM translation providers so DeepSeek, Gemini,
/// and OpenAI share identical envelope recovery, hash verification, and retryability rules.
/// </summary>
internal static class TranslationResponseParser
{
    private static readonly string[] KnownEnvelopeNames =
        ["translations", "items", "results", "data", "menu_items"];

    public static bool IsRetryableStatus(HttpStatusCode statusCode) =>
        statusCode == HttpStatusCode.TooManyRequests
        || statusCode == HttpStatusCode.RequestTimeout
        || (int)statusCode >= 500;

    public static TranslationBatchResult HttpFailure(
        HttpStatusCode statusCode,
        string detail,
        TimeSpan latency,
        Activity? activity)
    {
        bool retryable = IsRetryableStatus(statusCode);
        string message = $"HTTP {(int)statusCode} ({statusCode}): {detail}";
        activity?.SetTag("neaslator.provider.http_status", (int)statusCode);
        activity?.SetTag("neaslator.provider.latency_ms", latency.TotalMilliseconds);
        activity?.SetStatus(ActivityStatusCode.Error, message);
        return new TranslationBatchResult
        {
            IsSuccess = false,
            Translations = [],
            TokenUsage = new(0, 0, 0),
            ErrorMessage = message,
            IsRetryable = retryable,
            Latency = latency
        };
    }

    public static TranslationBatchResult ParseAndValidate(
        string? rawJson,
        TranslationBatchRequest request,
        TokenUsage tokenUsage,
        TimeSpan latency,
        Activity? activity)
    {
        activity?.SetTag("neaslator.provider.input_tokens", tokenUsage.InputTokens);
        activity?.SetTag("neaslator.provider.output_tokens", tokenUsage.OutputTokens);
        activity?.SetTag("neaslator.provider.cached_tokens", tokenUsage.CachedTokens);
        activity?.SetTag("neaslator.provider.latency_ms", latency.TotalMilliseconds);

        if (string.IsNullOrEmpty(rawJson))
        {
            activity?.SetStatus(ActivityStatusCode.Error, "Empty response from provider");
            activity?.AddEvent(new ActivityEvent("empty_response"));
            return new TranslationBatchResult
            {
                IsSuccess = false,
                Translations = [],
                TokenUsage = tokenUsage,
                ErrorMessage = "Empty response from provider",
                IsRetryable = true,
                Latency = latency
            };
        }

        activity?.SetTag("neaslator.provider.response_length", rawJson.Length);

        string cleaned = rawJson.Trim();
        if (cleaned.StartsWith("```", StringComparison.Ordinal))
        {
            int firstNewline = cleaned.IndexOf('\n');
            int lastFence = cleaned.LastIndexOf("```", StringComparison.Ordinal);
            if (firstNewline > 0 && lastFence > firstNewline)
                cleaned = cleaned[(firstNewline + 1)..lastFence].Trim();
            activity?.AddEvent(new ActivityEvent("markdown_fence_stripped"));
        }

        List<LlmTranslatedItem>? items;
        try
        {
            items = ExtractItems(cleaned);
        }
        catch (JsonException ex)
        {
            activity?.AddEvent(new ActivityEvent("exception",
                tags: new ActivityTagsCollection([
                    new("exception.type", ex.GetType().FullName ?? ex.GetType().Name),
                    new("exception.message", ex.Message)
                ])));
            activity?.SetStatus(ActivityStatusCode.Error, $"JSON parse failed: {ex.Message}");
            activity?.AddEvent(new ActivityEvent("json_parse_failed",
                tags: new ActivityTagsCollection([
                    new("exception_message", ex.Message),
                    new("response_preview", cleaned.Length > 200 ? cleaned[..200] : cleaned)
                ])));
            return new TranslationBatchResult
            {
                IsSuccess = false,
                Translations = [],
                TokenUsage = tokenUsage,
                ErrorMessage = $"JSON parse failed: {ex.Message}",
                IsRetryable = true,
                Latency = latency
            };
        }

        if (items is null || items.Count != request.Items.Count)
        {
            string errorMsg = $"Expected {request.Items.Count} items, got {items?.Count ?? 0}";
            activity?.SetStatus(ActivityStatusCode.Error, errorMsg);
            activity?.AddEvent(new ActivityEvent("item_count_mismatch",
                tags: new ActivityTagsCollection([
                    new("expected", request.Items.Count),
                    new("actual", items?.Count ?? 0)
                ])));
            return new TranslationBatchResult
            {
                IsSuccess = false,
                Translations = [],
                TokenUsage = tokenUsage,
                ErrorMessage = errorMsg,
                IsRetryable = true,
                Latency = latency
            };
        }

        HashSet<long> expectedHashes = new(request.Items.Select(i => i.SourceHash));
        HashSet<long> seenHashes = new(items.Count);
        List<TranslatedUnit> translations = new(items.Count);

        foreach (LlmTranslatedItem? item in items)
        {
            if (item is null)
            {
                const string errorMsg = "Null item in translation response";
                activity?.SetStatus(ActivityStatusCode.Error, errorMsg);
                activity?.AddEvent(new ActivityEvent("null_item"));
                return Failure(errorMsg, tokenUsage, latency);
            }

            if (!seenHashes.Add(item.Hash))
            {
                string errorMsg = $"Duplicate hash {item.Hash} in response";
                activity?.SetStatus(ActivityStatusCode.Error, errorMsg);
                activity?.AddEvent(new ActivityEvent("duplicate_hash",
                    tags: new ActivityTagsCollection([new("hash", item.Hash)])));
                return Failure(errorMsg, tokenUsage, latency);
            }

            if (!expectedHashes.Contains(item.Hash))
            {
                string errorMsg = $"Unexpected hash {item.Hash} in response";
                activity?.SetStatus(ActivityStatusCode.Error, errorMsg);
                activity?.AddEvent(new ActivityEvent("unexpected_hash",
                    tags: new ActivityTagsCollection([new("hash", item.Hash)])));
                return Failure(errorMsg, tokenUsage, latency);
            }

            if (string.IsNullOrWhiteSpace(item.TranslatedName))
            {
                string errorMsg = $"Empty translated_name for hash {item.Hash}";
                activity?.SetStatus(ActivityStatusCode.Error, errorMsg);
                activity?.AddEvent(new ActivityEvent("empty_translation",
                    tags: new ActivityTagsCollection([new("hash", item.Hash)])));
                return Failure(errorMsg, tokenUsage, latency);
            }

            translations.Add(new TranslatedUnit
            {
                SourceHash = item.Hash,
                TranslatedName = item.TranslatedName,
                TranslatedDescription = item.TranslatedDescription
            });
        }

        activity?.SetTag("neaslator.provider.translated_count", translations.Count);
        activity?.AddEvent(new ActivityEvent("translation_successful",
            tags: new ActivityTagsCollection([
                new("translated_count", translations.Count),
                new("input_tokens", tokenUsage.InputTokens),
                new("output_tokens", tokenUsage.OutputTokens),
                new("cached_tokens", tokenUsage.CachedTokens)
            ])));

        return new TranslationBatchResult
        {
            IsSuccess = true,
            Translations = translations,
            TokenUsage = tokenUsage,
            Latency = latency
        };
    }

    private static TranslationBatchResult Failure(string errorMsg, TokenUsage tokenUsage, TimeSpan latency) =>
        new()
        {
            IsSuccess = false,
            Translations = [],
            TokenUsage = tokenUsage,
            ErrorMessage = errorMsg,
            IsRetryable = true,
            Latency = latency
        };

    internal static List<LlmTranslatedItem>? ExtractItems(string cleaned)
    {
        if (cleaned.StartsWith('['))
            return JsonSerializer.Deserialize<List<LlmTranslatedItem>>(cleaned);

        if (!cleaned.StartsWith('{'))
            return JsonSerializer.Deserialize<List<LlmTranslatedItem>>(cleaned);

        using JsonDocument doc = JsonDocument.Parse(cleaned);
        JsonElement root = doc.RootElement;

        foreach (string name in KnownEnvelopeNames)
        {
            if (root.TryGetProperty(name, out JsonElement named) && named.ValueKind == JsonValueKind.Array)
                return JsonSerializer.Deserialize<List<LlmTranslatedItem>>(named.GetRawText());
        }

        JsonElement? soleArray = null;
        foreach (JsonProperty property in root.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.Array) continue;
            if (property.Value.GetArrayLength() > 0
                && property.Value[0].ValueKind != JsonValueKind.Object) continue;

            if (soleArray is not null) return null;
            soleArray = property.Value;
        }

        if (soleArray is { } array)
            return JsonSerializer.Deserialize<List<LlmTranslatedItem>>(array.GetRawText());

        if (root.TryGetProperty("hash", out _) && root.TryGetProperty("translated_name", out _))
        {
            LlmTranslatedItem? single = JsonSerializer.Deserialize<LlmTranslatedItem>(cleaned);
            return single is null ? null : [single];
        }

        return null;
    }
}

internal sealed class LlmTranslatedItem
{
    [JsonPropertyName("hash")] public long Hash { get; set; }
    [JsonPropertyName("translated_name")] public string TranslatedName { get; set; } = default!;
    [JsonPropertyName("translated_description")] public string? TranslatedDescription { get; set; }
}
