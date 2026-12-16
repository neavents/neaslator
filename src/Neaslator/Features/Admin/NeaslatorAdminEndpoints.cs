using MassTransit;
using Microsoft.EntityFrameworkCore;
using Neaslator.Domain.Enums;
using Neaslator.Features.QualityUpgrade;
using Neaslator.Features.TranslateMenu;
using Neaslator.Infrastructure.Cache;
using Neaslator.Infrastructure.Providers;
using Neaslator.Persistence;
using StackExchange.Redis;

namespace Neaslator.Features.Admin;

public sealed record PurgeCacheRequest(
    string Mode = "l1_all",
    long? SourceHash = null,
    string? TargetLanguageCode = null,
    string? SourceLanguageCode = null);

public static class NeaslatorAdminEndpoints
{
    public static void Map(RouteGroupBuilder group)
    {
        group.MapGet("/translate/v1/admin/jobs", async (
            HttpRequest request,
            NeaslatorDbContext db,
            ProviderHealthRegistry healthRegistry,
            QualityUpgradeTracker upgradeTracker,
            CancellationToken ct) =>
            await GetJobsAsync(GatewayCaller.From(request), db, healthRegistry, upgradeTracker, ct));

        group.MapGet("/translate/v1/admin/dlq", async (
            HttpRequest request,
            NeaslatorDbContext db,
            CancellationToken ct) =>
            await GetDlqAsync(GatewayCaller.From(request), db, ct));

        group.MapPost("/translate/v1/admin/dlq/{menuId}/retry", async (
            string menuId,
            HttpRequest request,
            NeaslatorDbContext db,
            IPublishEndpoint publisher,
            TimeProvider clock,
            CancellationToken ct) =>
            await RetryDlqMenuAsync(menuId, GatewayCaller.From(request), db, publisher, clock, ct));

        group.MapPost("/translate/v1/admin/quality-upgrade/run", async (
            HttpRequest request,
            IEnumerable<IHostedService> hostedServices,
            QualityUpgradeTracker tracker,
            CancellationToken ct) =>
        {
            QualityUpgradeJob? job = hostedServices.OfType<QualityUpgradeJob>().FirstOrDefault();
            return await TriggerQualityUpgradeAsync(GatewayCaller.From(request), job, tracker, ct);
        });

        group.MapPost("/translate/v1/admin/cache/purge", async (
            PurgeCacheRequest body,
            HttpRequest request,
            NeaslatorDbContext db,
            ITranslationCache cache,
            IConnectionMultiplexer garnet,
            CancellationToken ct) =>
            await PurgeCacheAsync(body, GatewayCaller.From(request), db, cache, garnet, ct));
    }

    internal static async Task<IResult> GetJobsAsync(
        GatewayCaller caller,
        NeaslatorDbContext db,
        ProviderHealthRegistry healthRegistry,
        QualityUpgradeTracker upgradeTracker,
        CancellationToken ct)
    {
        if (!caller.SeesEveryTenant)
            return Forbidden();

        long pendingDegradedCount = await db.TranslationMemory
            .AsNoTracking()
            .LongCountAsync(e => e.ProviderTier > TranslationProviderTier.Primary, ct);

        long totalMemoryEntries = await db.TranslationMemory
            .AsNoTracking()
            .LongCountAsync(ct);

        var recentSnapshots = await db.MenuPublishSnapshots
            .AsNoTracking()
            .OrderByDescending(s => s.PublishedAt)
            .Take(50)
            .Select(s => new
            {
                s.MenuId,
                s.OwnerId,
                s.TenantId,
                s.PublishedAt
            })
            .ToListAsync(ct);

        return Results.Ok(new
        {
            qualityUpgrade = upgradeTracker.Snapshot(),
            pendingDegradedCount,
            totalMemoryEntries,
            providers = healthRegistry.Snapshot(),
            recentSnapshots
        });
    }

    internal static async Task<IResult> GetDlqAsync(
        GatewayCaller caller,
        NeaslatorDbContext db,
        CancellationToken ct)
    {
        if (!caller.SeesEveryTenant)
            return Forbidden();

        long degradedCount = await db.TranslationMemory
            .AsNoTracking()
            .LongCountAsync(e => e.ProviderTier > TranslationProviderTier.Primary, ct);

        var degradedByProvider = await db.TranslationMemory
            .AsNoTracking()
            .Where(e => e.ProviderTier > TranslationProviderTier.Primary)
            .GroupBy(e => new { e.ProviderName, e.ProviderTier })
            .Select(g => new
            {
                provider = g.Key.ProviderName,
                tier = g.Key.ProviderTier.ToString(),
                count = g.LongCount()
            })
            .ToListAsync(ct);

        var degradedEntries = await db.TranslationMemory
            .AsNoTracking()
            .Where(e => e.ProviderTier > TranslationProviderTier.Primary)
            .OrderBy(e => e.UpdatedAt)
            .Take(50)
            .Select(e => new
            {
                e.Id,
                e.SourceHash,
                e.SourceLanguageCode,
                e.TargetLanguageCode,
                e.ProviderName,
                tier = e.ProviderTier.ToString(),
                e.UpdatedAt,
                preview = e.NormalizedSourceText.Length > 80
                    ? e.NormalizedSourceText.Substring(0, 80)
                    : e.NormalizedSourceText
            })
            .ToListAsync(ct);

        var recentMenus = await db.MenuPublishSnapshots
            .AsNoTracking()
            .OrderByDescending(s => s.PublishedAt)
            .Take(25)
            .Select(s => new
            {
                s.MenuId,
                s.OwnerId,
                s.TenantId,
                s.PublishedAt
            })
            .ToListAsync(ct);

        return Results.Ok(new
        {
            degradedCount,
            degradedByProvider,
            degradedEntries,
            recentMenus
        });
    }

