using Neaslator.Infrastructure.Providers;

namespace Neaslator.Features.ProviderHealth;

public static class ProviderHealthEndpoint
{
    public static void Map(RouteGroupBuilder group)
    {
        group.MapGet("/translate/v1/providers/health",
            (IReadOnlyList<ProviderRegistration> registrations, ProviderHealthRegistry registry, CancellationToken ct) =>
                HandleAllAsync(registrations, registry, ct));
    }

    internal static async Task<IResult> HandleAsync(ITranslationProvider provider, CancellationToken ct)
    {
        bool healthy = await provider.IsHealthyAsync(ct);

        return Results.Ok(new
        {
            provider = provider.ProviderName,
            tier = provider.Tier.ToString(),
            isHealthy = healthy,
            supportsPrefixCaching = provider.SupportsPrefixCaching,
            maxBatchSize = provider.MaxBatchSize,
            maxConcurrentRequests = provider.MaxConcurrentRequests
        });
    }

    internal static async Task<IResult> HandleAllAsync(
        IReadOnlyList<ProviderRegistration> registrations,
        ProviderHealthRegistry registry,
        CancellationToken ct)
    {
        IReadOnlyList<ProviderHealthSnapshot> snapshots = registry.Snapshot();
        List<object> providers = new(registrations.Count);
        bool anyHealthy = false;
        ProviderRegistration? primary = registrations.FirstOrDefault();
        bool primaryHealthy = false;

        foreach (ProviderRegistration reg in registrations)
        {
            bool probeHealthy = reg.IsAvailable && await reg.Provider.IsHealthyAsync(ct);
            ProviderHealthSnapshot? snap = snapshots.FirstOrDefault(
                s => string.Equals(s.ProviderName, reg.Provider.ProviderName, StringComparison.OrdinalIgnoreCase));

            if (reg == primary)
                primaryHealthy = probeHealthy;
            if (probeHealthy)
                anyHealthy = true;

            providers.Add(new
            {
                name = reg.Provider.ProviderName,
                tier = reg.Provider.Tier.ToString(),
                model = snap?.Model ?? string.Empty,
                configured = reg.IsAvailable,
                isHealthy = probeHealthy,
                circuitState = snap?.CircuitState ?? reg.CircuitStateProvider?.CircuitState.ToString() ?? "Closed",
                supportsPrefixCaching = reg.Provider.SupportsPrefixCaching,
                maxBatchSize = reg.Provider.MaxBatchSize,
                maxConcurrentRequests = reg.Provider.MaxConcurrentRequests,
                lastSuccessAt = snap?.LastSuccessAt,
                lastFailureAt = snap?.LastFailureAt,
                lastFailureReason = snap?.LastFailureReason,
                consecutiveFailures = snap?.ConsecutiveFailures ?? 0,
                totalRequests = snap?.TotalRequests ?? 0,
                totalFailures = snap?.TotalFailures ?? 0,
                totalFallbacksFrom = snap?.TotalFallbacksFrom ?? 0,
                totalFallbacksTo = snap?.TotalFallbacksTo ?? 0
            });
        }

        return Results.Ok(new
        {
            provider = primary?.Provider.ProviderName ?? "none",
            tier = primary?.Provider.Tier.ToString() ?? "Primary",
            isHealthy = primaryHealthy || anyHealthy,
            supportsPrefixCaching = primary?.Provider.SupportsPrefixCaching ?? false,
            maxBatchSize = primary?.Provider.MaxBatchSize ?? 0,
            maxConcurrentRequests = primary?.Provider.MaxConcurrentRequests ?? 0,
            providers
        });
    }
}
