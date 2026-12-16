using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using Neaslator.Domain.Enums;
using Neaslator.Observability;

namespace Neaslator.Infrastructure.Providers;

/// <summary>
/// Google Gemini Flash translation provider using the official Gemini <c>generateContent</c> wire format
/// (<c>system_instruction</c>, <c>contents</c>, <c>generationConfig</c>, <c>x-goog-api-key</c> header).
/// </summary>
public sealed class GeminiProvider : ITranslationProvider
{
    private readonly HttpClient _http;
    private readonly GeminiOptions _options;

    public string ProviderName => "gemini";
    public TranslationProviderTier Tier => _options.Tier;
    public bool SupportsPrefixCaching => false;
    public int MaxBatchSize => _options.MaxBatchSize;
    public int MaxConcurrentRequests => _options.MaxConcurrentRequests;

    public GeminiProvider(HttpClient httpClient, IOptions<GeminiOptions> options)
    {
        _http = httpClient;
        _options = options.Value;
    }

    public async Task<TranslationBatchResult> TranslateBatchAsync(
        TranslationBatchRequest request,
        CancellationToken cancellationToken)
    {
        using Activity? activity = NeaslatorActivitySources.Provider.StartActivity("GeminiProvider.TranslateBatch");
        activity?.SetTag("neaslator.provider.name", ProviderName);
        activity?.SetTag("neaslator.provider.model", _options.Model);
        activity?.SetTag("neaslator.provider.batch_size", request.Items.Count);
        activity?.SetTag("neaslator.provider.source_language", request.SourceLanguageCode);
        activity?.SetTag("neaslator.provider.target_language", request.TargetLanguageCode);

        long startTicks = Stopwatch.GetTimestamp();

        string systemPrompt = TranslationPromptBuilder.BuildSystemPrompt(
            request.VenueType,
            request.CuisineType,
            request.SourceLanguageCode,
            request.TargetLanguageCode);

        string userPayload = TranslationPromptBuilder.BuildUserPayload(
            request.SectionName,
            request.Items);

        GeminiGenerateContentRequest payload = new()
        {
            SystemInstruction = new GeminiContent
            {
                Parts = [new GeminiPart { Text = systemPrompt }]
            },
            Contents =
            [
                new GeminiContent
                {
                    Role = "user",
                    Parts = [new GeminiPart { Text = userPayload }]
                }
            ],
            GenerationConfig = new GeminiGenerationConfig
            {
                Temperature = 0.1,
                MaxOutputTokens = _options.MaxOutputTokens,
                ResponseMimeType = "application/json",
                ThinkingConfig = BuildThinkingConfig(_options.Model, _options.DisableThinking)
            }
        };

        HttpResponseMessage? response = null;
        try
        {
            using HttpRequestMessage message = new(HttpMethod.Post, $"models/{_options.Model}:generateContent")
            {
                Content = JsonContent.Create(payload)
            };
            if (!string.IsNullOrWhiteSpace(_options.ApiKey))
                message.Headers.TryAddWithoutValidation("x-goog-api-key", _options.ApiKey);

            response = await _http.SendAsync(message, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                string errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
                System.Net.HttpStatusCode status = response.StatusCode;
                System.Net.Http.Headers.RetryConditionHeaderValue? retryAfter = response.Headers.RetryAfter;
                response.Dispose();
                return TranslationResponseParser.HttpFailure(status, errorBody, Stopwatch.GetElapsedTime(startTicks), activity, retryAfter);
            }

            activity?.SetTag("neaslator.provider.http_status", (int)response.StatusCode);
        }
        catch (HttpRequestException ex)
        {
            response?.Dispose();
            TimeSpan elapsed = Stopwatch.GetElapsedTime(startTicks);
            activity?.AddEvent(new ActivityEvent("exception",
                tags: new ActivityTagsCollection([
                    new("exception.type", ex.GetType().FullName ?? ex.GetType().Name),
                    new("exception.message", ex.Message)
                ])));
            activity?.SetStatus(ActivityStatusCode.Error, $"HTTP request failed: {ex.Message}");
            activity?.SetTag("neaslator.provider.latency_ms", elapsed.TotalMilliseconds);
            return new TranslationBatchResult
            {
                IsSuccess = false,
                Translations = [],
                TokenUsage = new(0, 0, 0),
                ErrorMessage = $"HTTP request failed: {ex.Message}",
                IsRetryable = true,
                Latency = elapsed
            };
        }

        GeminiGenerateContentResponse? geminiResponse;
        using (response)
        {
            try
            {
                geminiResponse = await response.Content
                    .ReadFromJsonAsync<GeminiGenerateContentResponse>(cancellationToken);
            }
            catch (JsonException ex)
            {
                TimeSpan elapsed = Stopwatch.GetElapsedTime(startTicks);
                activity?.SetStatus(ActivityStatusCode.Error, $"JSON parse failed: {ex.Message}");
                activity?.SetTag("neaslator.provider.latency_ms", elapsed.TotalMilliseconds);
                return new TranslationBatchResult
                {
                    IsSuccess = false,
                    Translations = [],
                    TokenUsage = new(0, 0, 0),
                    ErrorMessage = $"JSON parse failed: {ex.Message}",
                    IsRetryable = true,
                    Latency = elapsed
                };
            }
        }

        TokenUsage tokenUsage = geminiResponse?.UsageMetadata is { } u
            ? new TokenUsage(u.PromptTokenCount, u.CandidatesTokenCount, u.CachedContentTokenCount)
            : new TokenUsage(0, 0, 0);

        bool wasTruncated = string.Equals(
            geminiResponse?.Candidates?.FirstOrDefault()?.FinishReason,
            "MAX_TOKENS",
            StringComparison.OrdinalIgnoreCase);

        string? rawJson = ExtractText(geminiResponse);
        return TranslationResponseParser.ParseAndValidate(rawJson, request, tokenUsage, Stopwatch.GetElapsedTime(startTicks), activity, wasTruncated);
    }

