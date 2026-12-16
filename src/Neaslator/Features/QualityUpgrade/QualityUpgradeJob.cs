using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Neaslator.Domain.Entities;
using Neaslator.Domain.Enums;
using Neaslator.Infrastructure.Cache;
using Neaslator.Infrastructure.Providers;
using Neaslator.Observability;
using Neaslator.Persistence;

namespace Neaslator.Features.QualityUpgrade;

public sealed class QualityUpgradeJob : BackgroundService
{
    private const int MaxBatchSize = 20;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<QualityUpgradeJob> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly QualityUpgradeTracker? _tracker;
    private static readonly TimeSpan _interval = TimeSpan.FromHours(6);

    public QualityUpgradeJob(
        IServiceScopeFactory scopeFactory,
        ILogger<QualityUpgradeJob> logger,
        TimeProvider? timeProvider = null,
        QualityUpgradeTracker? tracker = null)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _tracker = tracker;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_interval, _timeProvider, stoppingToken);
                await UpgradeDegradedEntries(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _tracker?.MarkFailed(ex.Message);
                _logger.LogError(ex, "Quality upgrade job failed");
            }
        }
    }

    internal async Task UpgradeDegradedEntries(CancellationToken ct)
    {
        using Activity? activity = NeaslatorActivitySources.QualityUpgrade.StartActivity("QualityUpgradeJob.Run");
        long startTicks = Stopwatch.GetTimestamp();

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<NeaslatorDbContext>();
        var router = scope.ServiceProvider.GetRequiredService<ITranslationRouter>();
        var cache = scope.ServiceProvider.GetRequiredService<ITranslationCache>();
        var translationLock = scope.ServiceProvider.GetService<DistributedTranslationLock>();
        var direct = scope.ServiceProvider.GetService<PostgresDirect>();
        var registrations = scope.ServiceProvider.GetService<IReadOnlyList<ProviderRegistration>>();

        // Guard against infinite 6-hourly burn loop: never spend tokens re-translating Tier 1 rows
        // when no Tier 0 (Primary) provider is configured and closed-circuit.
        if (registrations is not null && !HasAvailablePrimaryProvider(registrations))
        {
            activity?.SetTag("neaslator.quality.result", "no_primary_provider");
            _tracker?.MarkCompleted(0, 0, 0);
            _logger.LogInformation("Quality upgrade skipped: no Primary (Tier 0) provider is currently available.");
            return;
        }

        bool ran = await db.TryRunWithAdvisoryLockAsync(
            direct,
            "neaslator:quality-upgrade",
            token => UpgradeDegradedEntriesCoreAsync(db, router, cache, translationLock, activity, startTicks, token),
            _logger,
            ct);

        if (!ran)
        {
            activity?.SetTag("neaslator.quality.result", "another_replica_running");
            _logger.LogDebug("Quality upgrade skipped: another replica holds the lock.");
        }
    }

    private async Task UpgradeDegradedEntriesCoreAsync(
        NeaslatorDbContext db,
        ITranslationRouter router,
        ITranslationCache cache,
        DistributedTranslationLock? translationLock,
        Activity? activity,
        long startTicks,
        CancellationToken ct)
    {
        _tracker?.MarkStarted();
        activity?.AddEvent(new ActivityEvent("quality_upgrade_started"));

        List<TranslationMemoryEntry> degraded = await db.TranslationMemory
            .Where(e => e.ProviderTier > TranslationProviderTier.Primary)
            .OrderBy(e => e.UpdatedAt)
            .Take(500)
            .AsNoTracking()
            .ToListAsync(ct);

        activity?.SetTag("neaslator.quality.scanned", degraded.Count);
        NeaslatorMetrics.QualityUpgradeEntriesScanned.Add(degraded.Count);

        if (degraded.Count == 0)
        {
            activity?.SetTag("neaslator.quality.result", "no_degraded_entries");
            activity?.AddEvent(new ActivityEvent("no_degraded_entries"));
            _tracker?.MarkCompleted(0, 0, 0);
            _logger.LogInformation("No degraded translations to upgrade");
            return;
        }

        var grouped = degraded
            .GroupBy(e => new { e.TargetLanguageCode, e.SourceLanguageCode })
            .ToList();

        activity?.SetTag("neaslator.quality.language_groups", grouped.Count);
        activity?.SetTag("neaslator.quality.total_entries", degraded.Count);

        int upgradedCount = 0;
        int failedGroupCount = 0;

        foreach (var group in grouped)
        {
            using Activity? groupActivity = NeaslatorActivitySources.QualityUpgrade.StartActivity("QualityUpgrade.LanguageGroup");
            groupActivity?.SetTag("neaslator.quality.source_language", group.Key.SourceLanguageCode);
            groupActivity?.SetTag("neaslator.quality.target_language", group.Key.TargetLanguageCode);
            groupActivity?.SetTag("neaslator.quality.group_size", group.Count());

            try
            {
                int groupUpgraded = 0;
                bool anyChunkFailed = false;

                foreach (TranslationMemoryEntry[] chunk in group.Chunk(MaxBatchSize))
                {
                    TranslationBatchRequest request = new()
                    {
                        SourceLanguageCode = group.Key.SourceLanguageCode,
                        TargetLanguageCode = group.Key.TargetLanguageCode,
                        VenueType = "General",
                        CuisineType = "General",
                        SectionName = "Menu",
                        Items = chunk.Select(e => new TranslationBatchItem
                        {
                            SourceHash = e.SourceHash,
                            Name = e.NormalizedSourceText,
                            Description = null
                        }).ToList()
                    };

                    TranslationBatchResult result = await router.TranslateAsync(request, ct);

                    groupActivity?.SetTag("neaslator.quality.batch_success", result.IsSuccess);
                    groupActivity?.SetTag("neaslator.quality.provider", result.ProviderName);
                    groupActivity?.SetTag("neaslator.quality.input_tokens", result.TokenUsage.InputTokens);
                    groupActivity?.SetTag("neaslator.quality.output_tokens", result.TokenUsage.OutputTokens);

                    if (!result.IsSuccess)
                    {
                        anyChunkFailed = true;
                        groupActivity?.SetStatus(ActivityStatusCode.Error, result.ErrorMessage);
                        NeaslatorMetrics.QualityUpgradeFailures.Add(1,
                            new("target_language", group.Key.TargetLanguageCode),
                            new("error", result.ErrorMessage ?? "unknown"));
                        continue;
                    }

                    foreach (TranslatedUnit translated in result.Translations)
                    {
                        TranslationMemoryEntry? sourceEntry = chunk.FirstOrDefault(e => e.SourceHash == translated.SourceHash);
                        if (sourceEntry is null) continue;

                        // Do not falsely promote a fallback/degraded result to Primary or overwrite an equal/better tier.
                        if (result.ProviderTier >= sourceEntry.ProviderTier)
                            continue;

                        TranslationProviderTier targetTier = result.ProviderTier;
                        string providerTag = targetTier == TranslationProviderTier.Primary
                            ? "quality_upgrade"
                            : result.ProviderName;

                        await StoreWithLockAsync(
                            cache,
                            translationLock,
                            translated.SourceHash,
                            sourceEntry.NormalizedSourceText,
                            group.Key.SourceLanguageCode,
                            group.Key.TargetLanguageCode,
                            translated.TranslatedName,
                            targetTier,
                            providerTag,
                            translated.ConfidenceScore,
                            ct);

                        groupActivity?.AddEvent(new ActivityEvent("quality_upgrade_entry_upgraded",
                            tags: new ActivityTagsCollection([
                                new("source_hash", translated.SourceHash),
                                new("target_language", group.Key.TargetLanguageCode),
                                new("new_tier", targetTier.ToString())
                            ])));
                        groupUpgraded++;
                    }
                }

                if (groupUpgraded > 0)
                {
                    upgradedCount += groupUpgraded;
                    groupActivity?.SetTag("neaslator.quality.group_upgraded", groupUpgraded);
                    NeaslatorMetrics.QualityUpgradeEntriesUpgraded.Add(groupUpgraded,
                        new KeyValuePair<string, object?>("target_language", group.Key.TargetLanguageCode));
                }

                if (anyChunkFailed && groupUpgraded == 0)
                    failedGroupCount++;
            }
            catch (Exception ex)
            {
                failedGroupCount++;
                groupActivity?.AddEvent(new ActivityEvent("exception",
                    tags: new ActivityTagsCollection([
                        new("exception.type", ex.GetType().FullName ?? ex.GetType().Name),
                        new("exception.message", ex.Message)
                    ])));
                groupActivity?.SetStatus(ActivityStatusCode.Error, ex.Message);
                NeaslatorMetrics.QualityUpgradeFailures.Add(1,
                    new("target_language", group.Key.TargetLanguageCode),
                    new("error", ex.GetType().Name));
                _logger.LogError(ex, "Quality upgrade failed for language {Language}", group.Key.TargetLanguageCode);
            }
        }

        double durationSeconds = Stopwatch.GetElapsedTime(startTicks).TotalSeconds;
        activity?.SetTag("neaslator.quality.upgraded", upgradedCount);
        activity?.SetTag("neaslator.quality.failed_groups", failedGroupCount);
        activity?.SetTag("neaslator.quality.duration_seconds", durationSeconds);
        activity?.AddEvent(new ActivityEvent("quality_upgrade_completed",
            tags: new ActivityTagsCollection([
                new("scanned", degraded.Count),
                new("upgraded", upgradedCount),
                new("failed_groups", failedGroupCount)
            ])));

        if (failedGroupCount > 0 && upgradedCount == 0)
            activity?.SetStatus(ActivityStatusCode.Error, "All quality upgrade groups failed");

        _tracker?.MarkCompleted(degraded.Count, upgradedCount, failedGroupCount);
        _logger.LogInformation("Quality upgrade completed: {Count} entries upgraded, {Failed} groups failed in {Duration:F1}s",
            upgradedCount, failedGroupCount, durationSeconds);
    }

    private static async Task StoreWithLockAsync(
        ITranslationCache cache,
        DistributedTranslationLock? translationLock,
        long sourceHash,
        string normalizedSourceText,
        string sourceLanguageCode,
        string targetLanguageCode,
        string translatedText,
        TranslationProviderTier targetTier,
        string providerName,
        float confidenceScore,
        CancellationToken ct)
    {
        if (translationLock is null)
        {
            await cache.StoreAsync(
                sourceHash,
                normalizedSourceText,
                sourceLanguageCode,
                targetLanguageCode,
                translatedText,
                targetTier,
                providerName,
                confidenceScore,
                ct);
            return;
        }

        LockResult lease = await translationLock.TryAcquireAsync(sourceLanguageCode, sourceHash, targetLanguageCode, ct);
        try
        {
            await cache.StoreAsync(
                sourceHash,
                normalizedSourceText,
                sourceLanguageCode,
                targetLanguageCode,
                translatedText,
                targetTier,
                providerName,
                confidenceScore,
                ct);
        }
        finally
        {
            if (lease.LockKey is { } key && lease.LockValue is { } value)
                await translationLock.ReleaseAsync(key, value);
        }
    }

    internal static bool HasAvailablePrimaryProvider(IReadOnlyList<ProviderRegistration> registrations) =>
        registrations.Any(r =>
            r.IsAvailable
            && r.Provider.Tier == TranslationProviderTier.Primary
            && (r.CircuitStateProvider is null
                || r.CircuitStateProvider.CircuitState != Polly.CircuitBreaker.CircuitState.Open));
}
