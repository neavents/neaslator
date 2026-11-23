using System.Diagnostics;
using Neaslator.Observability;
using Polly.CircuitBreaker;
using Polly.RateLimiting;
using Polly.Timeout;

namespace Neaslator.Infrastructure.Providers;

public sealed class TranslationRouter : ITranslationRouter
{
    private static readonly Dictionary<string, (double InputPerMillion, double OutputPerMillion)> ProviderPricing = new()
    {
        ["deepseek"] = (0.14, 0.28),
        ["gemini"] = (0.10, 0.40),
        ["openai"] = (2.50, 10.00),
        ["anthropic"] = (3.00, 15.00),
        ["google"] = (0.075, 0.30)
    };

    private readonly IReadOnlyList<ProviderRegistration> _providerChain;
    private readonly ILogger<TranslationRouter> _logger;
    private readonly ProviderHealthRegistry? _healthRegistry;

    public TranslationRouter(IReadOnlyList<ProviderRegistration> providerChain, ILogger<TranslationRouter> logger)
        : this(providerChain, logger, healthRegistry: null)
    {
    }

    public TranslationRouter(
        IReadOnlyList<ProviderRegistration> providerChain,
        ILogger<TranslationRouter> logger,
        ProviderHealthRegistry? healthRegistry)
    {
        _providerChain = providerChain;
        _logger = logger;
        _healthRegistry = healthRegistry;
    }

