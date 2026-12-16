using System.Collections.Concurrent;
using System.Threading.RateLimiting;

namespace Neaslator.Infrastructure.Providers;

public interface IProviderRateGate : IDisposable
{
    ValueTask<RateLimitLease> AcquireAsync(string providerName, CancellationToken cancellationToken);
}

public sealed record ProviderRateLimitConfig(int MaxConcurrentRequests, int RequestsPerMinute);

/// <summary>
/// Process-wide singleton rate & concurrency gate per LLM provider, shared across all
/// MassTransit consumers, /on-demand, /batch, and background jobs.
/// </summary>
public sealed class ProviderRateGate : IProviderRateGate
{
    private readonly ConcurrentDictionary<string, RateLimiter> _limiters = new(StringComparer.OrdinalIgnoreCase);

    public ProviderRateGate(IReadOnlyDictionary<string, ProviderRateLimitConfig> configs)
    {
        foreach ((string provider, ProviderRateLimitConfig cfg) in configs)
        {
            int maxConcurrent = Math.Max(1, cfg.MaxConcurrentRequests);
            int rpm = Math.Max(1, cfg.RequestsPerMinute);

            ConcurrencyLimiter concurrency = new(new ConcurrencyLimiterOptions
            {
                PermitLimit = maxConcurrent,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = Math.Max(100, maxConcurrent * 8)
            });

            TokenBucketRateLimiter rpmLimiter = new(new TokenBucketRateLimiterOptions
            {
                TokenLimit = rpm,
                TokensPerPeriod = Math.Max(1, rpm / 6),
                ReplenishmentPeriod = TimeSpan.FromSeconds(10),
                AutoReplenishment = true,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = Math.Max(100, rpm * 4)
            });

            _limiters[provider] = RateLimiter.CreateChained(concurrency, rpmLimiter);
        }
    }

    public async ValueTask<RateLimitLease> AcquireAsync(string providerName, CancellationToken cancellationToken)
    {
        if (!_limiters.TryGetValue(providerName, out RateLimiter? limiter))
            return NoOpLease.Instance;

        return await limiter.AcquireAsync(permitCount: 1, cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        foreach (RateLimiter limiter in _limiters.Values)
            limiter.Dispose();
        _limiters.Clear();
    }

    private sealed class NoOpLease : RateLimitLease
    {
        public static readonly NoOpLease Instance = new();
        public override bool IsAcquired => true;
        public override IEnumerable<string> MetadataNames => [];
        public override bool TryGetMetadata(string metadataName, out object? metadata)
        {
            metadata = null;
            return false;
        }
    }
}
