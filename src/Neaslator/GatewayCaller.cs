namespace Neaslator;

public sealed record GatewayCaller(
    Ulid? TenantId,
    bool IsPlatformAdmin,
    bool IsServiceCall,
    string? OrgRole = null,
    IReadOnlySet<string>? Permissions = null,
    IReadOnlySet<Ulid>? ScopedEntityIds = null)
{
    public const string PlatformAdminRole = "platform_admin";
    public const string OwnerRole = "owner";

    public static GatewayCaller From(HttpRequest request)
    {
        bool isServiceCall = !request.Headers.ContainsKey("X-User-Id");
        Microsoft.Extensions.Primitives.StringValues tenantValues = request.Headers["X-Tenant-Id"];
        Ulid? tenantId = tenantValues.Count == 1 && Ulid.TryParse(tenantValues[0], out Ulid parsed) ? parsed : null;
        Microsoft.Extensions.Primitives.StringValues roleValues = request.Headers["X-Account-Role"];
        bool isPlatformAdmin = roleValues.Count == 1 && string.Equals(
            roleValues[0], PlatformAdminRole, StringComparison.OrdinalIgnoreCase);

        string? orgRole = request.Headers["X-Org-Role"].FirstOrDefault();
        HashSet<string>? permissions = ParsePermissions(request.Headers["X-User-Permissions"].FirstOrDefault());
        HashSet<Ulid>? scopes = ParseScopes(request.Headers["X-Venue-Scope"].FirstOrDefault());

        return new GatewayCaller(tenantId, isPlatformAdmin, isServiceCall, orgRole, permissions, scopes);
    }

    public bool SeesEveryTenant => IsServiceCall || IsPlatformAdmin;

    public bool MaySee(Ulid? ownerTenantId) =>
        SeesEveryTenant || (ownerTenantId is not null && ownerTenantId == TenantId);

    public bool HasPermission(string permission)
    {
        if (SeesEveryTenant || string.Equals(OrgRole, OwnerRole, StringComparison.OrdinalIgnoreCase)) return true;
        if (Permissions is null || Permissions.Count == 0) return false;
        if (Permissions.Contains(permission) || Permissions.Contains("*")) return true;

        string[] segments = permission.Split('.');
        for (int length = segments.Length - 1; length >= 1; length--)
        {
            if (Permissions.Contains(string.Join('.', segments.Take(length)) + ".*")) return true;
        }
        return false;
    }

    public bool IsWithinScope(Ulid? entityId)
    {
        if (SeesEveryTenant || ScopedEntityIds is null || ScopedEntityIds.Count == 0) return true;
        return entityId is { } id && ScopedEntityIds.Contains(id);
    }

    public bool MayWriteMenu(Ulid? ownerTenantId, Ulid? ownerId) =>
        MaySee(ownerTenantId) && HasPermission("qrsmartmenu.menu.update") && IsWithinScope(ownerId);

    public bool MayUseOnDemandTranslation() =>
        SeesEveryTenant
        || HasPermission("qrsmartmenu.menu.update")
        || HasPermission("qrsmartmenu.menu.create");

    private static HashSet<string>? ParsePermissions(string? header)
    {
        if (string.IsNullOrWhiteSpace(header)) return null;
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (string p in header.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            set.Add(p);
        return set;
    }

    private static HashSet<Ulid>? ParseScopes(string? header)
    {
        if (string.IsNullOrWhiteSpace(header)) return null;
        var set = new HashSet<Ulid>();
        foreach (string entry in header.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int colon = entry.LastIndexOf(':');
            string raw = colon >= 0 ? entry[(colon + 1)..] : entry;
            if (Ulid.TryParse(raw, out Ulid id)) set.Add(id);
        }
        return set.Count > 0 ? set : null;
    }
}
