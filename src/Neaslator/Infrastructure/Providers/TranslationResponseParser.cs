using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Neaslator.Observability;

namespace Neaslator.Infrastructure.Providers;

/// <summary>
/// Shared parser and HTTP outcome classifier for LLM translation providers so DeepSeek, Gemini,
/// and OpenAI share identical envelope recovery, id/hash verification, placeholder checks, and retryability rules.
/// </summary>
internal static partial class TranslationResponseParser
{
    private static readonly string[] KnownEnvelopeNames =
        ["translations", "items", "results", "data", "menu_items"];

    [GeneratedRegex(@"\{\{[a-zA-Z0-9_]+\}\}|\{[a-zA-Z0-9_]+\}|%[sd]", RegexOptions.CultureInvariant)]
    private static partial Regex PlaceholderRegex();

    public static bool IsRetryableStatus(HttpStatusCode statusCode) =>
        statusCode == HttpStatusCode.TooManyRequests
        || statusCode == HttpStatusCode.RequestTimeout
        || (int)statusCode >= 500;

    public static string ClassifyStatusCode(HttpStatusCode statusCode) => statusCode switch
    {
        HttpStatusCode.PaymentRequired => "provider_billing_402",
        HttpStatusCode.Unauthorized => "provider_auth_401",
        HttpStatusCode.Forbidden => "provider_forbidden_403",
        HttpStatusCode.TooManyRequests => "provider_rate_limit_429",
        HttpStatusCode.RequestTimeout => "provider_timeout_408",
        _ when (int)statusCode >= 500 => $"provider_error_{(int)statusCode}",
        _ => $"provider_http_{(int)statusCode}"
    };

    public static TimeSpan? ParseRetryAfter(RetryConditionHeaderValue? header, DateTimeOffset? utcNow = null)
    {
        if (header is null) return null;
        TimeSpan? raw = header.Delta;
        if (raw is null && header.Date is { } date)
            raw = date - (utcNow ?? DateTimeOffset.UtcNow);
        if (raw is null) return null;
        if (raw.Value < TimeSpan.FromSeconds(1)) return TimeSpan.FromSeconds(1);
        if (raw.Value > TimeSpan.FromSeconds(60)) return TimeSpan.FromSeconds(60);
        return raw.Value;
    }

    public static TranslationBatchResult HttpFailure(
        HttpStatusCode statusCode,
        string detail,
        TimeSpan latency,
        Activity? activity,
        RetryConditionHeaderValue? retryAfterHeader = null)
    {
        bool retryable = IsRetryableStatus(statusCode);
        string errorCode = ClassifyStatusCode(statusCode);
        TimeSpan? retryAfter = ParseRetryAfter(retryAfterHeader);
        string message = $"HTTP {(int)statusCode} ({statusCode}): {detail}";
        activity?.SetTag("neaslator.provider.http_status", (int)statusCode);
        activity?.SetTag("neaslator.provider.error_code", errorCode);
        activity?.SetTag("neaslator.provider.latency_ms", latency.TotalMilliseconds);
        activity?.SetStatus(ActivityStatusCode.Error, message);
        return new TranslationBatchResult
        {
            IsSuccess = false,
            Translations = [],
            TokenUsage = new(0, 0, 0),
            ErrorMessage = message,
            ErrorCode = errorCode,
            RetryAfter = retryAfter,
            IsRetryable = retryable,
            Latency = latency
        };
    }

