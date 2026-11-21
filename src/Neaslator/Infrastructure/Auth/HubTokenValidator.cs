using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Neaslator.Infrastructure.Auth;

public sealed record HubTokenValidationResult(bool IsValid, ClaimsPrincipal? Principal, string? Error)
{
    public static HubTokenValidationResult Success(ClaimsPrincipal principal) => new(true, principal, null);

    public static HubTokenValidationResult Failure(string error) => new(false, null, error);
}

/// <summary>
/// Validates HS256 JWT / signed hub tokens minted by identity or the hub token issuer,
/// using <see cref="TimeProvider"/> for deterministic lifetime checks.
/// </summary>
public sealed class HubTokenValidator
{
    private const int MaxTokenLength = 8192;

    private readonly IConfiguration _configuration;
    private readonly TimeProvider _timeProvider;

    public HubTokenValidator(IConfiguration configuration, TimeProvider timeProvider)
    {
        _configuration = configuration;
        _timeProvider = timeProvider;
    }

    public HubTokenValidationResult Validate(string? token)
    {
        string? signingKey = _configuration["TokenExchange:SigningKey"] ?? _configuration["HubAuth:SigningKey"];
        if (string.IsNullOrWhiteSpace(signingKey) || Encoding.UTF8.GetByteCount(signingKey) < 32)
            return HubTokenValidationResult.Failure("Hub token signing key is not configured.");

        if (string.IsNullOrWhiteSpace(token) || token.Length > MaxTokenLength)
            return HubTokenValidationResult.Failure("Missing or oversized token.");

        string[] parts = token.Split('.');
        if (parts.Length != 3 || parts.Any(string.IsNullOrWhiteSpace))
            return HubTokenValidationResult.Failure("Malformed JWT structure.");

        if (!TryDecodeBase64Url(parts[0], out byte[] headerBytes)
            || !TryDecodeBase64Url(parts[2], out byte[] signatureBytes)
            || !TryDecodeBase64Url(parts[1], out byte[] payloadBytes))
        {
            return HubTokenValidationResult.Failure("Invalid Base64Url encoding.");
        }

        if (!VerifyHeader(headerBytes))
            return HubTokenValidationResult.Failure("Unsupported JWT algorithm or header.");

        byte[] keyBytes = Encoding.UTF8.GetBytes(signingKey);
        byte[] signingInput = Encoding.UTF8.GetBytes($"{parts[0]}.{parts[1]}");
        byte[] expectedSignature = HMACSHA256.HashData(keyBytes, signingInput);

        if (signatureBytes.Length != expectedSignature.Length
            || !CryptographicOperations.FixedTimeEquals(signatureBytes, expectedSignature))
        {
            return HubTokenValidationResult.Failure("Invalid token signature.");
        }

        return ParseAndValidateClaims(payloadBytes);
    }

