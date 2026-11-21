using System.Security.Claims;

namespace Neaslator.Infrastructure.Auth;

public static class NeaslatorAuthenticationDefaults
{
    public const string SchemeName = "NeaslatorHubAuth";
}

public static class NeaslatorHubClaims
{
    public const string UserId = "neavents:user_id";
    public const string TenantId = "neavents:tenant_id";
    public const string OrgRole = "neavents:org_role";
    public const string AccountRole = "neavents:account_role";
    public const string AccessSnapshot = "neavents:access_snapshot";
    public const string VenueScopeNarrowed = "neavents:venue_scope_narrowed";
    public const string VenueScopeEntry = "neavents:venue_scope";
    public const string UserPermission = "neavents:permission";
    public const string AuthMode = "neavents:auth_mode";
    public const string PlatformAdminRole = "platform_admin";

    public static IEnumerable<Claim> ParseVenueScope(string? scopeValue)
    {
        if (string.IsNullOrWhiteSpace(scopeValue))
            yield break;

        yield return new Claim(VenueScopeNarrowed, bool.TrueString);

        string[] entries = scopeValue.Split(
            [',', ' '],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (string entry in entries)
        {
            yield return new Claim(VenueScopeEntry, entry);
        }
    }
}
