using System.Collections.Concurrent;
using Microsoft.Extensions.Options;

namespace Neaslator.Features.OnDemandTranslation;

public sealed class OnDemandTranslationOptions
{
    public const int DefaultMaxTextLength = 4_000;
    public const int DefaultMaxPayloadBytes = 16 * 1024;
    public const int DefaultMaxLanguageCodeLength = 10;
    public const int DefaultMaxContextLength = 128;
    public const int DefaultRateLimitPermitLimit = 60;
    public const int DefaultRateLimitWindowSeconds = 60;

    public int MaxTextLength { get; set; } = DefaultMaxTextLength;
    public int MaxPayloadBytes { get; set; } = DefaultMaxPayloadBytes;
    public int MaxLanguageCodeLength { get; set; } = DefaultMaxLanguageCodeLength;
    public int MaxContextLength { get; set; } = DefaultMaxContextLength;
    public int RateLimitPermitLimit { get; set; } = DefaultRateLimitPermitLimit;
    public int RateLimitWindowSeconds { get; set; } = DefaultRateLimitWindowSeconds;
}

public readonly record struct RateLimitDecision(bool Allowed, int RetryAfterSeconds, int Remaining);

/// <summary>
/// Deterministic, per-tenant fixed-window rate limiter backed by <see cref="TimeProvider"/>.
/// Tenant A exhausting its quota never degrades or blocks Tenant B.
/// </summary>
public sealed class TenantOnDemandRateLimiter
{
    private readonly TimeProvider _clock;
    private readonly OnDemandTranslationOptions _options;
    private readonly ConcurrentDictionary<string, Bucket> _buckets = new(StringComparer.Ordinal);

    public TenantOnDemandRateLimiter(TimeProvider clock, IOptions<OnDemandTranslationOptions> options)
    {
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
    }

    public RateLimitDecision TryAcquire(GatewayCaller caller, HttpRequest? request = null)
    {
        int limit = _options.RateLimitPermitLimit;
        if (limit <= 0)
            return new RateLimitDecision(true, 0, int.MaxValue);

        int windowSeconds = Math.Max(1, _options.RateLimitWindowSeconds);
        TimeSpan window = TimeSpan.FromSeconds(windowSeconds);
        DateTimeOffset now = _clock.GetUtcNow();

        string key = PartitionKey(caller, request);
        Bucket bucket = _buckets.GetOrAdd(key, _ => new Bucket(now));

        lock (bucket.Sync)
        {
            if (now - bucket.WindowStart >= window)
            {
                bucket.WindowStart = now;
                bucket.Count = 0;
            }

            if (bucket.Count >= limit)
            {
                TimeSpan remaining = window - (now - bucket.WindowStart);
                int retryAfter = Math.Max(1, (int)Math.Ceiling(remaining.TotalSeconds));
                return new RateLimitDecision(false, retryAfter, 0);
            }

            bucket.Count++;
            return new RateLimitDecision(true, 0, Math.Max(0, limit - bucket.Count));
        }
    }

    internal static string PartitionKey(GatewayCaller caller, HttpRequest? request)
    {
        if (caller.TenantId is { } tenantId)
            return $"tenant:{tenantId}";

        if (request is not null)
        {
            string? userId = request.Headers["X-User-Id"].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(userId))
                return $"user:{userId.Trim()}";
        }

        return caller.IsServiceCall ? "service" : "anonymous";
    }

    private sealed class Bucket(DateTimeOffset windowStart)
    {
        public object Sync { get; } = new();
        public DateTimeOffset WindowStart { get; set; } = windowStart;
        public int Count { get; set; }
    }
}
