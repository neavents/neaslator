using System.Security.Claims;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Neaslator.Infrastructure.Auth;
using Neaslator.Persistence;
using StackExchange.Redis;

namespace Neaslator.Infrastructure.Access;

public interface ITranslationGroupAuthorizer
{
    Task AuthorizeVenueGroupAsync(ClaimsPrincipal? user, Ulid ownerId, CancellationToken ct);

    Task AuthorizeMenuGroupAsync(ClaimsPrincipal? user, Ulid menuId, CancellationToken ct);
}

/// <summary>
/// Verifies that a SignalR caller may subscribe to a venue or menu group using
/// <see cref="AccessSnapshotClient"/> (L1 + Garnet-cached) and Garnet-cached
/// venue/menu ownership keys (at most 2 colons: <c>neaslator:venue-owner:{id}</c>,
/// <c>neaslator:menu-owner:{id}</c>) so warm hits execute zero extra SQL or HTTP calls.
/// </summary>
internal sealed partial class TranslationGroupAuthorizer(
    AccessSnapshotClient snapshots,
    IConnectionMultiplexer garnet,
    NeaslatorDbContext db,
    IIdentityVenueClient identityVenues,
    ILogger<TranslationGroupAuthorizer> logger) : ITranslationGroupAuthorizer
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(12);

    public static string VenueOwnerKey(Ulid ownerId) => $"neaslator:venue-owner:{ownerId}";

    public static string MenuOwnerKey(Ulid menuId) => $"neaslator:menu-owner:{menuId}";

    public async Task AuthorizeVenueGroupAsync(ClaimsPrincipal? user, Ulid ownerId, CancellationToken ct)
    {
        CallerIdentity caller = ExtractCaller(user);
        if (ownerId == Ulid.Empty)
            throw new HubException("Invalid venue identifier.");

        AccessSnapshot? snapshot = await ResolveSnapshotAsync(user, caller, ct).ConfigureAwait(false);

        if (caller.IsPlatformAdmin)
            return;

        Ulid tenantId = caller.TenantId!.Value;

        if (ownerId == tenantId)
        {
            EnsureVenueScopePermits(user!, snapshot, ownerId);
            return;
        }

        if (snapshot is not null && snapshot.Document.Venues.ContainsKey(ownerId.ToString()))
        {
            EnsureVenueScopePermits(user!, snapshot, ownerId);
            return;
        }

        Ulid? resolvedTenant = await ResolveVenueTenantAsync(ownerId, ct).ConfigureAwait(false);
        if (resolvedTenant != tenantId)
            throw new HubException("Not authorized to join this venue group.");

        EnsureVenueScopePermits(user!, snapshot, ownerId);
    }

    public async Task AuthorizeMenuGroupAsync(ClaimsPrincipal? user, Ulid menuId, CancellationToken ct)
    {
        CallerIdentity caller = ExtractCaller(user);
        if (menuId == Ulid.Empty)
            throw new HubException("Invalid menu identifier.");

        AccessSnapshot? snapshot = await ResolveSnapshotAsync(user, caller, ct).ConfigureAwait(false);

        if (caller.IsPlatformAdmin)
            return;

        Ulid tenantId = caller.TenantId!.Value;
        (Ulid MenuTenantId, Ulid MenuOwnerId)? ownership = await ResolveMenuOwnershipAsync(menuId, ct).ConfigureAwait(false);
        if (ownership is null || ownership.Value.MenuTenantId != tenantId)
            throw new HubException("Not authorized to join this menu group.");

        EnsureVenueScopePermits(user!, snapshot, ownership.Value.MenuOwnerId);
    }

    private async Task<AccessSnapshot?> ResolveSnapshotAsync(
        ClaimsPrincipal? user, CallerIdentity caller, CancellationToken ct)
    {
        string? snapshotHeader = user?.FindFirstValue(NeaslatorHubClaims.AccessSnapshot);
        if (string.IsNullOrWhiteSpace(snapshotHeader))
            return null;

        AccessSnapshotLookup lookup = await snapshots.LookupAsync(snapshotHeader, ct).ConfigureAwait(false);
        if (lookup.Outcome != AccessSnapshotOutcome.Found || lookup.Snapshot is null)
            throw new HubException("Access snapshot could not be verified.");

        if (caller.TenantId is { } tenantId
            && !string.Equals(lookup.Snapshot.OrgId, tenantId.ToString(), StringComparison.OrdinalIgnoreCase))
        {
            throw new HubException("Access snapshot tenant mismatch.");
        }

        if (!string.Equals(lookup.Snapshot.UserId, caller.UserId.ToString(), StringComparison.OrdinalIgnoreCase))
            throw new HubException("Access snapshot user mismatch.");

        return lookup.Snapshot;
    }

    private async Task<Ulid?> ResolveVenueTenantAsync(Ulid ownerId, CancellationToken ct)
    {
        string key = VenueOwnerKey(ownerId);
        string? cached = await TryGetCacheStringAsync(key).ConfigureAwait(false);
        if (Ulid.TryParse(cached, out Ulid cachedTenant) && cachedTenant != Ulid.Empty)
            return cachedTenant;

        VenueLookupResult identityLookup = await identityVenues.GetVenueOwnerAsync(ownerId, ct).ConfigureAwait(false);
        if (identityLookup.Outcome == VenueLookupOutcome.Unavailable)
            throw new HubException("Unable to verify venue authorization.");

        if (identityLookup.Outcome == VenueLookupOutcome.Found && identityLookup.TenantId is { } identityTenant)
        {
            await TrySetCacheStringAsync(key, identityTenant.ToString()).ConfigureAwait(false);
            return identityTenant;
        }

        Ulid? dbTenant = await db.MenuPublishSnapshots
            .AsNoTracking()
            .Where(s => s.OwnerId == ownerId && s.TenantId != null)
            .Select(s => s.TenantId)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (dbTenant is { } resolved && resolved != Ulid.Empty)
        {
            await TrySetCacheStringAsync(key, resolved.ToString()).ConfigureAwait(false);
            return resolved;
        }

        return null;
    }

    private async Task<(Ulid TenantId, Ulid OwnerId)?> ResolveMenuOwnershipAsync(Ulid menuId, CancellationToken ct)
    {
        string key = MenuOwnerKey(menuId);
        string? cached = await TryGetCacheStringAsync(key).ConfigureAwait(false);
        if (TryParseMenuOwnership(cached, out Ulid cachedTenant, out Ulid cachedOwner))
            return (cachedTenant, cachedOwner);

        var row = await db.MenuPublishSnapshots
            .AsNoTracking()
            .Where(s => s.MenuId == menuId && s.TenantId != null)
            .Select(s => new { s.TenantId, s.OwnerId })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (row?.TenantId is not { } tenantId || tenantId == Ulid.Empty)
            return null;

        await TrySetCacheStringAsync(key, $"{tenantId}:{row.OwnerId}").ConfigureAwait(false);
        return (tenantId, row.OwnerId);
    }

    private async Task<string?> TryGetCacheStringAsync(string key)
    {
        try
        {
            RedisValue value = await garnet.GetDatabase().StringGetAsync(key).ConfigureAwait(false);
            return value.HasValue ? value.ToString() : null;
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            LogGarnetReadFailed(logger, ex, key);
            return null;
        }
    }

    private async Task TrySetCacheStringAsync(string key, string value)
    {
        try
        {
            await garnet.GetDatabase().StringSetAsync(key, value, CacheTtl).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            LogGarnetWriteFailed(logger, ex, key);
        }
    }

    private static CallerIdentity ExtractCaller(ClaimsPrincipal? user)
    {
        if (user?.Identity?.IsAuthenticated != true)
            throw new HubException("Authentication is required.");

        string? rawUserId = user.FindFirstValue(NeaslatorHubClaims.UserId)
            ?? user.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!Ulid.TryParse(rawUserId, out Ulid userId) || userId == Ulid.Empty)
            throw new HubException("Authenticated user identifier is missing.");

        bool isPlatformAdmin = user.HasClaim(NeaslatorHubClaims.AccountRole, NeaslatorHubClaims.PlatformAdminRole);
        string? rawTenantId = user.FindFirstValue(NeaslatorHubClaims.TenantId);
        Ulid? tenantId = Ulid.TryParse(rawTenantId, out Ulid parsedTenant) && parsedTenant != Ulid.Empty
            ? parsedTenant
            : null;

        if (!isPlatformAdmin && tenantId is null)
            throw new HubException("Tenant context is required.");

        return new CallerIdentity(userId, tenantId, isPlatformAdmin);
    }

    private static void EnsureVenueScopePermits(ClaimsPrincipal user, AccessSnapshot? snapshot, Ulid venueId)
    {
        if (user.HasClaim(c => c.Type == NeaslatorHubClaims.VenueScopeNarrowed))
        {
            HashSet<Ulid> allowedVenues = [];
            foreach (Claim claim in user.FindAll(NeaslatorHubClaims.VenueScopeEntry))
            {
                int colon = claim.Value.LastIndexOf(':');
                string idPart = colon >= 0 ? claim.Value[(colon + 1)..] : claim.Value;
                if (Ulid.TryParse(idPart, out Ulid parsed) && parsed != Ulid.Empty)
                    allowedVenues.Add(parsed);
            }

            if (!allowedVenues.Contains(venueId))
                throw new HubException("Venue is outside the caller's authorized scope.");
        }

        if (snapshot is null)
            return;

        if (string.Equals(snapshot.Document.Role, "owner", StringComparison.OrdinalIgnoreCase))
            return;

        if (snapshot.Document.Permissions.Count > 0)
        {
            int entryIdx = snapshot.Document.Venues.TryGetValue(venueId.ToString(), out int venueIdx)
                ? venueIdx
                : snapshot.Document.Org;

            if (entryIdx < 0 || entryIdx >= snapshot.Document.Entries.Count)
                throw new HubException("Venue is outside the caller's access snapshot.");

            byte[] bits = Convert.FromBase64String(snapshot.Document.Entries[entryIdx].Bits);
            bool hasAnyPermission = false;
            foreach (byte b in bits)
            {
                if (b != 0)
                {
                    hasAnyPermission = true;
                    break;
                }
            }

            if (!hasAnyPermission)
                throw new HubException("Venue is outside the caller's access snapshot.");
        }
    }

    private static bool TryParseMenuOwnership(string? raw, out Ulid tenantId, out Ulid ownerId)
    {
        tenantId = default;
        ownerId = default;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        int sep = raw.IndexOf(':');
        if (sep <= 0 || sep >= raw.Length - 1)
            return false;

        return Ulid.TryParse(raw.AsSpan(0, sep), out tenantId) && tenantId != Ulid.Empty
            && Ulid.TryParse(raw.AsSpan(sep + 1), out ownerId) && ownerId != Ulid.Empty;
    }

    private readonly record struct CallerIdentity(Ulid UserId, Ulid? TenantId, bool IsPlatformAdmin);

    [LoggerMessage(EventId = 7403, Level = LogLevel.Warning,
        Message = "Garnet read failed for key {CacheKey}; falling back to authoritative source")]
    private static partial void LogGarnetReadFailed(ILogger logger, Exception ex, string cacheKey);

    [LoggerMessage(EventId = 7404, Level = LogLevel.Warning,
        Message = "Garnet write failed for key {CacheKey}")]
    private static partial void LogGarnetWriteFailed(ILogger logger, Exception ex, string cacheKey);
}
