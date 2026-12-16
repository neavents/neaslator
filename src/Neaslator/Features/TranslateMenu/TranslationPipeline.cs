using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Neaslator.Domain.Entities;
using Neaslator.Domain.Enums;
using Neaslator.Infrastructure.Cache;
using Neaslator.Infrastructure.Diff;
using Neaslator.Infrastructure.LanguagePolicy;
using Neaslator.Infrastructure.Providers;
using Neaslator.Observability;
using Neaslator.Persistence;

namespace Neaslator.Features.TranslateMenu;

public sealed class TranslationPipeline
{
    private readonly NeaslatorDbContext _db;
    private readonly ITranslationCache _cache;
    private readonly ITranslationRouter _router;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<TranslationPipeline> _logger;
    private readonly int _safeOutputTokenBudget;
    private readonly int _maxUnitsPerBatch;

    public TranslationPipeline(
        NeaslatorDbContext dbContext,
        ITranslationCache cache,
        ITranslationRouter router,
        IServiceScopeFactory scopeFactory,
        ILogger<TranslationPipeline> logger,
        int safeOutputTokenBudget = TranslationBatchPlanner.DefaultSafeOutputTokenBudget,
        int maxUnitsPerBatch = TranslationBatchPlanner.MaxUnitsPerSingleRequest)
    {
        _db = dbContext;
        _cache = cache;
        _router = router;
        _scopeFactory = scopeFactory;
        _logger = logger;
        _safeOutputTokenBudget = safeOutputTokenBudget;
        _maxUnitsPerBatch = maxUnitsPerBatch;
    }

