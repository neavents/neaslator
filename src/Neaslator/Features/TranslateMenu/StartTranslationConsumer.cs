using System.Diagnostics;
using System.Text.Json;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Neavents.Messaging.Contracts.Translation;
using Neaslator.Domain.Entities;
using Neaslator.Domain.Enums;
using Neaslator.Infrastructure.Cache;
using Neaslator.Infrastructure.Diff;
using Neaslator.Infrastructure.Hashing;
using Neaslator.Infrastructure.LanguagePolicy;
using Neaslator.Infrastructure.MenuData;
using Neaslator.Infrastructure.Normalization;
using Neaslator.Infrastructure.Notifications;
using Neaslator.Observability;
using Neaslator.Persistence;

namespace Neaslator.Features.TranslateMenu;

public sealed class StartTranslationConsumer : IConsumer<StartTranslationCommand>
{
    private readonly TranslationPipeline _pipeline;
    private readonly NeaslatorDbContext _db;
    private readonly IPublishEndpoint _publisher;
    private readonly TranslationNotifier _notifier;
    private readonly IMenuDataProvider _menuDataProvider;
    private readonly ITranslationCache _cache;
    private readonly ITranslationLanguagePolicySource _languagePolicies;
    private readonly ILogger<StartTranslationConsumer> _logger;
    private readonly IBus? _bus;

    public StartTranslationConsumer(
        TranslationPipeline pipeline,
        NeaslatorDbContext dbContext,
        IPublishEndpoint publishEndpoint,
        TranslationNotifier notifier,
        IMenuDataProvider menuDataProvider,
        ITranslationCache cache,
        ITranslationLanguagePolicySource languagePolicies,
        ILogger<StartTranslationConsumer> logger,
        IBus? bus = null)
    {
        _pipeline = pipeline;
        _db = dbContext;
        _publisher = publishEndpoint;
        _notifier = notifier;
        _menuDataProvider = menuDataProvider;
        _cache = cache;
        _languagePolicies = languagePolicies;
        _logger = logger;
        _bus = bus;
    }

