using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using Neaslator.Domain.Enums;
using Neaslator.Observability;

namespace Neaslator.Infrastructure.Providers;

public sealed class DeepSeekProvider : ITranslationProvider
{
    private readonly HttpClient _http;
    private readonly DeepSeekOptions _options;

    public string ProviderName => "deepseek";
    public TranslationProviderTier Tier => _options.Tier;
    public bool SupportsPrefixCaching => true;
    public int MaxBatchSize => _options.MaxBatchSize;
    public int MaxConcurrentRequests => _options.MaxConcurrentRequests;

    public DeepSeekProvider(HttpClient httpClient, IOptions<DeepSeekOptions> options)
    {
        _http = httpClient;
        _options = options.Value;
    }

    public async Task<TranslationBatchResult> TranslateBatchAsync(
        TranslationBatchRequest request,
        CancellationToken cancellationToken)
    {
        using Activity? activity = NeaslatorActivitySources.Provider.StartActivity("DeepSeekProvider.TranslateBatch");
        activity?.SetTag("neaslator.provider.name", "deepseek");
        activity?.SetTag("neaslator.provider.model", _options.Model);
        activity?.SetTag("neaslator.provider.batch_size", request.Items.Count);
        activity?.SetTag("neaslator.provider.source_language", request.SourceLanguageCode);
        activity?.SetTag("neaslator.provider.target_language", request.TargetLanguageCode);

        Stopwatch sw = Stopwatch.StartNew();

        string systemPrompt = TranslationPromptBuilder.BuildSystemPrompt(
            request.VenueType,
            request.CuisineType,
            request.SourceLanguageCode,
            request.TargetLanguageCode);

        string userPayload = TranslationPromptBuilder.BuildUserPayload(
            request.SectionName,
            request.Items);

        activity?.SetTag("neaslator.provider.system_prompt_length", systemPrompt.Length);
        activity?.SetTag("neaslator.provider.user_payload_length", userPayload.Length);

        DeepSeekChatRequest chatRequest = new()
        {
            Model = _options.Model,
            Messages =
            [
                new() { Role = "system", Content = systemPrompt },
                new() { Role = "user", Content = userPayload }
            ],
            Temperature = 0.1,
            MaxTokens = 4096,
            ResponseFormat = new() { Type = "json_object" }
        };

        HttpResponseMessage? response = null;
        try
        {
            response = await _http.PostAsJsonAsync("/chat/completions", chatRequest, cancellationToken);
            response.EnsureSuccessStatusCode();
            activity?.SetTag("neaslator.provider.http_status", (int)response.StatusCode);
        }
        catch (HttpRequestException ex)
        {
            response?.Dispose();
            sw.Stop();
            activity?.AddEvent(new ActivityEvent("exception",
                tags: new ActivityTagsCollection([
                    new("exception.type", ex.GetType().FullName ?? ex.GetType().Name),
                    new("exception.message", ex.Message)
                ])));
            activity?.SetStatus(ActivityStatusCode.Error, $"HTTP request failed: {ex.Message}");
            activity?.SetTag("neaslator.provider.latency_ms", sw.Elapsed.TotalMilliseconds);
            return new TranslationBatchResult
            {
                IsSuccess = false,
                Translations = [],
                TokenUsage = new(0, 0, 0),
                ErrorMessage = $"HTTP request failed: {ex.Message}",
                IsRetryable = true,
                Latency = sw.Elapsed
            };
        }

        DeepSeekChatResponse? chatResponse;
        using (response)
        {
            try
            {
                chatResponse = await response.Content
                    .ReadFromJsonAsync<DeepSeekChatResponse>(cancellationToken);
            }
            catch (JsonException ex)
            {
                sw.Stop();
                activity?.AddEvent(new ActivityEvent("exception",
                    tags: new ActivityTagsCollection([
                        new("exception.type", ex.GetType().FullName ?? ex.GetType().Name),
                        new("exception.message", ex.Message)
                    ])));
                activity?.SetStatus(ActivityStatusCode.Error, $"JSON parse failed: {ex.Message}");
                activity?.SetTag("neaslator.provider.latency_ms", sw.Elapsed.TotalMilliseconds);
                return new TranslationBatchResult
                {
                    IsSuccess = false,
                    Translations = [],
                    TokenUsage = new(0, 0, 0),
                    ErrorMessage = $"JSON parse failed: {ex.Message}",
                    IsRetryable = true,
                    Latency = sw.Elapsed
                };
            }
        }

        sw.Stop();

        TokenUsage tokenUsage = ExtractTokenUsage(chatResponse);
        activity?.SetTag("neaslator.provider.input_tokens", tokenUsage.InputTokens);
        activity?.SetTag("neaslator.provider.output_tokens", tokenUsage.OutputTokens);
        activity?.SetTag("neaslator.provider.cached_tokens", tokenUsage.CachedTokens);
        activity?.SetTag("neaslator.provider.latency_ms", sw.Elapsed.TotalMilliseconds);

        if (chatResponse?.Choices is not [{ Message.Content: string rawJson }, ..])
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
                Latency = sw.Elapsed
            };
        }

        activity?.SetTag("neaslator.provider.response_length", rawJson.Length);

        string cleaned = rawJson.Trim();
        if (cleaned.StartsWith("```"))
        {
            int firstNewline = cleaned.IndexOf('\n');
            int lastFence = cleaned.LastIndexOf("```");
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
                Latency = sw.Elapsed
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
                Latency = sw.Elapsed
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
                return new TranslationBatchResult
                {
                    IsSuccess = false,
                    Translations = [],
                    TokenUsage = tokenUsage,
                    ErrorMessage = errorMsg,
                    IsRetryable = true,
                    Latency = sw.Elapsed
                };
            }

            if (!seenHashes.Add(item.Hash))
            {
                string errorMsg = $"Duplicate hash {item.Hash} in response";
                activity?.SetStatus(ActivityStatusCode.Error, errorMsg);
                activity?.AddEvent(new ActivityEvent("duplicate_hash",
                    tags: new ActivityTagsCollection([new("hash", item.Hash)])));
                return new TranslationBatchResult
                {
                    IsSuccess = false,
                    Translations = [],
                    TokenUsage = tokenUsage,
                    ErrorMessage = errorMsg,
                IsRetryable = true,
                    Latency = sw.Elapsed
                };
            }

            if (!expectedHashes.Contains(item.Hash))
            {
                string errorMsg = $"Unexpected hash {item.Hash} in response";
                activity?.SetStatus(ActivityStatusCode.Error, errorMsg);
                activity?.AddEvent(new ActivityEvent("unexpected_hash",
                    tags: new ActivityTagsCollection([new("hash", item.Hash)])));
                return new TranslationBatchResult
                {
                    IsSuccess = false,
                    Translations = [],
                    TokenUsage = tokenUsage,
                    ErrorMessage = errorMsg,
                IsRetryable = true,
                    Latency = sw.Elapsed
                };
            }

            if (string.IsNullOrWhiteSpace(item.TranslatedName))
            {
                string errorMsg = $"Empty translated_name for hash {item.Hash}";
                activity?.SetStatus(ActivityStatusCode.Error, errorMsg);
                activity?.AddEvent(new ActivityEvent("empty_translation",
                    tags: new ActivityTagsCollection([new("hash", item.Hash)])));
                return new TranslationBatchResult
                {
                    IsSuccess = false,
                    Translations = [],
                    TokenUsage = tokenUsage,
                    ErrorMessage = errorMsg,
                IsRetryable = true,
                    Latency = sw.Elapsed
                };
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
            Latency = sw.Elapsed
        };
    }

    public async Task<bool> IsHealthyAsync(CancellationToken cancellationToken)
    {
        using Activity? activity = NeaslatorActivitySources.Provider.StartActivity("DeepSeekProvider.HealthCheck");
        activity?.SetTag("neaslator.provider.name", "deepseek");

        try
        {
            HttpResponseMessage response = await _http.GetAsync("/models", cancellationToken);
            bool healthy = response.IsSuccessStatusCode;
            activity?.SetTag("neaslator.provider.healthy", healthy);
            activity?.SetTag("neaslator.provider.health_status", (int)response.StatusCode);
            return healthy;
        }
        catch (Exception ex)
        {
            activity?.AddEvent(new ActivityEvent("exception",
                tags: new ActivityTagsCollection([
                    new("exception.type", ex.GetType().FullName ?? ex.GetType().Name),
                    new("exception.message", ex.Message)
                ])));
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            activity?.SetTag("neaslator.provider.healthy", false);
            return false;
        }
    }

    /// <summary>
    /// Pulls the translated items out of whatever envelope the model chose.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A model is not a schema. Asked for a list, it may return a bare array, the array under a key
    /// it invented, or — for a single item — the object on its own. All three are reasonable readings
    /// of the instruction, and all three carry the translation we paid for.
    /// </para>
    /// <para>
    /// <b>What this replaces was worse than a missing case: it was a silent one.</b> Any object
    /// without a <c>translations</c> key was wrapped as <c>"[" + json + "]"</c>, which deserializes
    /// <i>successfully</i> into one item with every field defaulted — hash <c>0</c>, name
    /// <c>null</c>. For a single-item request the count check then passed, and the run died on
    /// "Unexpected hash 0" with the real translation sitting untouched inside the envelope. 8% of
    /// live single-item calls hit this, concentrated in particular target languages, so those
    /// language/text pairs failed on every retry forever while the error blamed the provider.
    /// </para>
    /// <para>
    /// Returning null means "no list found here" and is reported as a malformed response — which is
    /// retried. Nothing is ever synthesised: an item that cannot be read is an error, never a
    /// default-constructed row.
    /// </para>
    /// </remarks>
    private static List<LlmTranslatedItem>? ExtractItems(string cleaned)
    {
        if (cleaned.StartsWith('['))
            return JsonSerializer.Deserialize<List<LlmTranslatedItem>>(cleaned);

        // Not JSON at all — prose, a refusal, a truncated stream. Deserializing it throws, and the
        // caller reports "JSON parse failed", which names the problem. Returning null here instead
        // would surface as "expected 1 items, got 0": true, useless, and indistinguishable from a
        // model that answered correctly with nothing in it. That flattening of one failure into
        // another is the whole reason this method exists.
        if (!cleaned.StartsWith('{'))
            return JsonSerializer.Deserialize<List<LlmTranslatedItem>>(cleaned);

        using JsonDocument doc = JsonDocument.Parse(cleaned);
        JsonElement root = doc.RootElement;

        // The envelope we now ask for, and the one the model reaches for unprompted most often.
        foreach (string name in KnownEnvelopeNames)
        {
            if (root.TryGetProperty(name, out JsonElement named) && named.ValueKind == JsonValueKind.Array)
                return JsonSerializer.Deserialize<List<LlmTranslatedItem>>(named.GetRawText());
        }

        // An envelope under some other key. Taking the only array of objects present is unambiguous:
        // if there is exactly one, it is the list, whatever the model decided to call it.
        JsonElement? soleArray = null;
        foreach (JsonProperty property in root.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.Array) continue;
            if (property.Value.GetArrayLength() > 0
                && property.Value[0].ValueKind != JsonValueKind.Object) continue;

            if (soleArray is not null) return null;   // ambiguous — refuse rather than guess
            soleArray = property.Value;
        }

        if (soleArray is { } array)
            return JsonSerializer.Deserialize<List<LlmTranslatedItem>>(array.GetRawText());

        // A single item returned on its own. Only accepted when it actually looks like one, so a
        // stray object can never become a phantom row.
        if (root.TryGetProperty("hash", out _) && root.TryGetProperty("translated_name", out _))
        {
            LlmTranslatedItem? single = JsonSerializer.Deserialize<LlmTranslatedItem>(cleaned);
            return single is null ? null : [single];
        }

        return null;
    }

    /// <summary>Envelope keys seen in the wild, plus the one the prompt now asks for.</summary>
    private static readonly string[] KnownEnvelopeNames =
        ["translations", "items", "results", "data", "menu_items"];

    private static TokenUsage ExtractTokenUsage(DeepSeekChatResponse? response)
    {
        if (response?.Usage is null)
            return new(0, 0, 0);
        return new(
            response.Usage.PromptTokens,
            response.Usage.CompletionTokens,
            response.Usage.PromptCacheHitTokens);
    }
}