    public async Task<TranslationPipelineResult> ExecuteAsync(
        MenuSnapshot currentSnapshot,
        MenuSnapshot? previousSnapshot,
        string sourceLanguageCode,
        string venueType,
        string cuisineType,
        CancellationToken cancellationToken,
        string? targetLanguageCode = null,
        TranslationLanguagePolicy? languagePolicy = null,
        Func<LanguageResult, int, int, int, CancellationToken, Task>? onLanguageCompleted = null)
    {
        long pipelineStartTicks = Stopwatch.GetTimestamp();
        string normalizedSourceLang = TranslationCacheKeys.NormalizeLanguage(sourceLanguageCode);
        string? normalizedTargetLang = string.IsNullOrWhiteSpace(targetLanguageCode)
            ? null
            : TranslationCacheKeys.NormalizeLanguage(targetLanguageCode);

        using Activity? activity = NeaslatorActivitySources.Pipeline.StartActivity("TranslationPipeline.Execute");
        activity?.SetTag("neaslator.source_language", normalizedSourceLang);
        activity?.SetTag("neaslator.venue_type", venueType);
        activity?.SetTag("neaslator.cuisine_type", cuisineType);
        activity?.SetTag("neaslator.has_previous_snapshot", previousSnapshot is not null);

        if (previousSnapshot is not null
            && !string.IsNullOrWhiteSpace(previousSnapshot.SourceLanguageCode)
            && !string.Equals(TranslationCacheKeys.NormalizeLanguage(previousSnapshot.SourceLanguageCode), normalizedSourceLang, StringComparison.Ordinal))
        {
            previousSnapshot = null;
        }

        int totalSections = currentSnapshot.Sections.Count;
        int totalItems = currentSnapshot.Sections.Sum(s => s.Items.Count);
        activity?.SetTag("neaslator.snapshot.total_sections", totalSections);
        activity?.SetTag("neaslator.snapshot.total_items", totalItems);

        IReadOnlyList<TranslationUnit> changedUnits;
        using (Activity? diffActivity = NeaslatorActivitySources.Pipeline.StartActivity("compute_diff"))
        {
            changedUnits = TranslationBatchPlanner.Deduplicate(DiffEngine.ComputeDiff(currentSnapshot, previousSnapshot));
            diffActivity?.SetTag("neaslator.diff.total_sections", totalSections);
            diffActivity?.SetTag("neaslator.diff.total_items", totalItems);
            diffActivity?.SetTag("neaslator.diff.changed_units", changedUnits.Count);
            diffActivity?.SetTag("neaslator.diff.section_names_changed", changedUnits.Count(u => u.UnitType == TranslationUnitType.SectionName));
            diffActivity?.SetTag("neaslator.diff.item_names_changed", changedUnits.Count(u => u.UnitType == TranslationUnitType.ItemName));
            diffActivity?.SetTag("neaslator.diff.item_descriptions_changed", changedUnits.Count(u => u.UnitType == TranslationUnitType.ItemDescription));
            diffActivity?.SetTag("neaslator.diff.modifier_names_changed", changedUnits.Count(u => u.UnitType is TranslationUnitType.ModifierGroupName or TranslationUnitType.ModifierOptionName));
        }

        NeaslatorMetrics.PipelineDiffChangedUnits.Add(changedUnits.Count);

        List<SupportedLanguage> targetLanguages = await _db.SupportedLanguages
            .Where(l => l.IsActive && l.Code != normalizedSourceLang)
            .Where(l => normalizedTargetLang == null || l.Code == normalizedTargetLang)
            .OrderBy(l => l.SortOrder)
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        if (normalizedTargetLang is not null && targetLanguages.Count == 0)
        {
            _logger.LogWarning(
                "Requested target language {TargetLanguage} is not an active target for source "
                + "{SourceLanguage}; nothing to translate.",
                normalizedTargetLang, normalizedSourceLang);
        }

        TranslationLanguagePolicy policy = languagePolicy ?? TranslationLanguagePolicy.Unrestricted;
        List<string> targetCodes = policy.FilterTargetLanguages(
            targetLanguages.Select(l => TranslationCacheKeys.NormalizeLanguage(l.Code)));
        activity?.SetTag("neaslator.target_languages_count", targetCodes.Count);
        activity?.SetTag("neaslator.languages_restricted", policy.Allowed is not null || policy.MaxLanguages.HasValue);
        if (policy.MaxLanguages is { } planCap)
            activity?.SetTag("neaslator.languages_plan_cap", planCap);

        HashSet<string>? prevCompleted = previousSnapshot?.CompletedLanguages is { } prevList
            ? new HashSet<string>(prevList.Select(TranslationCacheKeys.NormalizeLanguage), StringComparer.Ordinal)
            : null;
        List<string> missingLanguages = prevCompleted is null
            ? []
            : targetCodes.Where(c => !prevCompleted.Contains(c)).ToList();

        if (changedUnits.Count == 0 && missingLanguages.Count == 0)
        {
            activity?.SetTag("neaslator.result", "no_changes");
            activity?.AddEvent(new ActivityEvent("no_changes_detected"));
            RecordPipelineDuration(pipelineStartTicks, 0);
            return new TranslationPipelineResult
            {
                TotalLanguages = 0,
                CompletedLanguages = 0,
                FailedLanguages = 0,
                Results = []
            };
        }

        if (targetCodes.Count == 0)
        {
            activity?.SetTag("neaslator.result", "no_target_languages");
            RecordPipelineDuration(pipelineStartTicks, 0);
            return new TranslationPipelineResult
            {
                TotalLanguages = 0,
                CompletedLanguages = 0,
                FailedLanguages = 0,
                Results = []
            };
        }

        IReadOnlyList<TranslationUnit> fullUnits = missingLanguages.Count > 0
            ? TranslationBatchPlanner.Deduplicate(DiffEngine.ComputeDiff(currentSnapshot, previousSnapshot: null))
            : changedUnits;

        List<string> deltaLanguages = missingLanguages.Count > 0
            ? targetCodes.Where(c => prevCompleted!.Contains(c)).ToList()
            : targetCodes;

        List<string> activeTargetCodes = changedUnits.Count > 0 ? targetCodes : missingLanguages;

        Dictionary<string, List<TranslationUnit>> cacheMissesByLanguage = [];
        Dictionary<string, int> totalUnitsByLanguage = new(StringComparer.Ordinal);
        Dictionary<string, int> cachedUnitsByLanguage = new(StringComparer.Ordinal);
        int l1Hits = 0;
        int l2Hits = 0;
        int totalMisses = 0;
        int totalLookups = 0;

        using (Activity? cacheActivity = NeaslatorActivitySources.Cache.StartActivity("resolve_cache"))
        {
            if (changedUnits.Count > 0 && deltaLanguages.Count > 0)
                await ResolveCacheForLanguagesAsync(changedUnits, normalizedSourceLang, deltaLanguages, cancellationToken);

            if (missingLanguages.Count > 0 && fullUnits.Count > 0)
                await ResolveCacheForLanguagesAsync(fullUnits, normalizedSourceLang, missingLanguages, cancellationToken);

            async Task ResolveCacheForLanguagesAsync(
                IReadOnlyList<TranslationUnit> unitsToCheck,
                string srcLang,
                IReadOnlyList<string> langs,
                CancellationToken ct)
            {
                List<BatchCacheLookupKey> keys = unitsToCheck
                    .Select(u => new BatchCacheLookupKey(u.SourceHash, u.NormalizedSourceText))
                    .ToList();

                IReadOnlyDictionary<(long SourceHash, string TargetLanguageCode), CacheLookupResult> batchMap =
                    await _cache.LookupBatchOrFallbackAsync(keys, srcLang, langs, ct);

                foreach (TranslationUnit unit in unitsToCheck)
                {
                    foreach (string lang in langs)
                    {
                        CacheLookupResult result = batchMap.TryGetValue((unit.SourceHash, lang), out CacheLookupResult? found)
                            ? found
                            : new CacheLookupResult(lang, null, CacheSource.Miss);

                        totalLookups++;
                        totalUnitsByLanguage[lang] = totalUnitsByLanguage.GetValueOrDefault(lang) + 1;
                        NeaslatorMetrics.CacheLookups.Add(1,
                            new("level", result.Source == CacheSource.L1Garnet ? "l1" : result.Source == CacheSource.L2PostgreSql ? "l2" : "miss"),
                            new("result", result.Translation is not null ? "hit" : "miss"));

                        if (result.Source == CacheSource.Miss)
                        {
                            totalMisses++;
                            if (!cacheMissesByLanguage.TryGetValue(lang, out List<TranslationUnit>? misses))
                            {
                                misses = [];
                                cacheMissesByLanguage[lang] = misses;
                            }
                            misses.Add(unit);
                        }
                        else
                        {
                            cachedUnitsByLanguage[lang] = cachedUnitsByLanguage.GetValueOrDefault(lang) + 1;
                            if (result.Source == CacheSource.L1Garnet) l1Hits++;
                            else l2Hits++;
                            NeaslatorMetrics.ItemsProcessed.Add(1,
                                new KeyValuePair<string, object?>("source", result.Source == CacheSource.L1Garnet ? "cache_l1" : "cache_l2"));
                        }
                    }
                }
            }

            cacheActivity?.SetTag("neaslator.cache.total_lookups", totalLookups);
            cacheActivity?.SetTag("neaslator.cache.l1_hits", l1Hits);
            cacheActivity?.SetTag("neaslator.cache.l2_hits", l2Hits);
            cacheActivity?.SetTag("neaslator.cache.misses", totalMisses);
            cacheActivity?.SetTag("neaslator.cache.miss_languages", cacheMissesByLanguage.Count);
            cacheActivity?.SetTag("neaslator.cache.hit_ratio", totalLookups > 0 ? (double)(l1Hits + l2Hits) / totalLookups : 0.0);
            cacheActivity?.SetTag("neaslator.cache.l1_hit_ratio", totalLookups > 0 ? (double)l1Hits / totalLookups : 0.0);
        }

        activity?.SetTag("neaslator.cache.total_lookups", totalLookups);
        activity?.SetTag("neaslator.cache.total_hits", l1Hits + l2Hits);
        activity?.SetTag("neaslator.cache.total_misses", totalMisses);

        if (cacheMissesByLanguage.Count == 0)
        {
            activity?.SetTag("neaslator.result", "fully_cached");
            activity?.AddEvent(new ActivityEvent("all_translations_cached"));
            NeaslatorMetrics.PipelineLanguagesPerRun.Record(activeTargetCodes.Count);
            RecordPipelineDuration(pipelineStartTicks, activeTargetCodes.Count);
            List<LanguageResult> cachedResults = activeTargetCodes.Select(c => new LanguageResult
            {
                TargetLanguageCode = c,
                IsSuccess = true,
                TotalUnits = totalUnitsByLanguage.GetValueOrDefault(c),
                TranslatedUnits = totalUnitsByLanguage.GetValueOrDefault(c),
                CachedUnits = cachedUnitsByLanguage.GetValueOrDefault(c),
            }).ToList();

            if (onLanguageCompleted is not null)
            {
                for (int i = 0; i < cachedResults.Count; i++)
                {
                    await SafeReportProgressAsync(
                        onLanguageCompleted, cachedResults[i], cachedResults.Count, i + 1, 0, cancellationToken);
                }
            }

            return new TranslationPipelineResult
            {
                TotalLanguages = activeTargetCodes.Count,
                CompletedLanguages = activeTargetCodes.Count,
                FailedLanguages = 0,
                Results = cachedResults
            };
        }

        List<LanguageResult> results = [];
        int completedCount = activeTargetCodes.Count - cacheMissesByLanguage.Count;
        int failedCount = 0;
        int totalActiveLanguages = activeTargetCodes.Count;

        int initialCachedReported = 0;
        foreach (string code in activeTargetCodes)
        {
            if (!cacheMissesByLanguage.ContainsKey(code))
            {
                LanguageResult cachedLangResult = new()
                {
                    TargetLanguageCode = code,
                    IsSuccess = true,
                    TotalUnits = totalUnitsByLanguage.GetValueOrDefault(code),
                    TranslatedUnits = totalUnitsByLanguage.GetValueOrDefault(code),
                    CachedUnits = cachedUnitsByLanguage.GetValueOrDefault(code),
                };
                results.Add(cachedLangResult);
                initialCachedReported++;
                if (onLanguageCompleted is not null)
                {
                    await SafeReportProgressAsync(
                        onLanguageCompleted, cachedLangResult, totalActiveLanguages, initialCachedReported, 0, cancellationToken);
                }
            }
        }

        int totalBatchCount = 0;

        using (Activity? translateActivity = NeaslatorActivitySources.Provider.StartActivity("fan_out_translations"))
        {
            int totalUnitsToTranslate = cacheMissesByLanguage.Values.Sum(v => v.Count);
            translateActivity?.SetTag("neaslator.translation.languages_count", cacheMissesByLanguage.Count);
            translateActivity?.SetTag("neaslator.translation.total_units", totalUnitsToTranslate);

            using SemaphoreSlim concurrencyLimiter = new(20);

            Task[] translationTasks = cacheMissesByLanguage.Select(async kvp =>
            {
                await concurrencyLimiter.WaitAsync(cancellationToken);
                try
                {
                    string targetLang = kvp.Key;
                    List<TranslationUnit> units = kvp.Value;

                    IReadOnlyList<IReadOnlyList<TranslationUnit>> chunks = TranslationBatchPlanner.PlanSingleLanguageBatches(
                        units, targetLang, _safeOutputTokenBudget, _maxUnitsPerBatch);

                    Interlocked.Add(ref totalBatchCount, chunks.Count);

                    try
                    {
                        await using AsyncServiceScope scope = _scopeFactory.CreateAsyncScope();
                        ITranslationCache scopedCache = scope.ServiceProvider.GetRequiredService<ITranslationCache>();

                        foreach (IReadOnlyList<TranslationUnit> chunk in chunks)
                        {
                            using Activity? batchActivity = NeaslatorActivitySources.Provider.StartActivity("translate_batch");
                            batchActivity?.SetTag("neaslator.batch.target_language", targetLang);
                            batchActivity?.SetTag("neaslator.batch.size", chunk.Count);
                            batchActivity?.SetTag("neaslator.batch.source_language", normalizedSourceLang);

                            TranslationBatchRequest request = new()
                            {
                                SourceLanguageCode = normalizedSourceLang,
                                TargetLanguageCode = targetLang,
                                VenueType = venueType,
                                CuisineType = cuisineType,
                                SectionName = "Menu",
                                Items = chunk.Select(u => new TranslationBatchItem
                                {
                                    SourceHash = u.SourceHash,
                                    Name = u.NormalizedSourceText,
                                    Description = null,
                                    Kind = TranslationBatchPlanner.KindLabel(u.UnitType)
                                }).ToList()
                            };

                            TranslationBatchResult batchResult = await _router.TranslateAsync(request, cancellationToken);

                            batchActivity?.SetTag("neaslator.batch.success", batchResult.IsSuccess);
                            batchActivity?.SetTag("neaslator.batch.provider", batchResult.ProviderName);
                            batchActivity?.SetTag("neaslator.batch.latency_ms", batchResult.Latency.TotalMilliseconds);
                            batchActivity?.SetTag("neaslator.batch.input_tokens", batchResult.TokenUsage.InputTokens);
                            batchActivity?.SetTag("neaslator.batch.output_tokens", batchResult.TokenUsage.OutputTokens);
                            batchActivity?.SetTag("neaslator.batch.cached_tokens", batchResult.TokenUsage.CachedTokens);

                            if (batchResult.IsSuccess)
                            {
                                batchActivity?.SetTag("neaslator.batch.translated_count", batchResult.Translations.Count);

                                foreach (TranslatedUnit translated in batchResult.Translations)
                                {
                                    TranslationUnit? matchingUnit = chunk.FirstOrDefault(u => u.SourceHash == translated.SourceHash);
                                    if (matchingUnit is null) continue;

                                    string cleanTranslated = translated.TranslatedName.Replace("\0", string.Empty);
                                    if (string.IsNullOrWhiteSpace(cleanTranslated)) continue;

                                    await scopedCache.StoreAsync(
                                        translated.SourceHash,
                                        matchingUnit.NormalizedSourceText,
                                        normalizedSourceLang,
                                        targetLang,
                                        cleanTranslated,
                                        batchResult.ProviderTier,
                                        batchResult.ProviderName,
                                        translated.ConfidenceScore,
                                        cancellationToken);

                                    NeaslatorMetrics.ItemsProcessed.Add(1, new KeyValuePair<string, object?>("source", "provider"));
                                }
                            }
                            else
                            {
                                batchActivity?.SetStatus(ActivityStatusCode.Error, batchResult.ErrorMessage);
                                batchActivity?.AddEvent(new ActivityEvent("batch_failed",
                                    tags: new ActivityTagsCollection([ new("error", batchResult.ErrorMessage ?? "unknown") ])));

                                LanguageResult failedResult = new()
                                {
                                    TargetLanguageCode = targetLang,
                                    IsSuccess = false,
                                    ErrorCode = batchResult.ErrorCode,
                                    ErrorMessage = batchResult.ErrorMessage,
                                    TotalUnits = totalUnitsByLanguage.GetValueOrDefault(targetLang),
                                    TranslatedUnits = cachedUnitsByLanguage.GetValueOrDefault(targetLang),
                                    CachedUnits = cachedUnitsByLanguage.GetValueOrDefault(targetLang),
                                };
                                int completedSnap, failedSnap;
                                lock (results)
                                {
                                    results.Add(failedResult);
                                    failedCount++;
                                    completedSnap = completedCount;
                                    failedSnap = failedCount;
                                }
                                if (onLanguageCompleted is not null)
                                {
                                    await SafeReportProgressAsync(
                                        onLanguageCompleted, failedResult, totalActiveLanguages, completedSnap, failedSnap, cancellationToken);
                                }
                                return;
                            }
                        }

                        LanguageResult succeededResult = new()
                        {
                            TargetLanguageCode = targetLang,
                            IsSuccess = true,
                            TotalUnits = totalUnitsByLanguage.GetValueOrDefault(targetLang),
                            TranslatedUnits = totalUnitsByLanguage.GetValueOrDefault(targetLang),
                            CachedUnits = cachedUnitsByLanguage.GetValueOrDefault(targetLang),
                        };
                        int doneCompletedSnap, doneFailedSnap;
                        lock (results)
                        {
                            results.Add(succeededResult);
                            completedCount++;
                            doneCompletedSnap = completedCount;
                            doneFailedSnap = failedCount;
                        }
                        if (onLanguageCompleted is not null)
                        {
                            await SafeReportProgressAsync(
                                onLanguageCompleted, succeededResult, totalActiveLanguages, doneCompletedSnap, doneFailedSnap, cancellationToken);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Translation failed for language {Language}", targetLang);
                        LanguageResult exceptionResult = new()
                        {
                            TargetLanguageCode = targetLang,
                            IsSuccess = false,
                            ErrorCode = "pipeline_exception",
                            ErrorMessage = ex.Message,
                            TotalUnits = totalUnitsByLanguage.GetValueOrDefault(targetLang),
                            TranslatedUnits = cachedUnitsByLanguage.GetValueOrDefault(targetLang),
                            CachedUnits = cachedUnitsByLanguage.GetValueOrDefault(targetLang),
                        };
                        int exCompletedSnap, exFailedSnap;
                        lock (results)
                        {
                            results.Add(exceptionResult);
                            failedCount++;
                            exCompletedSnap = completedCount;
                            exFailedSnap = failedCount;
                        }
                        if (onLanguageCompleted is not null)
                        {
                            await SafeReportProgressAsync(
                                onLanguageCompleted, exceptionResult, totalActiveLanguages, exCompletedSnap, exFailedSnap, cancellationToken);
                        }
                    }
                }
                finally
                {
                    concurrencyLimiter.Release();
                }
            }).ToArray();

            await Task.WhenAll(translationTasks);

            translateActivity?.SetTag("neaslator.translation.batch_count", totalBatchCount);
            translateActivity?.SetTag("neaslator.translation.completed", completedCount);
            translateActivity?.SetTag("neaslator.translation.failed", failedCount);
        }

        activity?.SetTag("neaslator.result.total_languages", activeTargetCodes.Count);
        activity?.SetTag("neaslator.result.completed", completedCount);
        activity?.SetTag("neaslator.result.failed", failedCount);
        activity?.SetTag("neaslator.result", failedCount == 0 ? "success" : completedCount > 0 ? "partial" : "failed");

        if (failedCount > 0 && completedCount == 0)
            activity?.SetStatus(ActivityStatusCode.Error, "All language translations failed");

        NeaslatorMetrics.PipelineLanguagesPerRun.Record(activeTargetCodes.Count);
        RecordPipelineDuration(pipelineStartTicks, activeTargetCodes.Count);

        return new TranslationPipelineResult
        {
            TotalLanguages = activeTargetCodes.Count,
            CompletedLanguages = completedCount,
            FailedLanguages = failedCount,
            Results = results
        };
    }

    private async Task SafeReportProgressAsync(
        Func<LanguageResult, int, int, int, CancellationToken, Task> callback,
        LanguageResult languageResult,
        int totalLanguages,
        int completedLanguages,
        int failedLanguages,
        CancellationToken cancellationToken)
    {
        try
        {
            await callback(languageResult, totalLanguages, completedLanguages, failedLanguages, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Progress callback failed for language {Language}; translation preserved", languageResult.TargetLanguageCode);
        }
    }

    private static void RecordPipelineDuration(long startTicks, int languageCount)
    {
        double elapsed = Stopwatch.GetElapsedTime(startTicks).TotalSeconds;
        NeaslatorMetrics.PipelineDurationSeconds.Record(elapsed,
            new KeyValuePair<string, object?>("languages", languageCount));
    }
}

public sealed class TranslationPipelineResult
{
    public required int TotalLanguages { get; init; }
    public required int CompletedLanguages { get; init; }
    public required int FailedLanguages { get; init; }
    public required IReadOnlyList<LanguageResult> Results { get; init; }
}

public sealed class LanguageResult
{
    public required string TargetLanguageCode { get; init; }
    public required bool IsSuccess { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public int TotalUnits { get; init; }
    public int TranslatedUnits { get; init; }
    public int CachedUnits { get; init; }
}
