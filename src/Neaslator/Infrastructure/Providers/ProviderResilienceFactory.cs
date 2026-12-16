using Neaslator.Observability;
using Polly;
using Polly.CircuitBreaker;
using Polly.Retry;
using Polly.Timeout;

namespace Neaslator.Infrastructure.Providers;

public sealed class ProviderResilienceOptions
{
    public int MaxRetryAttempts { get; set; } = 2;
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(1);
    public int CircuitMinimumThroughput { get; set; } = 5;
    public double CircuitFailureRatio { get; set; } = 0.5;
    public TimeSpan CircuitSamplingDuration { get; set; } = TimeSpan.FromSeconds(60);
    public TimeSpan CircuitBreakDuration { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromSeconds(60);
}

public static class ProviderResilienceFactory
{
    public static ResiliencePipeline<TranslationBatchResult> CreatePipeline(
        string providerName,
        TimeProvider timeProvider,
        CircuitBreakerStateProvider stateProvider,
        ILogger logger,
        ProviderResilienceOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerName);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(stateProvider);
        ArgumentNullException.ThrowIfNull(logger);

        ProviderResilienceOptions cfg = options ?? new ProviderResilienceOptions();

        var builder = new ResiliencePipelineBuilder<TranslationBatchResult>
        {
            TimeProvider = timeProvider
        };

        builder.AddCircuitBreaker(new CircuitBreakerStrategyOptions<TranslationBatchResult>
        {
            FailureRatio = cfg.CircuitFailureRatio,
            MinimumThroughput = cfg.CircuitMinimumThroughput,
            SamplingDuration = cfg.CircuitSamplingDuration,
            BreakDuration = cfg.CircuitBreakDuration,
            StateProvider = stateProvider,
            ShouldHandle = new PredicateBuilder<TranslationBatchResult>()
                .Handle<TimeoutRejectedException>()
                .Handle<Exception>(ex => ex is not OperationCanceledException)
                .HandleResult(static result => !result.IsSuccess),
            OnOpened = args =>
            {
                NeaslatorMetrics.ProviderCircuitStateChanges.Add(1,
                    new("provider", providerName),
                    new("state", "open"));
                logger.LogWarning("Circuit breaker OPENED for provider {Provider} for {BreakDuration}s",
                    providerName, args.BreakDuration.TotalSeconds);
                return ValueTask.CompletedTask;
            },
            OnClosed = _ =>
            {
                NeaslatorMetrics.ProviderCircuitStateChanges.Add(1,
                    new("provider", providerName),
                    new("state", "closed"));
                logger.LogInformation("Circuit breaker CLOSED for provider {Provider}", providerName);
                return ValueTask.CompletedTask;
            },
            OnHalfOpened = _ =>
            {
                NeaslatorMetrics.ProviderCircuitStateChanges.Add(1,
                    new("provider", providerName),
                    new("state", "half_open"));
                logger.LogInformation("Circuit breaker HALF-OPEN for provider {Provider}", providerName);
                return ValueTask.CompletedTask;
            }
        });

        if (cfg.MaxRetryAttempts > 0)
        {
            builder.AddRetry(new RetryStrategyOptions<TranslationBatchResult>
            {
                MaxRetryAttempts = cfg.MaxRetryAttempts,
                Delay = cfg.RetryDelay,
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = true,
                DelayGenerator = static args =>
                    args.Outcome.Result?.RetryAfter is { } retryAfter
                        ? ValueTask.FromResult<TimeSpan?>(retryAfter)
                        : ValueTask.FromResult<TimeSpan?>(null),
                ShouldHandle = new PredicateBuilder<TranslationBatchResult>()
                    .Handle<TimeoutRejectedException>()
                    .Handle<Exception>(ex => ex is not OperationCanceledException)
                    .HandleResult(static result => !result.IsSuccess && result.IsRetryable)
            });
        }

        builder.AddTimeout(new TimeoutStrategyOptions
        {
            Timeout = cfg.AttemptTimeout
        });

        return builder.Build();
    }
}