    internal static async Task<IResult> RetryDlqMenuAsync(
        string menuId,
        GatewayCaller caller,
        NeaslatorDbContext db,
        IPublishEndpoint publisher,
        TimeProvider clock,
        CancellationToken ct)
    {
        if (!caller.SeesEveryTenant)
            return Forbidden();

        if (!Ulid.TryParse(menuId, out Ulid parsedMenuId))
            return Results.BadRequest(new { error = "Invalid menu ID format" });

        var snapshot = await db.MenuPublishSnapshots
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.MenuId == parsedMenuId, ct);

        if (snapshot is null)
            return Results.NotFound(new { error = "No translation history for this menu" });

        string storedSourceLang = "tr";
        try
        {
            var parsedSnapshot = System.Text.Json.JsonSerializer.Deserialize<Neaslator.Infrastructure.Diff.MenuSnapshot>(snapshot.SnapshotJson);
            if (!string.IsNullOrWhiteSpace(parsedSnapshot?.SourceLanguageCode))
                storedSourceLang = parsedSnapshot.SourceLanguageCode;
        }
        catch (System.Text.Json.JsonException) { }

        await publisher.Publish(new StartTranslationCommand
        {
            MenuId = parsedMenuId,
            OwnerId = snapshot.OwnerId,
            TenantId = snapshot.TenantId,
            SourceLanguageCode = storedSourceLang,
            VenueType = "Restaurant",
            CuisineType = "General",
            IgnorePreviousSnapshot = true,
            TriggeredAt = clock.GetUtcNow()
        }, ct);

        await db.SaveChangesAsync(ct);

        return Results.Accepted(value: new { menuId = parsedMenuId, status = "retry_scheduled" });
    }

    internal static async Task<IResult> TriggerQualityUpgradeAsync(
        GatewayCaller caller,
        QualityUpgradeJob? job,
        QualityUpgradeTracker tracker,
        CancellationToken ct)
    {
        if (!caller.SeesEveryTenant)
            return Forbidden();

        if (job is null)
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "JOB_UNAVAILABLE", detail: "Quality upgrade job is not registered.");

        await job.UpgradeDegradedEntries(ct);
        return Results.Ok(tracker.Snapshot());
    }

    internal static async Task<IResult> PurgeCacheAsync(
        PurgeCacheRequest body,
        GatewayCaller caller,
        NeaslatorDbContext db,
        ITranslationCache cache,
        IConnectionMultiplexer garnet,
        CancellationToken ct)
    {
        if (!caller.SeesEveryTenant)
            return Forbidden();

        string mode = (body.Mode ?? "l1_all").Trim().ToLowerInvariant();
        long purgedL1Keys = 0;
        int purgedDbEntries = 0;

        switch (mode)
        {
            case "l1_entry":
                if (body.SourceHash is null || string.IsNullOrWhiteSpace(body.TargetLanguageCode))
                    return Results.BadRequest(new { error = "SourceHash and TargetLanguageCode are required for l1_entry mode." });

                if (!string.IsNullOrWhiteSpace(body.SourceLanguageCode))
                    await cache.InvalidateAsync(body.SourceLanguageCode.Trim(), body.SourceHash.Value, body.TargetLanguageCode.Trim());
                else
                    await cache.InvalidateAsync(body.SourceHash.Value, body.TargetLanguageCode.Trim());
                purgedL1Keys = 1;
                break;

            case "l1_all":
                purgedL1Keys = await DeleteAllL1KeysAsync(garnet);
                break;

            case "degraded_db":
                var degradedKeys = await db.TranslationMemory
                    .AsNoTracking()
                    .Where(e => e.ProviderTier > TranslationProviderTier.Primary)
                    .Select(e => new { e.SourceLanguageCode, e.SourceHash, e.TargetLanguageCode })
                    .ToListAsync(ct);

                foreach (var item in degradedKeys)
                {
                    await cache.InvalidateAsync(item.SourceLanguageCode, item.SourceHash, item.TargetLanguageCode);
                    purgedL1Keys++;
                }

                purgedDbEntries = await db.TranslationMemory
                    .Where(e => e.ProviderTier > TranslationProviderTier.Primary)
                    .ExecuteDeleteAsync(ct);
                break;

            default:
                return Results.BadRequest(new { error = "Unsupported purge mode. Use l1_all, l1_entry, or degraded_db." });
        }

        return Results.Ok(new { mode, purgedL1Keys, purgedDbEntries });
    }

    private static async Task<long> DeleteAllL1KeysAsync(IConnectionMultiplexer garnet)
    {
        IDatabase db = garnet.GetDatabase();
        long deleted = 0;

        foreach (System.Net.EndPoint endpoint in garnet.GetEndPoints())
        {
            IServer server = garnet.GetServer(endpoint);
            List<RedisKey> batch = new(256);
            await foreach (RedisKey key in server.KeysAsync(pattern: "neaslator:t:*", pageSize: 256))
            {
                batch.Add(key);
                if (batch.Count >= 256)
                {
                    deleted += await db.KeyDeleteAsync(batch.ToArray());
                    batch.Clear();
                }
            }

            if (batch.Count > 0)
                deleted += await db.KeyDeleteAsync(batch.ToArray());
        }

        return deleted;
    }

    private static IResult Forbidden() => Results.Problem(
        statusCode: StatusCodes.Status403Forbidden,
        title: "FORBIDDEN",
        detail: "Neaslator administration endpoints are restricted to platform administrators.");
}