    public async Task Consume(ConsumeContext<StartTranslationCommand> context)
    {
        long sagaStartTicks = Stopwatch.GetTimestamp();
        StartTranslationCommand command = context.Message;

        using Activity? activity = NeaslatorActivitySources.Saga.StartActivity("StartTranslation");
        activity?.SetTag("neaslator.menu_id", command.MenuId.ToString());
        activity?.SetTag("neaslator.owner_id", command.OwnerId.ToString());
        activity?.SetTag("neaslator.source_language", command.SourceLanguageCode);
        activity?.SetTag("neaslator.venue_type", command.VenueType);
        activity?.SetTag("neaslator.cuisine_type", command.CuisineType);
        activity?.SetTag("neaslator.triggered_at", command.TriggeredAt.ToString("O"));
        activity?.SetTag("neaslator.delay_from_trigger_ms", (DateTimeOffset.UtcNow - command.TriggeredAt).TotalMilliseconds);

        try
        {
            _logger.LogInformation("Starting translation for menu {MenuId}", command.MenuId);

            await SafeNotifyOwnerAsync(command.OwnerId, new TranslationStatusNotification(
                command.MenuId,
                TranslationNotificationType.Started,
                0, 0, 0), "started");

            MenuSnapshot? currentSnapshot;
            using (Activity? fetchActivity = NeaslatorActivitySources.Saga.StartActivity("fetch_menu_snapshot"))
            {
                currentSnapshot = await _menuDataProvider.GetMenuSnapshotAsync(command.MenuId, command.OwnerId, command.TenantId, context.CancellationToken);
                fetchActivity?.SetTag("neaslator.snapshot_found", currentSnapshot is not null);
                if (currentSnapshot is not null)
                {
                    fetchActivity?.SetTag("neaslator.snapshot.sections", currentSnapshot.Sections.Count);
                    fetchActivity?.SetTag("neaslator.snapshot.items", currentSnapshot.Sections.Sum(s => s.Items.Count));
                }
            }

            if (currentSnapshot is null)
            {
                // Throw, do not return.
                //
                // This logged an error and returned, so MassTransit acknowledged the message and it
                // was never retried or dead-lettered. Every reason the fetch fails is transient or
                // fixable — menu-service restarting, a missing internal key, the wrong tenant — and
                // all of them ended as one line in a log nobody was reading, on a request that had
                // already answered 202 to the person who asked for it.
                activity?.SetStatus(ActivityStatusCode.Error, "Menu snapshot not found");
                activity?.AddEvent(new ActivityEvent("menu_snapshot_not_found"));

                throw new InvalidOperationException(
                    $"Could not read menu {command.MenuId} from menu-service (owner {command.OwnerId}, "
                    + $"tenant {command.TenantId?.ToString() ?? "none"}). Translation cannot start.");
            }

            if (_db.Database.IsNpgsql())
            {
                long menuLockKey = ComputeMenuAdvisoryLockKey(command.MenuId);
                await _db.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT pg_advisory_xact_lock({menuLockKey})",
                    context.CancellationToken);
            }

            MenuPublishSnapshot? previousSnapshotEntity = await _db.MenuPublishSnapshots
                .FirstOrDefaultAsync(s => s.MenuId == command.MenuId, context.CancellationToken);

            MenuSnapshot? previousSnapshot = previousSnapshotEntity is not null
                ? JsonSerializer.Deserialize<MenuSnapshot>(previousSnapshotEntity.SnapshotJson)
                : null;

            // An explicit request asks for the whole menu, so the diff has nothing to subtract.
            // See StartTranslationCommand.IgnorePreviousSnapshot for why a diff makes "Translate"
            // a permanent no-op once a snapshot exists.
            if (command.IgnorePreviousSnapshot)
            {
                previousSnapshot = null;
            }

            activity?.SetTag("neaslator.has_previous_snapshot", previousSnapshot is not null);
            activity?.SetTag("neaslator.ignore_previous_snapshot", command.IgnorePreviousSnapshot);
            activity?.SetTag("neaslator.target_language", command.TargetLanguageCode ?? "all");

            TranslationLanguagePolicy languagePolicy = await _languagePolicies
                .GetAsync(command.OwnerId, context.CancellationToken);

            DateTimeOffset startedAt = DateTimeOffset.UtcNow;
            long translationRevision = Math.Max(command.TriggeredAt.ToUnixTimeMilliseconds(), startedAt.ToUnixTimeMilliseconds());
            string normalizedSourceLang = TranslationCacheKeys.NormalizeLanguage(command.SourceLanguageCode);
            string? normalizedTargetLang = string.IsNullOrWhiteSpace(command.TargetLanguageCode)
                ? null
                : TranslationCacheKeys.NormalizeLanguage(command.TargetLanguageCode);

            List<string> plannedTargetCodes = await _db.SupportedLanguages
                .Where(l => l.IsActive && l.Code != normalizedSourceLang)
                .Where(l => normalizedTargetLang == null || l.Code == normalizedTargetLang)
                .OrderBy(l => l.SortOrder)
                .Select(l => l.Code)
                .AsNoTracking()
                .ToListAsync(context.CancellationToken);
            plannedTargetCodes = plannedTargetCodes
                .Select(TranslationCacheKeys.NormalizeLanguage)
                .Where(languagePolicy.Permits)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            int plannedUnitCount = CollectTranslatableLookupKeys(currentSnapshot).Count;
            if (plannedTargetCodes.Count > 0)
            {
                await SafePublishStartedAsync(new MenuTranslationStartedEvent
                {
                    MenuId = command.MenuId,
                    OwnerId = command.OwnerId,
                    TenantId = command.TenantId,
                    SourceLanguageCode = normalizedSourceLang,
                    TargetLanguageCodes = plannedTargetCodes,
                    TotalUnits = plannedUnitCount,
                    StartedAt = startedAt,
                }, context.CancellationToken);

                await SafeNotifyOwnerAsync(command.OwnerId, new TranslationStatusNotification(
                    command.MenuId,
                    TranslationNotificationType.Started,
                    plannedTargetCodes.Count,
                    0,
                    0,
                    TotalUnits: plannedUnitCount,
                    TargetLanguageCodes: plannedTargetCodes), "started_targets");
            }

            TranslationPipelineResult result;
            using (Activity? pipelineActivity = NeaslatorActivitySources.Saga.StartActivity("execute_pipeline"))
            {
                result = await _pipeline.ExecuteAsync(
                    currentSnapshot,
                    previousSnapshot,
                    command.SourceLanguageCode,
                    command.VenueType,
                    command.CuisineType,
                    context.CancellationToken,
                    command.TargetLanguageCode,
                    languagePolicy,
                    onLanguageCompleted: (langResult, totalLangs, completedLangs, failedLangs, _) =>
                        SafeNotifyOwnerAsync(command.OwnerId, new TranslationStatusNotification(
                            command.MenuId,
                            TranslationNotificationType.Progress,
                            totalLangs,
                            completedLangs,
                            failedLangs,
                            LanguageCode: langResult.TargetLanguageCode,
                            LanguageSucceeded: langResult.IsSuccess,
                            LanguageErrorCode: langResult.ErrorCode,
                            LanguageErrorMessage: langResult.ErrorMessage,
                            TranslatedUnits: langResult.TranslatedUnits,
                            TotalUnits: langResult.TotalUnits,
                            CachedUnits: langResult.CachedUnits), "progress"));

                pipelineActivity?.SetTag("neaslator.result.total", result.TotalLanguages);
                pipelineActivity?.SetTag("neaslator.result.completed", result.CompletedLanguages);
                pipelineActivity?.SetTag("neaslator.result.failed", result.FailedLanguages);
            }

            // The snapshot only advances when something actually landed.
            //
            // It used to be written unconditionally, right here, whatever the pipeline returned —
            // so a run that translated nothing still recorded "this text has been dealt with". The
            // next run diffed against it, found no changes, and returned 0/0. That state is
            // unrecoverable by pressing the button again, which is exactly the report: the toast is
            // green, the log says no_changes_detected, and no translation exists.
            //
            // A run whose languages all failed leaves the previous snapshot in place, so the next
            // attempt sees the same work to do.
            bool anythingLanded = result.CompletedLanguages > 0;
            activity?.SetTag("neaslator.snapshot_advanced", anythingLanded);

            HashSet<string> completedSet = new(StringComparer.Ordinal);
            if (previousSnapshot?.CompletedLanguages is { } priorLangs
                && string.Equals(TranslationCacheKeys.NormalizeLanguage(previousSnapshot.SourceLanguageCode ?? normalizedSourceLang), normalizedSourceLang, StringComparison.Ordinal))
            {
                foreach (string lang in priorLangs)
                    completedSet.Add(TranslationCacheKeys.NormalizeLanguage(lang));
            }
            foreach (LanguageResult r in result.Results)
            {
                string code = TranslationCacheKeys.NormalizeLanguage(r.TargetLanguageCode);
                if (r.IsSuccess) completedSet.Add(code);
                else completedSet.Remove(code);
            }

            MenuSnapshot snapshotToStore = currentSnapshot with
            {
                SourceLanguageCode = normalizedSourceLang,
                CompletedLanguages = completedSet.OrderBy(c => c, StringComparer.Ordinal).ToList()
            };

            using (Activity? snapshotActivity = NeaslatorActivitySources.Saga.StartActivity("save_snapshot"))
            {
                string snapshotJson = JsonSerializer.Serialize(snapshotToStore);

                // Stamped even when nothing landed: the tenant is who may see this row, not translation progress.
                if (previousSnapshotEntity is not null && command.TenantId is { } tenantId)
                    previousSnapshotEntity.TenantId = tenantId;

                if (!anythingLanded)
                {
                    snapshotActivity?.SetTag("neaslator.snapshot_action", "skipped");
                    _logger.LogWarning(
                        "Translation for menu {MenuId} completed no languages ({Failed} failed of {Total}); "
                        + "leaving the previous snapshot in place so a retry still has work to do.",
                        command.MenuId, result.FailedLanguages, result.TotalLanguages);
                }
                else if (previousSnapshotEntity is not null)
                {
                    previousSnapshotEntity.SnapshotJson = snapshotJson;
                    previousSnapshotEntity.PublishedAt = DateTimeOffset.UtcNow;
                    snapshotActivity?.SetTag("neaslator.snapshot_action", "updated");
                }
                else
                {
                    _db.MenuPublishSnapshots.Add(new MenuPublishSnapshot
                    {
                        MenuId = command.MenuId,
                        OwnerId = command.OwnerId,
                        TenantId = command.TenantId,
                        SnapshotJson = snapshotJson,
                        PublishedAt = DateTimeOffset.UtcNow
                    });
                    snapshotActivity?.SetTag("neaslator.snapshot_action", "created");
                }
                await _db.SaveChangesAsync(context.CancellationToken);
            }

            List<TranslatedMenuLanguage> translatedMenus = [];
            using (Activity? assembleActivity = NeaslatorActivitySources.Saga.StartActivity("assemble_translations"))
            {
                List<string> succeededLangs = result.Results
                    .Where(r => r.IsSuccess)
                    .Select(r => TranslationCacheKeys.NormalizeLanguage(r.TargetLanguageCode))
                    .Distinct(StringComparer.Ordinal)
                    .ToList();

                // Pipelined batch cache fetch for all translatable strings across all succeeded languages
                // (replaces up to 31,000 sequential per-field lookups).
                List<BatchCacheLookupKey> lookupKeys = CollectTranslatableLookupKeys(currentSnapshot);
                IReadOnlyDictionary<(long SourceHash, string TargetLanguageCode), CacheLookupResult> batchMap =
                    succeededLangs.Count > 0 && lookupKeys.Count > 0
                        ? await _cache.LookupBatchOrFallbackAsync(lookupKeys, normalizedSourceLang, succeededLangs, context.CancellationToken)
                        : new Dictionary<(long, string), CacheLookupResult>();

                string? ResolveFromBatch(string? rawText, bool doNotTranslate, string targetLang)
                {
                    if (doNotTranslate || string.IsNullOrWhiteSpace(rawText))
                        return null;
                    string norm = TextNormalizer.Normalize(rawText.AsSpan());
                    if (norm.Length == 0) return null;
                    long hash = TranslationHasher.ComputeHash(norm);
                    return batchMap.TryGetValue((hash, targetLang), out CacheLookupResult? found)
                        ? found.Translation?.TranslatedText
                        : null;
                }

                foreach (string targetLang in succeededLangs)
                {
                    string? translatedMenuName = ResolveFromBatch(currentSnapshot.Name, currentSnapshot.DoNotTranslateName, targetLang);
                    string? translatedMenuDescription = ResolveFromBatch(currentSnapshot.Description, currentSnapshot.DoNotTranslateDescription, targetLang);

                    List<TranslatedSectionData> translatedSections = [];
                    foreach (SectionSnapshot section in currentSnapshot.Sections)
                    {
                        string translatedSectionName = ResolveFromBatch(section.Name, section.DoNotTranslateName, targetLang) ?? section.Name;
                        string? translatedSectionDescription = !string.IsNullOrEmpty(section.Description)
                            ? (section.DoNotTranslateDescription
                                ? section.Description
                                : ResolveFromBatch(section.Description, false, targetLang) ?? section.Description)
                            : null;

                        List<TranslatedItemData> translatedItems = [];
                        foreach (ItemSnapshot item in section.Items)
                        {
                            string translatedName = ResolveFromBatch(item.Name, item.DoNotTranslateName, targetLang) ?? item.Name;
                            string? translatedDescription = !string.IsNullOrEmpty(item.Description)
                                ? (item.DoNotTranslateDescription
                                    ? item.Description
                                    : ResolveFromBatch(item.Description, false, targetLang) ?? item.Description)
                                : null;

                            IReadOnlyList<TranslatedPortionOptionData>? translatedPortions = item.Portions.Count == 0
                                ? null
                                : item.Portions.Select(p => new TranslatedPortionOptionData
                                {
                                    PortionOptionId = p.Id,
                                    TranslatedLabel = HumanNameIn(p.HumanNames, targetLang)
                                        ?? ResolveFromBatch(p.Label, false, targetLang)
                                }).ToList();

                            translatedItems.Add(new TranslatedItemData
                            {
                                ItemId = item.Id,
                                TranslatedName = translatedName,
                                TranslatedDescription = translatedDescription,
                                PortionOptions = translatedPortions,
                            });

                            foreach (SubItemSnapshot subItem in item.SubItems)
                            {
                                string translatedSubName = ResolveFromBatch(subItem.Name, subItem.DoNotTranslateName, targetLang) ?? subItem.Name;
                                string? translatedSubDescription = !string.IsNullOrEmpty(subItem.Description)
                                    ? (subItem.DoNotTranslateDescription
                                        ? subItem.Description
                                        : ResolveFromBatch(subItem.Description, false, targetLang) ?? subItem.Description)
                                    : null;

                                translatedItems.Add(new TranslatedItemData
                                {
                                    ItemId = subItem.Id,
                                    TranslatedName = translatedSubName,
                                    TranslatedDescription = translatedSubDescription,
                                    IsSubItem = true,
                                });
                            }
                        }
                        translatedSections.Add(new TranslatedSectionData
                        {
                            SectionId = section.Id,
                            TranslatedName = translatedSectionName,
                            TranslatedDescription = translatedSectionDescription,
                            Items = translatedItems,
                        });
                    }

                    List<TranslatedModifierGroupData> modifierGroups = new(currentSnapshot.ModifierGroups.Count);
                    foreach (ModifierGroupSnapshot group in currentSnapshot.ModifierGroups)
                    {
                        List<TranslatedModifierOptionData> options = new(group.Options.Count);
                        foreach (ModifierOptionSnapshot option in group.Options)
                        {
                            options.Add(new TranslatedModifierOptionData
                            {
                                OptionId = option.Id,
                                TranslatedName = HumanNameIn(option.HumanNames, targetLang)
                                    ?? ResolveFromBatch(option.Name, false, targetLang),
                            });
                        }

                        modifierGroups.Add(new TranslatedModifierGroupData
                        {
                            GroupId = group.Id,
                            TranslatedName = HumanNameIn(group.HumanNames, targetLang)
                                ?? ResolveFromBatch(group.Name, false, targetLang),
                            Options = options,
                        });
                    }

                    translatedMenus.Add(new TranslatedMenuLanguage
                    {
                        LanguageCode = targetLang,
                        TranslatedName = translatedMenuName,
                        TranslatedDescription = translatedMenuDescription,
                        Sections = translatedSections,
                        ModifierGroups = modifierGroups,
                    });
                }
                assembleActivity?.SetTag("neaslator.assembled_languages", translatedMenus.Count);
            }

            List<string> failedLanguageCodes = result.Results
                .Where(r => !r.IsSuccess)
                .Select(r => r.TargetLanguageCode)
                .ToList();

            Dictionary<string, string>? failedLanguageReasons = failedLanguageCodes.Count == 0
                ? null
                : result.Results
                    .Where(r => !r.IsSuccess)
                    .GroupBy(r => r.TargetLanguageCode, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(
                        g => g.Key,
                        g => g.First().ErrorCode is { Length: > 0 } code
                            ? $"{code}: {g.First().ErrorMessage ?? "translation failed"}"
                            : g.First().ErrorMessage ?? "translation failed",
                        StringComparer.OrdinalIgnoreCase);

            DateTimeOffset completedAt = DateTimeOffset.UtcNow;
            if (completedAt <= startedAt) completedAt = startedAt.AddMilliseconds(1);
            translationRevision = Math.Max(translationRevision, completedAt.ToUnixTimeMilliseconds());

            using (Activity? publishActivity = NeaslatorActivitySources.Saga.StartActivity("publish_completion_event"))
            {
                publishActivity?.SetTag("neaslator.event.completed_languages", result.CompletedLanguages);
                publishActivity?.SetTag("neaslator.event.failed_languages", result.FailedLanguages);

                await _publisher.Publish(new MenuTranslationCompletedEvent
                {
                    MenuId = command.MenuId,
                    OwnerId = command.OwnerId,
                    TenantId = command.TenantId,
                    SourceLanguageCode = command.SourceLanguageCode,
                    TotalLanguages = result.TotalLanguages,
                    CompletedLanguages = result.CompletedLanguages,
                    FailedLanguages = result.FailedLanguages,
                    FailedLanguageCodes = failedLanguageCodes,
                    FailedLanguageReasons = failedLanguageReasons,
                    TranslationRevision = translationRevision,
                    TranslatedMenus = translatedMenus,
                    CompletedAt = completedAt
                }, context.CancellationToken);

                Dictionary<string, TranslatedMenuLanguage> menuByLang = translatedMenus
                    .ToDictionary(m => m.LanguageCode, StringComparer.OrdinalIgnoreCase);

                foreach (LanguageResult langResult in result.Results)
                {
                    menuByLang.TryGetValue(langResult.TargetLanguageCode, out TranslatedMenuLanguage? langPayload);
                    await _publisher.Publish(new MenuTranslationLanguageCompletedEvent
                    {
                        MenuId = command.MenuId,
                        OwnerId = command.OwnerId,
                        TenantId = command.TenantId,
                        SourceLanguageCode = command.SourceLanguageCode,
                        LanguageCode = langResult.TargetLanguageCode,
                        IsSuccess = langResult.IsSuccess,
                        ErrorCode = langResult.ErrorCode,
                        ErrorMessage = langResult.ErrorMessage,
                        TranslatedUnits = langResult.TranslatedUnits,
                        TotalUnits = langResult.TotalUnits,
                        CachedUnits = langResult.CachedUnits,
                        TranslationRevision = translationRevision,
                        TranslatedMenu = langPayload,
                        CompletedAt = completedAt,
                    }, context.CancellationToken);
                }

                // Flush the outbox.
                //
                // UseBusOutbox makes the scoped IPublishEndpoint STAGE this message and hold it until
                // SaveChangesAsync writes it to the outbox table. Nothing after this point saves, so
                // without this line the event is staged into a scope that then disposes and is never
                // sent — no exception, no log, a perfectly successful consume. Staging cannot fail, so
                // there is nothing to catch either.
                //
                // The publish cannot simply move above the earlier save at the snapshot step: the payload
                // is assembled from the translation results, which are computed after it. An explicit
                // save purely to flush the outbox is the same resolution identity used for its publish
                // sites that write no rows of their own.
                //
                // This exact defect was live in subscription at four sites, one of which meant a customer
                // per batch was invoiced and never charged. See OutboxPublishOrderingTests.
                await _db.SaveChangesAsync(context.CancellationToken);
            }

            TranslationNotificationType notificationType = result.FailedLanguages > 0
                ? result.CompletedLanguages > 0
                    ? TranslationNotificationType.PartiallyCompleted
                    : TranslationNotificationType.Failed
                : TranslationNotificationType.Completed;

            string? errorSummary = result.FailedLanguages > 0
                ? string.Join(", ", result.Results.Where(r => !r.IsSuccess).Select(r => r.TargetLanguageCode))
                : null;

            await SafeNotifyOwnerAsync(command.OwnerId, new TranslationStatusNotification(
                command.MenuId,
                notificationType,
                result.TotalLanguages,
                result.CompletedLanguages,
                result.FailedLanguages,
                errorSummary), notificationType.ToString().ToLowerInvariant());

            double sagaDuration = Stopwatch.GetElapsedTime(sagaStartTicks).TotalSeconds;
            NeaslatorMetrics.SagaDurationSeconds.Record(sagaDuration,
                new("menu_id", command.MenuId.ToString()),
                new("result", notificationType.ToString().ToLowerInvariant()));

            activity?.SetTag("neaslator.result.completed", result.CompletedLanguages);
            activity?.SetTag("neaslator.result.failed", result.FailedLanguages);
            activity?.SetTag("neaslator.result.total", result.TotalLanguages);
            activity?.SetTag("neaslator.saga_duration_seconds", sagaDuration);

            _logger.LogInformation(
                "Translation completed for menu {MenuId}: {Completed}/{Total} languages, {Failed} failed",
                command.MenuId, result.CompletedLanguages, result.TotalLanguages, result.FailedLanguages);
        }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            activity?.AddEvent(new ActivityEvent("exception",
                tags: new ActivityTagsCollection([
                    new("exception.type", ex.GetType().FullName ?? ex.GetType().Name),
                    new("exception.message", ex.Message)
                ])));

            double sagaDuration = Stopwatch.GetElapsedTime(sagaStartTicks).TotalSeconds;
            NeaslatorMetrics.SagaDurationSeconds.Record(sagaDuration,
                new("menu_id", command.MenuId.ToString()),
                new("result", "exception"));

            throw;
        }
    }

    /// <summary>Every modifier group and option name in one language.</summary>
    /// <remarks>
    /// A name a person wrote in menu-service travels instead of the translator's, so qrmenu-edge, which publishes
    /// this event as it stands, shows diners the correction rather than replacing it until the next publish.
    /// A miss is null, never the source text, for the reason <see cref="LookupOrNullAsync"/> gives.
    /// </remarks>
    private async Task SafeNotifyOwnerAsync(Ulid ownerId, TranslationStatusNotification notification, string metricType)
    {
        try
        {
            await _notifier.NotifyOwnerAsync(ownerId, notification);
            NeaslatorMetrics.NotificationsSent.Add(1, new KeyValuePair<string, object?>("type", metricType));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SignalR notification ({Type}) failed for owner {OwnerId}; translation work preserved", metricType, ownerId);
        }
    }

    private static long ComputeMenuAdvisoryLockKey(Ulid menuId)
    {
        unchecked
        {
            long hash = 1469598103934665603L;
            foreach (char c in menuId.ToString())
            {
                hash ^= c;
                hash *= 1099511628211L;
            }
            return hash;
        }
    }

    private async Task SafePublishStartedAsync(MenuTranslationStartedEvent startedEvent, CancellationToken ct)
    {
        if (_bus is null) return;
        try
        {
            await _bus.Publish(startedEvent, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Best-effort MenuTranslationStartedEvent publish failed for menu {MenuId}", startedEvent.MenuId);
        }
    }

    private static List<BatchCacheLookupKey> CollectTranslatableLookupKeys(MenuSnapshot snapshot)
    {
        HashSet<long> seen = [];
        List<BatchCacheLookupKey> keys = [];

        void Add(string? raw, bool skip)
        {
            if (skip || string.IsNullOrWhiteSpace(raw)) return;
            string norm = TextNormalizer.Normalize(raw.AsSpan());
            if (norm.Length == 0) return;
            long hash = TranslationHasher.ComputeHash(norm);
            if (seen.Add(hash)) keys.Add(new BatchCacheLookupKey(hash, norm));
        }

        Add(snapshot.Name, snapshot.DoNotTranslateName);
        Add(snapshot.Description, snapshot.DoNotTranslateDescription);

        foreach (SectionSnapshot section in snapshot.Sections)
        {
            Add(section.Name, section.DoNotTranslateName);
            Add(section.Description, section.DoNotTranslateDescription);
            foreach (ItemSnapshot item in section.Items)
            {
                Add(item.Name, item.DoNotTranslateName);
                Add(item.Description, item.DoNotTranslateDescription);
                foreach (PortionOptionSnapshot portion in item.Portions)
                    Add(portion.Label, false);
                foreach (SubItemSnapshot sub in item.SubItems)
                {
                    Add(sub.Name, sub.DoNotTranslateName);
                    Add(sub.Description, sub.DoNotTranslateDescription);
                }
            }
        }

        foreach (ModifierGroupSnapshot group in snapshot.ModifierGroups)
        {
            Add(group.Name, false);
            foreach (ModifierOptionSnapshot option in group.Options)
                Add(option.Name, false);
        }

        return keys;
    }

    private static string? HumanNameIn(IReadOnlyDictionary<string, string>? names, string languageCode)
    {
        if (names is null) return null;
        if (names.TryGetValue(languageCode, out string? exact)) return exact;
        return names.FirstOrDefault(n => string.Equals(n.Key, languageCode, StringComparison.OrdinalIgnoreCase)).Value;
    }
}
