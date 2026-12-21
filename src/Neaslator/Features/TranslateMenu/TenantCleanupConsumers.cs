using MassTransit;
using Microsoft.EntityFrameworkCore;
using Neavents.Messaging.Contracts.Identity;
using Neaslator.Domain.Entities;
using Neaslator.Infrastructure.LanguagePolicy;
using Neaslator.Persistence;
using StackExchange.Redis;

namespace Neaslator.Features.TranslateMenu;

public sealed partial class VenueDeletedConsumer(
    NeaslatorDbContext db,
    ILogger<VenueDeletedConsumer> logger,
    IConnectionMultiplexer? garnet = null) : IConsumer<VenueDeleted>
{
    public async Task Consume(ConsumeContext<VenueDeleted> context)
    {
        VenueDeleted message = context.Message;
        CancellationToken ct = context.CancellationToken;

        List<MenuPublishSnapshot> snapshots = await db.MenuPublishSnapshots
            .Where(s => s.OwnerId == message.VenueId && (s.TenantId == null || s.TenantId == message.OrgId))
            .ToListAsync(ct);

        if (snapshots.Count > 0)
        {
            db.MenuPublishSnapshots.RemoveRange(snapshots);
            await db.SaveChangesAsync(ct);
        }

        await PurgeGarnetKeysAsync(
            snapshots.Select(s => (RedisKey)$"neaslator:debounce:{s.MenuId}")
                .Append((RedisKey)IdentityTranslationLanguagePolicySource.OwnerKey(message.VenueId)));

        LogPurgedVenue(logger, snapshots.Count, message.VenueId, message.OrgId);
    }

    private async Task PurgeGarnetKeysAsync(IEnumerable<RedisKey> keys)
    {
        if (garnet is null) return;
        RedisKey[] keyArray = keys.ToArray();
        if (keyArray.Length == 0) return;

        try
        {
            await garnet.GetDatabase().KeyDeleteAsync(keyArray);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogGarnetCleanupFailed(logger, ex);
        }
    }

    [LoggerMessage(EventId = 7401, Level = LogLevel.Information,
        Message = "Purged {Count} menu snapshot(s) for deleted venue {VenueId} in org {OrgId}")]
    private static partial void LogPurgedVenue(ILogger logger, int count, Ulid venueId, Ulid orgId);

    [LoggerMessage(EventId = 7402, Level = LogLevel.Warning,
        Message = "Best-effort Garnet key cleanup failed during venue deletion")]
    private static partial void LogGarnetCleanupFailed(ILogger logger, Exception ex);
}

public sealed partial class OrgDeactivatedConsumer(
    NeaslatorDbContext db,
    ITranslationLanguagePolicySource languagePolicies,
    ILogger<OrgDeactivatedConsumer> logger,
    IConnectionMultiplexer? garnet = null) : IConsumer<OrgDeactivated>
{
    public async Task Consume(ConsumeContext<OrgDeactivated> context)
    {
        OrgDeactivated message = context.Message;
        CancellationToken ct = context.CancellationToken;

        List<MenuPublishSnapshot> snapshots = await db.MenuPublishSnapshots
            .Where(s => s.TenantId == message.OrgId || s.OwnerId == message.OrgId)
            .ToListAsync(ct);

        if (snapshots.Count > 0)
        {
            db.MenuPublishSnapshots.RemoveRange(snapshots);
            await db.SaveChangesAsync(ct);
        }

        try
        {
            await languagePolicies.ForgetOrganisationAsync(message.OrgId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogPolicyCleanupFailed(logger, ex, message.OrgId);
        }

        if (garnet is not null && snapshots.Count > 0)
        {
            try
            {
                RedisKey[] debounceKeys = snapshots
                    .Select(s => (RedisKey)$"neaslator:debounce:{s.MenuId}")
                    .ToArray();
                await garnet.GetDatabase().KeyDeleteAsync(debounceKeys);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogGarnetCleanupFailed(logger, ex, message.OrgId);
            }
        }

        LogPurgedOrg(logger, snapshots.Count, message.OrgId);
    }

    [LoggerMessage(EventId = 7403, Level = LogLevel.Information,
        Message = "Purged {Count} menu snapshot(s) for deactivated org {OrgId}")]
    private static partial void LogPurgedOrg(ILogger logger, int count, Ulid orgId);

    [LoggerMessage(EventId = 7404, Level = LogLevel.Warning,
        Message = "Best-effort language policy cache cleanup failed for deactivated org {OrgId}")]
    private static partial void LogPolicyCleanupFailed(ILogger logger, Exception ex, Ulid orgId);

    [LoggerMessage(EventId = 7405, Level = LogLevel.Warning,
        Message = "Best-effort Garnet debounce cleanup failed for deactivated org {OrgId}")]
    private static partial void LogGarnetCleanupFailed(ILogger logger, Exception ex, Ulid orgId);
}