    public async Task<TranslationBatchResult> TranslateAsync(
        TranslationBatchRequest request,
        CancellationToken cancellationToken)
    {
        using Activity? activity = NeaslatorActivitySources.Provider.StartActivity("TranslationRouter.Translate");
        activity?.SetTag("neaslator.source_language", request.SourceLanguageCode);
        activity?.SetTag("neaslator.target_language", request.TargetLanguageCode);
        activity?.SetTag("neaslator.batch_size", request.Items.Count);
        activity?.SetTag("neaslator.venue_type", request.VenueType);
        activity?.SetTag("neaslator.cuisine_type", request.CuisineType);
        activity?.SetTag("neaslator.provider_chain_length", _providerChain.Count);

        List<string> attempted = [];
        List<string> bypassedOrFailed = [];
        string? lastError = null;
        int skippedCount = 0;

        foreach (ProviderRegistration registration in _providerChain)
        {
            if (!registration.IsAvailable)
            {
                skippedCount++;
                activity?.AddEvent(new ActivityEvent("provider_skipped",
                    tags: new ActivityTagsCollection([
                        new("provider", registration.Provider.ProviderName),
                        new("reason", "unavailable_or_unconfigured"),
                        new("tier", registration.Provider.Tier.ToString())
                    ])));
                continue;
            }

            attempted.Add(registration.Provider.ProviderName);

            try
            {
                Stopwatch sw = Stopwatch.StartNew();

                TranslationBatchResult result = await registration.Pipeline
                    .ExecuteAsync(async token =>
                        await registration.Provider.TranslateBatchAsync(request, token),
                        cancellationToken);

                sw.Stop();

                NeaslatorMetrics.ProviderRequests.Add(1,
                    new("provider", registration.Provider.ProviderName),
                    new("status", result.IsSuccess ? "success" : "failure"));
                NeaslatorMetrics.ProviderLatencySeconds.Record(sw.Elapsed.TotalSeconds,
                    new KeyValuePair<string, object?>("provider", registration.Provider.ProviderName));

                if (result.IsSuccess)
                {
                    _healthRegistry?.RecordSuccess(registration.Provider.ProviderName);

                    NeaslatorMetrics.ProviderTokensUsed.Add(result.TokenUsage.InputTokens,
                        new("provider", registration.Provider.ProviderName), new("type", "input"));
                    NeaslatorMetrics.ProviderTokensUsed.Add(result.TokenUsage.OutputTokens,
                        new("provider", registration.Provider.ProviderName), new("type", "output"));
                    NeaslatorMetrics.ProviderTokensUsed.Add(result.TokenUsage.CachedTokens,
                        new("provider", registration.Provider.ProviderName), new("type", "cached"));

                    RecordCostEstimate(registration.Provider.ProviderName, result.TokenUsage);

                    activity?.SetTag("neaslator.provider_used", registration.Provider.ProviderName);
                    activity?.SetTag("neaslator.provider_tier", registration.Provider.Tier.ToString());
                    activity?.SetTag("neaslator.provider_latency_ms", sw.Elapsed.TotalMilliseconds);
                    activity?.SetTag("neaslator.provider_input_tokens", result.TokenUsage.InputTokens);
                    activity?.SetTag("neaslator.provider_output_tokens", result.TokenUsage.OutputTokens);
                    activity?.SetTag("neaslator.provider_cached_tokens", result.TokenUsage.CachedTokens);
                    activity?.SetTag("neaslator.providers_attempted", attempted.Count);
                    activity?.SetTag("neaslator.providers_skipped", skippedCount);

                    if (bypassedOrFailed.Count > 0)
                    {
                        string fromProvider = bypassedOrFailed[^1];
                        _healthRegistry?.RecordFallback(fromProvider, registration.Provider.ProviderName);
                        NeaslatorMetrics.ProviderFallbacks.Add(1,
                            new("from", fromProvider),
                            new("to", registration.Provider.ProviderName));
                        activity?.AddEvent(new ActivityEvent("provider_fallback",
                            tags: new ActivityTagsCollection([
                                new("fallback_from", string.Join(",", bypassedOrFailed)),
                                new("fallback_to", registration.Provider.ProviderName)
                            ])));
                    }

                    return result with { ProviderName = registration.Provider.ProviderName, ProviderTier = registration.Provider.Tier };
                }

                _healthRegistry?.RecordFailure(registration.Provider.ProviderName, result.ErrorMessage);
                bypassedOrFailed.Add(registration.Provider.ProviderName);

                activity?.AddEvent(new ActivityEvent("provider_failure",
                    tags: new ActivityTagsCollection([
                        new("provider", registration.Provider.ProviderName),
                        new("error", result.ErrorMessage ?? "unknown"),
                        new("latency_ms", sw.Elapsed.TotalMilliseconds)
                    ])));

                lastError = result.ErrorMessage;
                _logger.LogWarning("Provider {Provider} returned failure: {Error}",
                    registration.Provider.ProviderName, result.ErrorMessage);
            }
            catch (BrokenCircuitException bce)
            {
                bypassedOrFailed.Add(registration.Provider.ProviderName);
                activity?.AddEvent(new ActivityEvent("circuit_breaker_open",
                    tags: new ActivityTagsCollection([
                        new("provider", registration.Provider.ProviderName),
                        new("exception_type", bce.GetType().Name)
                    ])));
                lastError = $"circuit breaker open ({bce.GetType().Name})";
                _logger.LogWarning("Circuit breaker open for {Provider}",
                    registration.Provider.ProviderName);
            }
            catch (RateLimiterRejectedException rle)
            {
                _healthRegistry?.RecordFailure(registration.Provider.ProviderName, "rate_limited");
                bypassedOrFailed.Add(registration.Provider.ProviderName);
                activity?.AddEvent(new ActivityEvent("rate_limited",
                    tags: new ActivityTagsCollection([
                        new("provider", registration.Provider.ProviderName),
                        new("retry_after_ms", rle.RetryAfter?.TotalMilliseconds ?? -1)
                    ])));
                lastError = "rate limiter rejected the call locally";
                _logger.LogWarning("Rate limiter rejected for {Provider}",
                    registration.Provider.ProviderName);
            }
            catch (TimeoutRejectedException)
            {
                _healthRegistry?.RecordFailure(registration.Provider.ProviderName, "timeout");
                bypassedOrFailed.Add(registration.Provider.ProviderName);
                activity?.AddEvent(new ActivityEvent("provider_timeout",
                    tags: new ActivityTagsCollection([
                        new("provider", registration.Provider.ProviderName)
                    ])));
                lastError = $"provider {registration.Provider.ProviderName} timed out";
                _logger.LogWarning("Timeout rejected for {Provider}",
                    registration.Provider.ProviderName);
            }
        }

        activity?.SetStatus(ActivityStatusCode.Error, "All providers exhausted");
        activity?.SetTag("neaslator.providers_attempted", attempted.Count);
        activity?.SetTag("neaslator.providers_skipped", skippedCount);
        activity?.SetTag("neaslator.all_providers_exhausted", true);

        string reason = lastError is null
            ? "no provider was available to attempt"
            : $"last error: {lastError}";

        throw new InvalidOperationException(
            $"All translation providers failed. Attempted: [{string.Join(", ", attempted)}] — {reason}");
    }

    private static void RecordCostEstimate(string providerName, TokenUsage usage)
    {
        if (!ProviderPricing.TryGetValue(providerName.ToLowerInvariant(), out (double InputPerMillion, double OutputPerMillion) pricing))
            return;

        int billableInputTokens = Math.Max(0, usage.InputTokens - usage.CachedTokens);
        double inputCostCents = billableInputTokens / 1_000_000.0 * pricing.InputPerMillion * 100;
        double outputCostCents = usage.OutputTokens / 1_000_000.0 * pricing.OutputPerMillion * 100;
        double totalCostCents = inputCostCents + outputCostCents;

        NeaslatorMetrics.ProviderCostEstimateCents.Add(totalCostCents,
            new("provider", providerName),
            new("cost_type", "total"));
    }
}
