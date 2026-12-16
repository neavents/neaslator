using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using Neaslator.Domain.Enums;
using Neaslator.Observability;

namespace Neaslator.Infrastructure.Providers;

/// <summary>
/// OpenAI Chat Completions translation provider using the official <c>POST /v1/chat/completions</c>
/// schema with <c>Authorization: Bearer</c> auth and <c>response_format: json_object</c>.
/// </summary>
public sealed class OpenAiProvider : ITranslationProvider
{
    private readonly HttpClient _http;
    private readonly OpenAiOptions _options;

    public string ProviderName => "openai";
    public TranslationProviderTier Tier => _options.Tier;
    public bool SupportsPrefixCaching => true;
    public int MaxBatchSize => _options.MaxBatchSize;
    public int MaxConcurrentRequests => _options.MaxConcurrentRequests;

    public OpenAiProvider(HttpClient httpClient, IOptions<OpenAiOptions> options)
    {
        _http = httpClient;
        _options = options.Value;
    }

    public async Task<TranslationBatchResult> TranslateBatchAsync(
        TranslationBatchRequest request,
        CancellationToken cancellationToken)
    {
        using Activity? activity = NeaslatorActivitySources.Provider.StartActivity("OpenAiProvider.TranslateBatch");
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

        OpenAiChatRequest payload = new()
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
            using HttpRequestMessage message = new(HttpMethod.Post, "chat/completions")
            {
                Content = JsonContent.Create(payload)
            };
            if (!string.IsNullOrWhiteSpace(_options.ApiKey))
                message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey);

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

        OpenAiChatResponse? chatResponse;
        using (response)
        {
            try
            {
                chatResponse = await response.Content
                    .ReadFromJsonAsync<OpenAiChatResponse>(cancellationToken);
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

        TokenUsage tokenUsage = chatResponse?.Usage is { } u
            ? new TokenUsage(u.PromptTokens, u.CompletionTokens, u.PromptTokensDetails?.CachedTokens ?? 0)
            : new TokenUsage(0, 0, 0);

        OpenAiChoice? firstChoice = chatResponse?.Choices?.FirstOrDefault();
        bool wasTruncated = string.Equals(firstChoice?.FinishReason, "length", StringComparison.OrdinalIgnoreCase);
        string? rawJson = firstChoice?.Message?.Content;
        return TranslationResponseParser.ParseAndValidate(rawJson, request, tokenUsage, Stopwatch.GetElapsedTime(startTicks), activity, wasTruncated);
    }

    public async Task<bool> IsHealthyAsync(CancellationToken cancellationToken)
    {
        using Activity? activity = NeaslatorActivitySources.Provider.StartActivity("OpenAiProvider.HealthCheck");
        activity?.SetTag("neaslator.provider.name", ProviderName);

        try
        {
            using HttpRequestMessage message = new(HttpMethod.Get, "models");
            if (!string.IsNullOrWhiteSpace(_options.ApiKey))
                message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey);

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
}

public sealed class OpenAiOptions
{
    public const string DefaultBaseUrl = "https://api.openai.com/v1/";

    public string Model { get; set; } = "gpt-4o-mini";
    public TranslationProviderTier Tier { get; set; } = TranslationProviderTier.Secondary;
    public int MaxBatchSize { get; set; } = 120;
    public int MaxOutputTokens { get; set; } = 8192;
    public int MaxConcurrentRequests { get; set; } = 30;
    public int RequestsPerMinute { get; set; } = 60;
    public string BaseUrl { get; set; } = DefaultBaseUrl;
    public string? ApiKey { get; set; }

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(ApiKey)
        || !string.Equals(BaseUrl.TrimEnd('/'), DefaultBaseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
}

internal sealed class OpenAiChatRequest
{
    [JsonPropertyName("model")] public string Model { get; set; } = default!;
    [JsonPropertyName("messages")] public List<OpenAiMessage> Messages { get; set; } = [];
    [JsonPropertyName("temperature")] public double Temperature { get; set; }
    [JsonPropertyName("max_tokens")] public int MaxTokens { get; set; }
    [JsonPropertyName("response_format")] public OpenAiResponseFormat? ResponseFormat { get; set; }
}

internal sealed class OpenAiMessage
{
    [JsonPropertyName("role")] public string Role { get; set; } = default!;
    [JsonPropertyName("content")] public string Content { get; set; } = default!;
}

internal sealed class OpenAiResponseFormat
{
    [JsonPropertyName("type")] public string Type { get; set; } = default!;
}

internal sealed class OpenAiChatResponse
{
    [JsonPropertyName("choices")] public List<OpenAiChoice>? Choices { get; set; }
    [JsonPropertyName("usage")] public OpenAiUsage? Usage { get; set; }
}

internal sealed class OpenAiChoice
{
    [JsonPropertyName("message")] public OpenAiMessage Message { get; set; } = default!;
    [JsonPropertyName("finish_reason")] public string? FinishReason { get; set; }
}

internal sealed class OpenAiUsage
{
    [JsonPropertyName("prompt_tokens")] public int PromptTokens { get; set; }
    [JsonPropertyName("completion_tokens")] public int CompletionTokens { get; set; }
    [JsonPropertyName("prompt_tokens_details")] public OpenAiPromptTokensDetails? PromptTokensDetails { get; set; }
}

internal sealed class OpenAiPromptTokensDetails
{
    [JsonPropertyName("cached_tokens")] public int CachedTokens { get; set; }
}
