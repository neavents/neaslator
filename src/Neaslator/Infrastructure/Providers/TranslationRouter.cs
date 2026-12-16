using System.Diagnostics;
using System.Threading.RateLimiting;
using Neaslator.Observability;
using Polly.CircuitBreaker;
using Polly.RateLimiting;
using Polly.Timeout;

namespace Neaslator.Infrastructure.Providers;

public sealed class TranslationRouter : ITranslationRouter
{
    private const int MaxTruncationBisectionDepth = 3;

    private static readonly Dictionary<string, (double InputPerMillion, double OutputPerMillion)> ProviderPricing = new()
    {
        ["deepseek"] = (0.14, 0.28),
        ["gemini"] = (0.10, 0.40),
        ["openai"] = (0.15, 0.60),
        ["anthropic"] = (3.00, 15.00),
        ["google"] = (0.075, 0.30)
    };

    private readonly IReadOnlyList<ProviderRegistration> _providerChain;
    private readonly ILogger<TranslationRouter> _logger;
    private readonly ProviderHealthRegistry? _healthRegistry;
    private readonly IProviderRateGate? _rateGate;

    public TranslationRouter(IReadOnlyList<ProviderRegistration> providerChain, ILogger<TranslationRouter> logger)
        : this(providerChain, logger, healthRegistry: null, rateGate: null)
    {
    }

    public TranslationRouter(
        IReadOnlyList<ProviderRegistration> providerChain,
        ILogger<TranslationRouter> logger,
        ProviderHealthRegistry? healthRegistry,
        IProviderRateGate? rateGate = null)
    {
        _providerChain = providerChain;
        _logger = logger;
        _healthRegistry = healthRegistry;
        _rateGate = rateGate;
    }

    public Task<TranslationBatchResult> TranslateAsync(
        TranslationBatchRequest request,
        CancellationToken cancellationToken) =>
        TranslateCoreAsync(request, depth: 0, cancellationToken);

    private async Task<TranslationBatchResult> TranslateCoreAsync(
        TranslationBatchRequest request,
        int depth,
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

                TranslationBatchResult result;
                if (_rateGate is not null)
                {
                    using RateLimitLease lease = await _rateGate.AcquireAsync(registration.Provider.ProviderName, cancellationToken);
                    if (!lease.IsAcquired)
                        throw new RateLimiterRejectedException();

                    result = await registration.Pipeline
                        .ExecuteAsync(async token =>
                            await registration.Provider.TranslateBatchAsync(request, token),
                            cancellationToken);
                }
                else
                {
                    result = await registration.Pipeline
                        .ExecuteAsync(async token =>
                            await registration.Provider.TranslateBatchAsync(request, token),
                            cancellationToken);
                }

                sw.Stop();

                NeaslatorMetrics.ProviderRequests.Add(1,
                    new("provider", registration.Provider.ProviderName),
                    new("status", result.IsSuccess ? "success" : "failure"));
                NeaslatorMetrics.ProviderLatencySeconds.Record(sw.Elapsed.TotalSeconds,
                    new KeyValuePair<string, object?>("provider", registration.Provider.ProviderName));

                if (result.TokenUsage.InputTokens > 0 || result.TokenUsage.OutputTokens > 0)
                {
                    NeaslatorMetrics.ProviderTokensUsed.Add(result.TokenUsage.InputTokens,
                        new("provider", registration.Provider.ProviderName), new("type", "input"));
                    NeaslatorMetrics.ProviderTokensUsed.Add(result.TokenUsage.OutputTokens,
                        new("provider", registration.Provider.ProviderName), new("type", "output"));
                    NeaslatorMetrics.ProviderTokensUsed.Add(result.TokenUsage.CachedTokens,
                        new("provider", registration.Provider.ProviderName), new("type", "cached"));
                    RecordCostEstimate(registration.Provider.ProviderName, result.TokenUsage);
                }

                if (result.IsSuccess)
                {
                    _healthRegistry?.RecordSuccess(registration.Provider.ProviderName);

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

                if (result.WasTruncated && request.Items.Count > 1 && depth < MaxTruncationBisectionDepth)
                {
                    _logger.LogWarning(
                        "Provider {Provider} truncated a {Count}-item batch for {TargetLang}; bisecting (depth {Depth})",
                        registration.Provider.ProviderName, request.Items.Count, request.TargetLanguageCode, depth + 1);
                    return await BisectAndTranslateAsync(request, depth + 1, cancellationToken);
                }

                _healthRegistry?.RecordFailure(registration.Provider.ProviderName, result.ErrorMessage);
                bypassedOrFailed.Add(registration.Provider.ProviderName);

                activity?.AddEvent(new ActivityEvent("provider_failure",
                    tags: new ActivityTagsCollection([
                        new("provider", registration.Provider.ProviderName),
                        new("error", result.ErrorMessage ?? "unknown"),
                        new("error_code", result.ErrorCode ?? "unknown"),
                        new("latency_ms", sw.Elapsed.TotalMilliseconds)
                    ])));

                lastError = result.ErrorMessage;
                _logger.LogWarning("Provider {Provider} returned failure ({ErrorCode}): {Error}",
                    registration.Provider.ProviderName, result.ErrorCode ?? "unknown", result.ErrorMessage);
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
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                _healthRegistry?.RecordFailure(registration.Provider.ProviderName, "http_timeout");
                bypassedOrFailed.Add(registration.Provider.ProviderName);
                lastError = $"provider {registration.Provider.ProviderName} HTTP request timed out";
                _logger.LogWarning("HTTP timeout for {Provider}; failing over",
                    registration.Provider.ProviderName);
            }
            catch (IOException ioEx)
            {
                _healthRegistry?.RecordFailure(registration.Provider.ProviderName, ioEx.Message);
                bypassedOrFailed.Add(registration.Provider.ProviderName);
                lastError = $"provider {registration.Provider.ProviderName} I/O error: {ioEx.Message}";
                _logger.LogWarning(ioEx, "I/O failure for {Provider}; failing over",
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

    private async Task<TranslationBatchResult> BisectAndTranslateAsync(
        TranslationBatchRequest request,
        int nextDepth,
        CancellationToken cancellationToken)
    {
        int mid = request.Items.Count / 2;
        TranslationBatchRequest leftReq = request with { Items = request.Items.Take(mid).ToList() };
        TranslationBatchRequest rightReq = request with { Items = request.Items.Skip(mid).ToList() };

        TranslationBatchResult left = await TranslateCoreAsync(leftReq, nextDepth, cancellationToken);
        TranslationBatchResult right = await TranslateCoreAsync(rightReq, nextDepth, cancellationToken);

        List<TranslatedUnit> combined = new(left.Translations.Count + right.Translations.Count);
        combined.AddRange(left.Translations);
        combined.AddRange(right.Translations);

        return new TranslationBatchResult
        {
            IsSuccess = true,
            Translations = combined,
            TokenUsage = new TokenUsage(
                left.TokenUsage.InputTokens + right.TokenUsage.InputTokens,
                left.TokenUsage.OutputTokens + right.TokenUsage.OutputTokens,
                left.TokenUsage.CachedTokens + right.TokenUsage.CachedTokens),
            Latency = left.Latency + right.Latency,
            ProviderName = left.ProviderName,
            ProviderTier = left.ProviderTier > right.ProviderTier ? left.ProviderTier : right.ProviderTier
        };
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
