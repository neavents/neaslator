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
            MaxTokens = _options.MaxOutputTokens,
            ResponseFormat = new() { Type = "json_object" }
        };

        HttpResponseMessage? response = null;
        try
        {
            response = await _http.PostAsJsonAsync("chat/completions", chatRequest, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                string errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
                System.Net.HttpStatusCode status = response.StatusCode;
                System.Net.Http.Headers.RetryConditionHeaderValue? retryAfter = response.Headers.RetryAfter;
                response.Dispose();
                sw.Stop();
                return TranslationResponseParser.HttpFailure(status, errorBody, sw.Elapsed, activity, retryAfter);
            }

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
        DeepSeekChoice? firstChoice = chatResponse?.Choices?.FirstOrDefault();
        bool wasTruncated = string.Equals(firstChoice?.FinishReason, "length", StringComparison.OrdinalIgnoreCase);
        string? rawJson = firstChoice?.Message?.Content;

        return TranslationResponseParser.ParseAndValidate(rawJson, request, tokenUsage, sw.Elapsed, activity, wasTruncated);
    }

    public async Task<bool> IsHealthyAsync(CancellationToken cancellationToken)
    {
        using Activity? activity = NeaslatorActivitySources.Provider.StartActivity("DeepSeekProvider.HealthCheck");
        activity?.SetTag("neaslator.provider.name", "deepseek");

        try
        {
            using HttpResponseMessage response = await _http.GetAsync("models", cancellationToken);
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
    public const string DefaultBaseUrl = "https://api.deepseek.com/v1/";

    public string Model { get; set; } = "deepseek-chat";
    public TranslationProviderTier Tier { get; set; } = TranslationProviderTier.Degraded;
    public int MaxBatchSize { get; set; } = 120;
    public int MaxOutputTokens { get; set; } = 8192;
    public int MaxConcurrentRequests { get; set; } = 50;
    public int RequestsPerMinute { get; set; } = 60;
    public string BaseUrl { get; set; } = DefaultBaseUrl;
    public string? ApiKey { get; set; }

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(ApiKey)
        || !string.Equals(BaseUrl.TrimEnd('/'), DefaultBaseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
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
    [JsonPropertyName("finish_reason")] public string? FinishReason { get; set; }
}

internal sealed class DeepSeekUsage
{
    [JsonPropertyName("prompt_tokens")] public int PromptTokens { get; set; }
    [JsonPropertyName("completion_tokens")] public int CompletionTokens { get; set; }
    [JsonPropertyName("prompt_cache_hit_tokens")] public int PromptCacheHitTokens { get; set; }
}
