using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Neaslator.Infrastructure.Auth;

/// <summary>
/// Authenticates SignalR hub and HTTP callers via either:
/// 1. Internal gateway auth forwarding (<c>X-Internal-Key</c> + <c>X-User-Id</c> + identity headers), or
/// 2. Bearer JWT / signed hub token (<c>Authorization: Bearer ...</c>, or <c>?access_token=</c> / <c>?hub_token=</c> on <c>/hubs/</c>).
/// </summary>
public sealed class NeaslatorAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    private const string InternalKeyHeader = "X-Internal-Key";
    private const string UserIdHeader = "X-User-Id";
    private const string TenantIdHeader = "X-Tenant-Id";
    private const string OrgRoleHeader = "X-Org-Role";
    private const string AccountRoleHeader = "X-Account-Role";
    private const string AccessSnapshotHeaderName = "X-Access-Snapshot";
    private const string VenueScopeHeader = "X-Venue-Scope";
    private const string UserPermissionsHeader = "X-User-Permissions";

    private readonly HubTokenValidator _tokenValidator;
    private readonly string? _expectedInternalKey;

    public NeaslatorAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        IConfiguration configuration,
        HubTokenValidator tokenValidator)
        : base(options, logger, encoder)
    {
        _tokenValidator = tokenValidator;
        _expectedInternalKey = configuration["MenuService:InternalApiKey"] ?? configuration["InternalApiKey"];
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (Request.Headers.ContainsKey(InternalKeyHeader))
            return Task.FromResult(AuthenticateGatewayForwarding());

        return Task.FromResult(AuthenticateBearerOrHubToken());
    }

    private AuthenticateResult AuthenticateGatewayForwarding()
    {
        if (string.IsNullOrWhiteSpace(_expectedInternalKey))
            return AuthenticateResult.Fail("Internal API key is not configured.");

        if (!TryReadSingleSafeHeader(Request.Headers, InternalKeyHeader, out string? presentedKey)
            || string.IsNullOrEmpty(presentedKey)
            || !FixedTimeEquals(presentedKey, _expectedInternalKey))
        {
            return AuthenticateResult.Fail("Missing or invalid internal key.");
        }

        if (!TryReadSingleSafeHeader(Request.Headers, UserIdHeader, out string? userIdRaw))
            return AuthenticateResult.Fail("Duplicate or malformed X-User-Id header.");

        // Service-to-service calls carry X-Internal-Key without X-User-Id. They are authorized on
        // HTTP endpoints by InternalKeyMiddleware + GatewayCaller, while [Authorize] on TranslationHub
        // rejects unauthenticated (NoResult) callers with 401.
        if (userIdRaw is null)
            return AuthenticateResult.NoResult();

        if (!Ulid.TryParse(userIdRaw, out Ulid userId) || userId == Ulid.Empty)
            return AuthenticateResult.Fail("Invalid X-User-Id header.");

        if (!TryReadSingleSafeHeader(Request.Headers, TenantIdHeader, out string? tenantIdRaw)
            || !TryReadSingleSafeHeader(Request.Headers, OrgRoleHeader, out string? orgRole)
            || !TryReadSingleSafeHeader(Request.Headers, AccountRoleHeader, out string? accountRole)
            || !TryReadSingleSafeHeader(Request.Headers, AccessSnapshotHeaderName, out string? accessSnapshot)
            || !TryReadSingleSafeHeader(Request.Headers, VenueScopeHeader, out string? venueScope)
            || !TryReadSingleSafeHeader(Request.Headers, UserPermissionsHeader, out string? permissions))
        {
            return AuthenticateResult.Fail("Duplicate or malformed gateway identity headers.");
        }

        List<Claim> claims =
        [
            new(ClaimTypes.NameIdentifier, userId.ToString()),
            new(NeaslatorHubClaims.UserId, userId.ToString()),
            new(NeaslatorHubClaims.AuthMode, "gateway"),
        ];

        if (tenantIdRaw is not null)
        {
            if (!Ulid.TryParse(tenantIdRaw, out Ulid tenantId) || tenantId == Ulid.Empty)
                return AuthenticateResult.Fail("Invalid X-Tenant-Id header.");

            claims.Add(new Claim(NeaslatorHubClaims.TenantId, tenantId.ToString()));
        }

        if (!string.IsNullOrWhiteSpace(orgRole))
        {
            claims.Add(new Claim(NeaslatorHubClaims.OrgRole, orgRole));
            claims.Add(new Claim(ClaimTypes.Role, orgRole));
        }

        if (string.Equals(accountRole, NeaslatorHubClaims.PlatformAdminRole, StringComparison.Ordinal))
            claims.Add(new Claim(NeaslatorHubClaims.AccountRole, NeaslatorHubClaims.PlatformAdminRole));

        if (!string.IsNullOrWhiteSpace(accessSnapshot))
            claims.Add(new Claim(NeaslatorHubClaims.AccessSnapshot, accessSnapshot));

        if (!string.IsNullOrWhiteSpace(permissions))
        {
            foreach (string permission in permissions.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                claims.Add(new Claim(NeaslatorHubClaims.UserPermission, permission));
            }
        }

        claims.AddRange(NeaslatorHubClaims.ParseVenueScope(venueScope));

        ClaimsIdentity identity = new(claims, Scheme.Name);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
    }

    private AuthenticateResult AuthenticateBearerOrHubToken()
    {
        if (!TryResolveToken(out string? token, out string? error))
            return error is null ? AuthenticateResult.NoResult() : AuthenticateResult.Fail(error);

        HubTokenValidationResult validation = _tokenValidator.Validate(token);
        if (!validation.IsValid || validation.Principal is null)
            return AuthenticateResult.Fail(validation.Error ?? "Invalid token.");

        return AuthenticateResult.Success(new AuthenticationTicket(validation.Principal, Scheme.Name));
    }

    private bool TryResolveToken(out string? token, out string? error)
    {
        token = null;
        error = null;

        if (Request.Headers.TryGetValue("Authorization", out StringValues authValues) && authValues.Count > 0)
        {
            if (authValues.Count > 1)
            {
                error = "Duplicate Authorization header.";
                return false;
            }

            string? header = authValues[0];
            if (string.IsNullOrWhiteSpace(header)
                || !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                error = "Unsupported Authorization scheme.";
                return false;
            }

            token = header["Bearer ".Length..].Trim();
            if (string.IsNullOrEmpty(token))
            {
                error = "Empty Bearer token.";
                return false;
            }

            return true;
        }

        if (!Request.Path.StartsWithSegments("/hubs", StringComparison.OrdinalIgnoreCase))
            return false;

        StringValues accessTokens = Request.Query["access_token"];
        StringValues hubTokens = Request.Query["hub_token"];

        if (accessTokens.Count > 1 || hubTokens.Count > 1)
        {
            error = "Duplicate hub token query parameter.";
            return false;
        }

        string? accessToken = accessTokens.Count == 1 ? accessTokens[0] : null;
        string? hubToken = hubTokens.Count == 1 ? hubTokens[0] : null;

        if (accessToken is not null && hubToken is not null && !string.Equals(accessToken, hubToken, StringComparison.Ordinal))
        {
            error = "Conflicting hub token query parameters.";
            return false;
        }

        token = accessToken ?? hubToken;
        if (token is null)
            return false;

        if (string.IsNullOrWhiteSpace(token))
        {
            error = "Empty hub token.";
            return false;
        }

        return true;
    }

    private static bool TryReadSingleSafeHeader(IHeaderDictionary headers, string name, out string? value)
    {
        value = null;
        if (!headers.TryGetValue(name, out StringValues values) || values.Count == 0)
            return true;

        if (values.Count > 1)
            return false;

        string? raw = values[0];
        if (raw is null)
            return true;

        foreach (char c in raw)
        {
            if (char.IsControl(c))
                return false;
        }

        value = raw;
        return true;
    }

    private static bool FixedTimeEquals(string left, string right)
    {
        byte[] a = Encoding.UTF8.GetBytes(left);
        byte[] b = Encoding.UTF8.GetBytes(right);
        return CryptographicOperations.FixedTimeEquals(a, b);
    }
}
