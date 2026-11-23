using System.Collections.Concurrent;
using Neaslator.Domain.Enums;
using Polly.CircuitBreaker;

namespace Neaslator.Infrastructure.Providers;

public sealed record ProviderHealthSnapshot(
    string ProviderName,
    TranslationProviderTier Tier,
    string Model,
    bool Configured,
    string CircuitState,
    DateTimeOffset? LastSuccessAt,
    DateTimeOffset? LastFailureAt,
    string? LastFailureReason,
    int ConsecutiveFailures,
    long TotalRequests,
    long TotalFailures,
    long TotalFallbacksFrom,
    long TotalFallbacksTo);

/// <summary>
/// Thread-safe, <see cref="TimeProvider"/>-driven registry of translation provider health,
/// live Polly circuit-breaker state, and failover counters.
/// </summary>
public sealed class ProviderHealthRegistry
{
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _order = [];
    private readonly object _orderLock = new();

    public ProviderHealthRegistry(TimeProvider clock)
    {
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    public void Register(
        string providerName,
        TranslationProviderTier tier,
        string model,
        bool configured,
        CircuitBreakerStateProvider? stateProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerName);

        _entries.AddOrUpdate(
            providerName,
            _ =>
            {
                lock (_orderLock)
                {
                    if (!_order.Contains(providerName, StringComparer.OrdinalIgnoreCase))
                        _order.Add(providerName);
                }

                return new Entry(providerName, tier, model, configured, stateProvider);
            },
            (_, existing) =>
            {
                existing.Tier = tier;
                existing.Model = model;
                existing.Configured = configured;
                existing.StateProvider = stateProvider ?? existing.StateProvider;
                return existing;
            });
    }

    public void RecordSuccess(string providerName)
    {
        if (!_entries.TryGetValue(providerName, out Entry? entry))
            return;

        DateTimeOffset now = _clock.GetUtcNow();
        lock (entry.Sync)
        {
            entry.TotalRequests++;
            entry.ConsecutiveFailures = 0;
            entry.LastSuccessAt = now;
        }
    }

    public void RecordFailure(string providerName, string? reason)
    {
        if (!_entries.TryGetValue(providerName, out Entry? entry))
            return;

        DateTimeOffset now = _clock.GetUtcNow();
        lock (entry.Sync)
        {
            entry.TotalRequests++;
            entry.TotalFailures++;
            entry.ConsecutiveFailures++;
            entry.LastFailureAt = now;
            entry.LastFailureReason = reason;
        }
    }

    public void RecordFallback(string fromProvider, string toProvider)
    {
        if (_entries.TryGetValue(fromProvider, out Entry? fromEntry))
        {
            lock (fromEntry.Sync)
                fromEntry.TotalFallbacksFrom++;
        }

        if (_entries.TryGetValue(toProvider, out Entry? toEntry))
        {
            lock (toEntry.Sync)
                toEntry.TotalFallbacksTo++;
        }
    }

    public IReadOnlyList<ProviderHealthSnapshot> Snapshot()
    {
        List<string> names;
        lock (_orderLock)
            names = [.. _order];

        List<ProviderHealthSnapshot> result = new(names.Count);
        foreach (string name in names)
        {
            if (!_entries.TryGetValue(name, out Entry? entry))
                continue;

            lock (entry.Sync)
            {
                string circuitState = entry.StateProvider?.CircuitState.ToString() ?? "Closed";
                result.Add(new ProviderHealthSnapshot(
                    entry.ProviderName,
                    entry.Tier,
                    entry.Model,
                    entry.Configured,
                    circuitState,
                    entry.LastSuccessAt,
                    entry.LastFailureAt,
                    entry.LastFailureReason,
                    entry.ConsecutiveFailures,
                    entry.TotalRequests,
                    entry.TotalFailures,
                    entry.TotalFallbacksFrom,
                    entry.TotalFallbacksTo));
            }
        }

        return result;
    }

    private sealed class Entry(
        string providerName,
        TranslationProviderTier tier,
        string model,
        bool configured,
        CircuitBreakerStateProvider? stateProvider)
    {
        public object Sync { get; } = new();
        public string ProviderName { get; } = providerName;
        public TranslationProviderTier Tier { get; set; } = tier;
        public string Model { get; set; } = model;
        public bool Configured { get; set; } = configured;
        public CircuitBreakerStateProvider? StateProvider { get; set; } = stateProvider;
        public DateTimeOffset? LastSuccessAt { get; set; }
        public DateTimeOffset? LastFailureAt { get; set; }
        public string? LastFailureReason { get; set; }
        public int ConsecutiveFailures { get; set; }
        public long TotalRequests { get; set; }
        public long TotalFailures { get; set; }
        public long TotalFallbacksFrom { get; set; }
        public long TotalFallbacksTo { get; set; }
    }
}