public sealed class DeepSeekOptions
{
    public string Model { get; set; } = "deepseek-chat";
    public TranslationProviderTier Tier { get; set; } = TranslationProviderTier.Primary;
    public int MaxBatchSize { get; set; } = 20;
    public int MaxConcurrentRequests { get; set; } = 50;
}

internal sealed class DeepSeekChatRequest
{
    [JsonPropertyName("model")] public string Model { get; set; } = default!;
    [JsonPropertyName("messages")] public List<DeepSeekMessage> Messages { get; set; } = [];
    [JsonPropertyName("temperature")] public double Temperature { get; set; }
    [JsonPropertyName("max_tokens")] public int MaxTokens { get; set; }
    [JsonPropertyName("response_format")] public DeepSeekResponseFormat? ResponseFormat { get; set; }
}

internal sealed class DeepSeekMessage
{
    [JsonPropertyName("role")] public string Role { get; set; } = default!;
    [JsonPropertyName("content")] public string Content { get; set; } = default!;
}

internal sealed class DeepSeekResponseFormat
{
    [JsonPropertyName("type")] public string Type { get; set; } = default!;
}

internal sealed class DeepSeekChatResponse
{
    [JsonPropertyName("choices")] public List<DeepSeekChoice>? Choices { get; set; }
    [JsonPropertyName("usage")] public DeepSeekUsage? Usage { get; set; }
}

internal sealed class DeepSeekChoice
{
    [JsonPropertyName("message")] public DeepSeekMessage Message { get; set; } = default!;
}

internal sealed class DeepSeekUsage
{
    [JsonPropertyName("prompt_tokens")] public int PromptTokens { get; set; }
    [JsonPropertyName("completion_tokens")] public int CompletionTokens { get; set; }
    [JsonPropertyName("prompt_cache_hit_tokens")] public int PromptCacheHitTokens { get; set; }
}

internal sealed class LlmTranslatedItem
{
    [JsonPropertyName("hash")] public long Hash { get; set; }
    [JsonPropertyName("translated_name")] public string TranslatedName { get; set; } = default!;
    [JsonPropertyName("translated_description")] public string? TranslatedDescription { get; set; }
}