    public async Task<bool> IsHealthyAsync(CancellationToken cancellationToken)
    {
        using Activity? activity = NeaslatorActivitySources.Provider.StartActivity("GeminiProvider.HealthCheck");
        activity?.SetTag("neaslator.provider.name", ProviderName);

        try
        {
            using HttpRequestMessage message = new(HttpMethod.Get, $"models/{_options.Model}");
            if (!string.IsNullOrWhiteSpace(_options.ApiKey))
                message.Headers.TryAddWithoutValidation("x-goog-api-key", _options.ApiKey);

            using HttpResponseMessage response = await _http.SendAsync(message, cancellationToken);
            bool healthy = response.IsSuccessStatusCode;
            activity?.SetTag("neaslator.provider.healthy", healthy);
            activity?.SetTag("neaslator.provider.health_status", (int)response.StatusCode);
            return healthy;
        }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            activity?.SetTag("neaslator.provider.healthy", false);
            return false;
        }
    }

    internal static GeminiThinkingConfig? BuildThinkingConfig(string model, bool disableThinking)
    {
        if (!disableThinking)
            return null;

        // Gemini 3 and Gemini 4 models reject thinkingBudget with 400 INVALID_ARGUMENT
        // and expect discrete thinkingLevel tiers (MINIMAL, LOW, MEDIUM, HIGH).
        if (UsesThinkingLevel(model))
            return new GeminiThinkingConfig { ThinkingLevel = "MINIMAL" };

        return new GeminiThinkingConfig { ThinkingBudget = 0 };
    }

    internal static bool UsesThinkingLevel(string model) =>
        model.StartsWith("gemini-3", StringComparison.OrdinalIgnoreCase)
        || model.StartsWith("gemini-4", StringComparison.OrdinalIgnoreCase);

    private static string? ExtractText(GeminiGenerateContentResponse? response)
    {
        List<GeminiPart>? parts = response?.Candidates?.FirstOrDefault()?.Content?.Parts;
        if (parts is null || parts.Count == 0)
            return null;

        string joined = string.Concat(parts.Select(p => p.Text));
        return string.IsNullOrEmpty(joined) ? null : joined;
    }
}

public sealed class GeminiOptions
{
    public const string DefaultBaseUrl = "https://generativelanguage.googleapis.com/v1beta/";

    public string Model { get; set; } = "gemini-3.1-flash-lite";
    public TranslationProviderTier Tier { get; set; } = TranslationProviderTier.Primary;
    public int MaxBatchSize { get; set; } = 200;
    public int MaxOutputTokens { get; set; } = 16384;
    public bool DisableThinking { get; set; } = true;
    public int MaxConcurrentRequests { get; set; } = 30;
    public int RequestsPerMinute { get; set; } = 60;
    public string BaseUrl { get; set; } = DefaultBaseUrl;
    public string? ApiKey { get; set; }

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(ApiKey)
        || !string.Equals(BaseUrl.TrimEnd('/'), DefaultBaseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
}

internal sealed class GeminiGenerateContentRequest
{
    [JsonPropertyName("system_instruction")] public GeminiContent? SystemInstruction { get; set; }
    [JsonPropertyName("contents")] public List<GeminiContent> Contents { get; set; } = [];
    [JsonPropertyName("generationConfig")] public GeminiGenerationConfig? GenerationConfig { get; set; }
}

internal sealed class GeminiContent
{
    [JsonPropertyName("role")] public string? Role { get; set; }
    [JsonPropertyName("parts")] public List<GeminiPart> Parts { get; set; } = [];
}

internal sealed class GeminiPart
{
    [JsonPropertyName("text")] public string Text { get; set; } = default!;
}

internal sealed class GeminiGenerationConfig
{
    [JsonPropertyName("temperature")] public double Temperature { get; set; }
    [JsonPropertyName("maxOutputTokens")] public int MaxOutputTokens { get; set; }
    [JsonPropertyName("responseMimeType")] public string? ResponseMimeType { get; set; }
    [JsonPropertyName("thinkingConfig")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GeminiThinkingConfig? ThinkingConfig { get; set; }
}

internal sealed class GeminiThinkingConfig
{
    [JsonPropertyName("thinkingBudget")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ThinkingBudget { get; set; }

    [JsonPropertyName("thinkingLevel")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ThinkingLevel { get; set; }
}

internal sealed class GeminiGenerateContentResponse
{
    [JsonPropertyName("candidates")] public List<GeminiCandidate>? Candidates { get; set; }
    [JsonPropertyName("usageMetadata")] public GeminiUsageMetadata? UsageMetadata { get; set; }
}

internal sealed class GeminiCandidate
{
    [JsonPropertyName("content")] public GeminiContent? Content { get; set; }
    [JsonPropertyName("finishReason")] public string? FinishReason { get; set; }
}

internal sealed class GeminiUsageMetadata
{
    [JsonPropertyName("promptTokenCount")] public int PromptTokenCount { get; set; }
    [JsonPropertyName("candidatesTokenCount")] public int CandidatesTokenCount { get; set; }
    [JsonPropertyName("cachedContentTokenCount")] public int CachedContentTokenCount { get; set; }
}