    public static TranslationBatchResult ParseAndValidate(
        string? rawJson,
        TranslationBatchRequest request,
        TokenUsage tokenUsage,
        TimeSpan latency,
        Activity? activity,
        bool wasTruncated = false)
    {
        activity?.SetTag("neaslator.provider.input_tokens", tokenUsage.InputTokens);
        activity?.SetTag("neaslator.provider.output_tokens", tokenUsage.OutputTokens);
        activity?.SetTag("neaslator.provider.cached_tokens", tokenUsage.CachedTokens);
        activity?.SetTag("neaslator.provider.latency_ms", latency.TotalMilliseconds);

        if (wasTruncated)
        {
            const string errorMsg = "Provider response truncated at output token limit";
            activity?.SetStatus(ActivityStatusCode.Error, errorMsg);
            activity?.AddEvent(new ActivityEvent("response_truncated"));
            return new TranslationBatchResult
            {
                IsSuccess = false,
                Translations = [],
                TokenUsage = tokenUsage,
                ErrorMessage = errorMsg,
                ErrorCode = "provider_truncated",
                WasTruncated = true,
                IsRetryable = false,
                Latency = latency
            };
        }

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
                ErrorCode = "empty_response",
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
                ErrorCode = "json_parse_failed",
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
                ErrorCode = "item_count_mismatch",
                IsRetryable = true,
                Latency = latency
            };
        }

        Dictionary<long, TranslationBatchItem> byHash = [];
        foreach (TranslationBatchItem reqItem in request.Items)
            byHash.TryAdd(reqItem.SourceHash, reqItem);

        HashSet<int> seenIds = new(items.Count);
        HashSet<long> seenHashes = new(items.Count);
        List<TranslatedUnit> translations = new(items.Count);

        foreach (LlmTranslatedItem? item in items)
        {
            if (item is null)
            {
                const string errorMsg = "Null item in translation response";
                activity?.SetStatus(ActivityStatusCode.Error, errorMsg);
                activity?.AddEvent(new ActivityEvent("null_item"));
                return Failure(errorMsg, "null_item", tokenUsage, latency);
            }

            long resolvedHash;
            TranslationBatchItem sourceItem;

            if (item.Id is { } batchId)
            {
                if (batchId < 0 || batchId >= request.Items.Count)
                {
                    string errorMsg = $"Out-of-range id {batchId} in response";
                    activity?.SetStatus(ActivityStatusCode.Error, errorMsg);
                    activity?.AddEvent(new ActivityEvent("unexpected_id",
                        tags: new ActivityTagsCollection([new("id", batchId)])));
                    return Failure(errorMsg, "unexpected_id", tokenUsage, latency);
                }

                if (!seenIds.Add(batchId))
                {
                    string errorMsg = $"Duplicate id {batchId} in response";
                    activity?.SetStatus(ActivityStatusCode.Error, errorMsg);
                    activity?.AddEvent(new ActivityEvent("duplicate_id",
                        tags: new ActivityTagsCollection([new("id", batchId)])));
                    return Failure(errorMsg, "duplicate_id", tokenUsage, latency);
                }

                sourceItem = request.Items[batchId];
                resolvedHash = sourceItem.SourceHash;
            }
            else if (item.Hash is { } hashVal)
            {
                if (!seenHashes.Add(hashVal))
                {
                    string errorMsg = $"Duplicate hash {hashVal} in response";
                    activity?.SetStatus(ActivityStatusCode.Error, errorMsg);
                    activity?.AddEvent(new ActivityEvent("duplicate_hash",
                        tags: new ActivityTagsCollection([new("hash", hashVal)])));
                    return Failure(errorMsg, "duplicate_hash", tokenUsage, latency);
                }

                if (!byHash.TryGetValue(hashVal, out TranslationBatchItem? matched))
                {
                    string errorMsg = $"Unexpected hash {hashVal} in response";
                    activity?.SetStatus(ActivityStatusCode.Error, errorMsg);
                    activity?.AddEvent(new ActivityEvent("unexpected_hash",
                        tags: new ActivityTagsCollection([new("hash", hashVal)])));
                    return Failure(errorMsg, "unexpected_hash", tokenUsage, latency);
                }

                sourceItem = matched;
                resolvedHash = hashVal;
            }
            else
            {
                const string errorMsg = "Missing both id and hash in response item";
                activity?.SetStatus(ActivityStatusCode.Error, errorMsg);
                activity?.AddEvent(new ActivityEvent("missing_identifier"));
                return Failure(errorMsg, "missing_identifier", tokenUsage, latency);
            }

            string cleanName = (item.TranslatedName ?? string.Empty).Replace("\0", string.Empty).Trim();
            string? cleanDesc = item.TranslatedDescription?.Replace("\0", string.Empty).Trim();

            if (string.IsNullOrWhiteSpace(cleanName))
            {
                // If the model placed a description-kind unit into translated_description instead of translated_name, recover it cleanly.
                if (!string.IsNullOrWhiteSpace(cleanDesc) && string.IsNullOrEmpty(sourceItem.Description))
                {
                    cleanName = cleanDesc;
                    cleanDesc = null;
                }
                else
                {
                    string errorMsg = $"Empty translated_name for hash {resolvedHash}";
                    activity?.SetStatus(ActivityStatusCode.Error, errorMsg);
                    activity?.AddEvent(new ActivityEvent("empty_translation",
                        tags: new ActivityTagsCollection([new("hash", resolvedHash)])));
                    return Failure(errorMsg, "empty_translation", tokenUsage, latency);
                }
            }

            if (!PreservesPlaceholders(sourceItem.Name, cleanName))
            {
                string errorMsg = $"Placeholder mismatch in translated_name for hash {resolvedHash}";
                activity?.SetStatus(ActivityStatusCode.Error, errorMsg);
                activity?.AddEvent(new ActivityEvent("placeholder_mismatch",
                    tags: new ActivityTagsCollection([new("hash", resolvedHash)])));
                return Failure(errorMsg, "placeholder_mismatch", tokenUsage, latency);
            }

            translations.Add(new TranslatedUnit
            {
                SourceHash = resolvedHash,
                TranslatedName = cleanName,
                TranslatedDescription = cleanDesc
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

    internal static bool PreservesPlaceholders(string sourceText, string translatedText)
    {
        MatchCollection expected = PlaceholderRegex().Matches(sourceText);
        if (expected.Count == 0) return true;
        foreach (Match match in expected)
        {
            if (!translatedText.Contains(match.Value, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private static TranslationBatchResult Failure(string errorMsg, string errorCode, TokenUsage tokenUsage, TimeSpan latency) =>
        new()
        {
            IsSuccess = false,
            Translations = [],
            TokenUsage = tokenUsage,
            ErrorMessage = errorMsg,
            ErrorCode = errorCode,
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

        if ((root.TryGetProperty("id", out _) || root.TryGetProperty("hash", out _))
            && root.TryGetProperty("translated_name", out _))
        {
            LlmTranslatedItem? single = JsonSerializer.Deserialize<LlmTranslatedItem>(cleaned);
            return single is null ? null : [single];
        }

        return null;
    }
}

internal sealed class LlmTranslatedItem
{
    [JsonPropertyName("id")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int? Id { get; set; }

    [JsonPropertyName("hash")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public long? Hash { get; set; }

    [JsonPropertyName("translated_name")] public string? TranslatedName { get; set; }
    [JsonPropertyName("translated_description")] public string? TranslatedDescription { get; set; }
}