    private HubTokenValidationResult ParseAndValidateClaims(byte[] payloadBytes)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(payloadBytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return HubTokenValidationResult.Failure("Invalid JWT payload.");

            JsonElement root = doc.RootElement;
            DateTimeOffset now = _timeProvider.GetUtcNow();

            if (!TryReadUnixSeconds(root, "exp", out long expSeconds))
                return HubTokenValidationResult.Failure("Token missing expiration claim.");

            if (DateTimeOffset.FromUnixTimeSeconds(expSeconds) <= now)
                return HubTokenValidationResult.Failure("Token has expired.");

            if (root.TryGetProperty("nbf", out _))
            {
                if (!TryReadUnixSeconds(root, "nbf", out long nbfSeconds))
                    return HubTokenValidationResult.Failure("Invalid nbf claim.");

                if (DateTimeOffset.FromUnixTimeSeconds(nbfSeconds) > now)
                    return HubTokenValidationResult.Failure("Token is not yet valid.");
            }

            string expectedIssuer = _configuration["TokenExchange:Issuer"] ?? "neavents-identity";
            if (!TryGetString(root, "iss", out string? issuer)
                || !string.Equals(issuer, expectedIssuer, StringComparison.Ordinal))
            {
                return HubTokenValidationResult.Failure("Invalid token issuer.");
            }

            string expectedAudience = _configuration["TokenExchange:Audience"] ?? "neavents-services";
            if (!MatchesAudience(root, expectedAudience))
                return HubTokenValidationResult.Failure("Invalid token audience.");

            if (!TryGetString(root, "sub", out string? sub)
                && !TryGetString(root, ClaimTypes.NameIdentifier, out sub))
            {
                return HubTokenValidationResult.Failure("Token missing subject.");
            }

            if (!Ulid.TryParse(sub, out Ulid userId) || userId == Ulid.Empty)
                return HubTokenValidationResult.Failure("Invalid subject identifier.");

            List<Claim> claims =
            [
                new(ClaimTypes.NameIdentifier, userId.ToString()),
                new(NeaslatorHubClaims.UserId, userId.ToString()),
                new(NeaslatorHubClaims.AuthMode, "jwt"),
            ];

            if (TryGetString(root, "org_id", out string? rawTenant)
                || TryGetString(root, "tenant_id", out rawTenant))
            {
                if (!Ulid.TryParse(rawTenant, out Ulid tenantId) || tenantId == Ulid.Empty)
                    return HubTokenValidationResult.Failure("Invalid tenant identifier claim.");

                claims.Add(new Claim(NeaslatorHubClaims.TenantId, tenantId.ToString()));
            }

            if (TryGetString(root, "org_role", out string? orgRole) && !string.IsNullOrWhiteSpace(orgRole))
            {
                claims.Add(new Claim(NeaslatorHubClaims.OrgRole, orgRole));
                claims.Add(new Claim(ClaimTypes.Role, orgRole));
            }

            if (TryGetString(root, "account_role", out string? accountRole)
                && string.Equals(accountRole, NeaslatorHubClaims.PlatformAdminRole, StringComparison.Ordinal))
            {
                claims.Add(new Claim(NeaslatorHubClaims.AccountRole, NeaslatorHubClaims.PlatformAdminRole));
            }

            if (TryGetString(root, "access_snapshot", out string? directSnapshot)
                && !string.IsNullOrWhiteSpace(directSnapshot))
            {
                claims.Add(new Claim(NeaslatorHubClaims.AccessSnapshot, directSnapshot));
            }
            else if (TryGetString(root, "asid", out string? asid)
                && TryGetString(root, "asv", out string? asv)
                && !string.IsNullOrWhiteSpace(asid)
                && !string.IsNullOrWhiteSpace(asv))
            {
                claims.Add(new Claim(NeaslatorHubClaims.AccessSnapshot, $"{asid}:{asv}"));
            }

            if (TryGetString(root, "venue_scope", out string? venueScope)
                || TryGetString(root, "delegated_scope", out venueScope))
            {
                claims.AddRange(NeaslatorHubClaims.ParseVenueScope(venueScope));
            }

            ClaimsIdentity identity = new(claims, NeaslatorAuthenticationDefaults.SchemeName);
            return HubTokenValidationResult.Success(new ClaimsPrincipal(identity));
        }
        catch (JsonException)
        {
            return HubTokenValidationResult.Failure("Malformed JWT payload JSON.");
        }
    }

    private static bool VerifyHeader(byte[] headerBytes)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(headerBytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return false;

            if (!TryGetString(doc.RootElement, "alg", out string? alg)
                || !string.Equals(alg, "HS256", StringComparison.Ordinal))
            {
                return false;
            }

            if (TryGetString(doc.RootElement, "typ", out string? typ)
                && !string.Equals(typ, "JWT", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool MatchesAudience(JsonElement root, string expectedAudience)
    {
        if (!root.TryGetProperty("aud", out JsonElement aud))
            return false;

        if (aud.ValueKind == JsonValueKind.String)
            return string.Equals(aud.GetString(), expectedAudience, StringComparison.Ordinal);

        if (aud.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in aud.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String
                    && string.Equals(item.GetString(), expectedAudience, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool TryReadUnixSeconds(JsonElement root, string property, out long value)
    {
        value = 0;
        if (!root.TryGetProperty(property, out JsonElement el) || el.ValueKind != JsonValueKind.Number)
            return false;

        if (el.TryGetInt64(out value))
            return true;

        if (el.TryGetDouble(out double d) && d is >= long.MinValue and <= long.MaxValue)
        {
            value = (long)d;
            return true;
        }

        return false;
    }

    private static bool TryGetString(JsonElement root, string property, out string? value)
    {
        value = null;
        if (!root.TryGetProperty(property, out JsonElement el) || el.ValueKind != JsonValueKind.String)
            return false;

        value = el.GetString();
        return value is not null;
    }

    private static bool TryDecodeBase64Url(string input, out byte[] bytes)
    {
        bytes = [];
        try
        {
            string padded = input.Replace('-', '+').Replace('_', '/');
            int mod = padded.Length % 4;
            if (mod == 1)
                return false;
            if (mod > 0)
                padded = padded.PadRight(padded.Length + (4 - mod), '=');

            bytes = Convert.FromBase64String(padded);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
