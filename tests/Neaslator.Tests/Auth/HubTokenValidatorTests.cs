using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Neaslator.Infrastructure.Auth;

namespace Neaslator.Tests.Auth;

public sealed class HubTokenValidatorTests
{
    private const string SigningKey = "test-signing-key-with-at-least-32-bytes!";
    private static readonly DateTimeOffset BaseTime = new(2026, 11, 22, 12, 0, 0, TimeSpan.Zero);

    private sealed class FakeTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public void Advance(TimeSpan delta) => _now += delta;
        public override DateTimeOffset GetUtcNow() => _now;
    }

    private static HubTokenValidator CreateValidator(
        TimeProvider? timeProvider = null,
        string? signingKey = SigningKey,
        string? issuer = null,
        string? audience = null)
    {
        Dictionary<string, string?> values = [];
        if (signingKey is not null) values["TokenExchange:SigningKey"] = signingKey;
        if (issuer is not null) values["TokenExchange:Issuer"] = issuer;
        if (audience is not null) values["TokenExchange:Audience"] = audience;

        IConfiguration config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        return new HubTokenValidator(config, timeProvider ?? new FakeTimeProvider(BaseTime));
    }

    internal static string MintJwt(
        string signingKey,
        Dictionary<string, object?> payload,
        string alg = "HS256",
        string? typ = "JWT")
    {
        Dictionary<string, object?> header = new() { ["alg"] = alg };
        if (typ is not null) header["typ"] = typ;

        string headerPart = Base64Url(JsonSerializer.SerializeToUtf8Bytes(header));
        string payloadPart = Base64Url(JsonSerializer.SerializeToUtf8Bytes(payload));
        byte[] signature = HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(signingKey),
            Encoding.UTF8.GetBytes($"{headerPart}.{payloadPart}"));

        return $"{headerPart}.{payloadPart}.{Base64Url(signature)}";
    }

    private static Dictionary<string, object?> ValidPayload(Ulid userId, Ulid tenantId, DateTimeOffset exp) => new()
    {
        ["sub"] = userId.ToString(),
        ["org_id"] = tenantId.ToString(),
        ["org_role"] = "owner",
        ["iss"] = "neavents-identity",
        ["aud"] = "neavents-services",
        ["exp"] = exp.ToUnixTimeSeconds(),
    };

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    [Fact]
    public void Validate_ValidToken_ExtractsPrincipalAndClaims()
    {
        Ulid userId = Ulid.NewUlid();
        Ulid tenantId = Ulid.NewUlid();
        Ulid venueId = Ulid.NewUlid();
        Dictionary<string, object?> payload = ValidPayload(userId, tenantId, BaseTime.AddMinutes(5));
        payload["asid"] = $"{tenantId}:{userId}";
        payload["asv"] = "3.0";
        payload["venue_scope"] = $"Venue:{venueId}";
        payload["account_role"] = "platform_admin";

        string token = MintJwt(SigningKey, payload);
        HubTokenValidationResult result = CreateValidator().Validate(token);

        result.IsValid.Should().BeTrue();
        result.Principal.Should().NotBeNull();
        result.Principal!.FindFirstValue(NeaslatorHubClaims.UserId).Should().Be(userId.ToString());
        result.Principal.FindFirstValue(NeaslatorHubClaims.TenantId).Should().Be(tenantId.ToString());
        result.Principal.FindFirstValue(NeaslatorHubClaims.OrgRole).Should().Be("owner");
        result.Principal.FindFirstValue(NeaslatorHubClaims.AccessSnapshot).Should().Be($"{tenantId}:{userId}:3.0");
        result.Principal.FindFirstValue(NeaslatorHubClaims.AccountRole).Should().Be("platform_admin");
        result.Principal.HasClaim(c => c.Type == NeaslatorHubClaims.VenueScopeNarrowed).Should().BeTrue();
        result.Principal.FindFirstValue(NeaslatorHubClaims.VenueScopeEntry).Should().Be($"Venue:{venueId}");
    }

    [Fact]
    public void Validate_ExpiredToken_ViaFakeTimeProvider_IsRejected()
    {
        FakeTimeProvider clock = new(BaseTime);
        HubTokenValidator validator = CreateValidator(clock);
        string token = MintJwt(SigningKey, ValidPayload(Ulid.NewUlid(), Ulid.NewUlid(), BaseTime.AddSeconds(30)));

        validator.Validate(token).IsValid.Should().BeTrue();

        clock.Advance(TimeSpan.FromSeconds(30));

        HubTokenValidationResult expired = validator.Validate(token);
        expired.IsValid.Should().BeFalse();
        expired.Error.Should().Contain("expired");
    }

    [Fact]
    public void Validate_NotBeforeInFuture_IsRejected()
    {
        Dictionary<string, object?> payload = ValidPayload(Ulid.NewUlid(), Ulid.NewUlid(), BaseTime.AddMinutes(10));
        payload["nbf"] = BaseTime.AddMinutes(2).ToUnixTimeSeconds();
        string token = MintJwt(SigningKey, payload);

        HubTokenValidationResult result = CreateValidator().Validate(token);

        result.IsValid.Should().BeFalse();
        result.Error.Should().Contain("not yet valid");
    }

    [Fact]
    public void Validate_ForgedSignature_IsRejected()
    {
        string token = MintJwt("wrong-signing-key-with-at-least-32-bytes!", ValidPayload(Ulid.NewUlid(), Ulid.NewUlid(), BaseTime.AddMinutes(5)));

        HubTokenValidationResult result = CreateValidator().Validate(token);

        result.IsValid.Should().BeFalse();
        result.Error.Should().Contain("signature");
    }

    [Fact]
    public void Validate_AlgNoneToken_IsRejected()
    {
        string token = MintJwt(SigningKey, ValidPayload(Ulid.NewUlid(), Ulid.NewUlid(), BaseTime.AddMinutes(5)), alg: "none");

        HubTokenValidationResult result = CreateValidator().Validate(token);

        result.IsValid.Should().BeFalse();
        result.Error.Should().Contain("algorithm");
    }

    [Fact]
    public void Validate_TamperedPayload_IsRejected()
    {
        Ulid userA = Ulid.NewUlid();
        Ulid tenantA = Ulid.NewUlid();
        Ulid tenantB = Ulid.NewUlid();
        string token = MintJwt(SigningKey, ValidPayload(userA, tenantA, BaseTime.AddMinutes(5)));
        string[] parts = token.Split('.');

        Dictionary<string, object?> forgedPayload = ValidPayload(userA, tenantB, BaseTime.AddMinutes(5));
        string tampered = $"{parts[0]}.{Base64Url(JsonSerializer.SerializeToUtf8Bytes(forgedPayload))}.{parts[2]}";

        HubTokenValidationResult result = CreateValidator().Validate(tampered);

        result.IsValid.Should().BeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not.a.jwt.with.four.parts")]
    [InlineData("only-one-part")]
    [InlineData("invalid!base64.invalid!base64.invalid!base64")]
    public void Validate_MalformedTokens_AreRejected(string? token)
    {
        CreateValidator().Validate(token).IsValid.Should().BeFalse();
    }

    [Fact]
    public void Validate_MissingSigningKey_FailsClosed()
    {
        string token = MintJwt(SigningKey, ValidPayload(Ulid.NewUlid(), Ulid.NewUlid(), BaseTime.AddMinutes(5)));

        CreateValidator(signingKey: null).Validate(token).IsValid.Should().BeFalse();
        CreateValidator(signingKey: "too-short").Validate(token).IsValid.Should().BeFalse();
    }

    [Fact]
    public void Validate_WrongIssuerOrAudienceOrSubject_IsRejected()
    {
        Dictionary<string, object?> badIssuer = ValidPayload(Ulid.NewUlid(), Ulid.NewUlid(), BaseTime.AddMinutes(5));
        badIssuer["iss"] = "evil-issuer";
        CreateValidator().Validate(MintJwt(SigningKey, badIssuer)).IsValid.Should().BeFalse();

        Dictionary<string, object?> badAud = ValidPayload(Ulid.NewUlid(), Ulid.NewUlid(), BaseTime.AddMinutes(5));
        badAud["aud"] = "other-service";
        CreateValidator().Validate(MintJwt(SigningKey, badAud)).IsValid.Should().BeFalse();

        Dictionary<string, object?> badSub = ValidPayload(Ulid.NewUlid(), Ulid.NewUlid(), BaseTime.AddMinutes(5));
        badSub["sub"] = "not-a-ulid";
        CreateValidator().Validate(MintJwt(SigningKey, badSub)).IsValid.Should().BeFalse();

        Dictionary<string, object?> missingExp = ValidPayload(Ulid.NewUlid(), Ulid.NewUlid(), BaseTime.AddMinutes(5));
        missingExp.Remove("exp");
        CreateValidator().Validate(MintJwt(SigningKey, missingExp)).IsValid.Should().BeFalse();
    }

    [Fact]
    public void Validate_ArrayAudienceAndDirectSnapshotAndDoubleExp_Succeeds()
    {
        Ulid userId = Ulid.NewUlid();
        Ulid tenantId = Ulid.NewUlid();
        Dictionary<string, object?> payload = ValidPayload(userId, tenantId, BaseTime.AddMinutes(5));
        payload["aud"] = new[] { "other-service", "neavents-services" };
        payload["exp"] = (double)BaseTime.AddMinutes(5).ToUnixTimeSeconds();
        payload["nbf"] = BaseTime.AddMinutes(-1).ToUnixTimeSeconds();
        payload["access_snapshot"] = $"{tenantId}:{userId}:5.0";

        HubTokenValidationResult result = CreateValidator().Validate(MintJwt(SigningKey, payload));

        result.IsValid.Should().BeTrue();
        result.Principal!.FindFirstValue(NeaslatorHubClaims.AccessSnapshot).Should().Be($"{tenantId}:{userId}:5.0");
    }

    [Fact]
    public void Validate_InvalidHeaderAndPayloadVariants_AreRejected()
    {
        HubTokenValidator validator = CreateValidator();

        // Wrong typ in header
        string badTyp = MintJwt(SigningKey, ValidPayload(Ulid.NewUlid(), Ulid.NewUlid(), BaseTime.AddMinutes(5)), typ: "at+jwt");
        validator.Validate(badTyp).IsValid.Should().BeFalse();

        // Non-object JSON header & invalid JSON header
        string nonObjHeader = SignRaw(Base64Url(Encoding.UTF8.GetBytes("[]")), Base64Url(Encoding.UTF8.GetBytes("{}")));
        validator.Validate(nonObjHeader).IsValid.Should().BeFalse();

        string invalidJsonHeader = SignRaw(Base64Url(Encoding.UTF8.GetBytes("{bad")), Base64Url(Encoding.UTF8.GetBytes("{}")));
        validator.Validate(invalidJsonHeader).IsValid.Should().BeFalse();

        // Base64Url length mod 4 == 1
        validator.Validate("a.b.c").IsValid.Should().BeFalse();

        // Non-object payload & invalid JSON payload
        string validHeader = Base64Url(Encoding.UTF8.GetBytes("{\"alg\":\"HS256\"}"));
        validator.Validate(SignRaw(validHeader, Base64Url(Encoding.UTF8.GetBytes("[1,2]")))).IsValid.Should().BeFalse();
        validator.Validate(SignRaw(validHeader, Base64Url(Encoding.UTF8.GetBytes("{bad")))).IsValid.Should().BeFalse();

        // Invalid nbf
        Dictionary<string, object?> badNbf = ValidPayload(Ulid.NewUlid(), Ulid.NewUlid(), BaseTime.AddMinutes(5));
        badNbf["nbf"] = "not-a-number";
        validator.Validate(MintJwt(SigningKey, badNbf)).IsValid.Should().BeFalse();

        // Array audience without expected audience
        Dictionary<string, object?> wrongAudArray = ValidPayload(Ulid.NewUlid(), Ulid.NewUlid(), BaseTime.AddMinutes(5));
        wrongAudArray["aud"] = new[] { "other" };
        validator.Validate(MintJwt(SigningKey, wrongAudArray)).IsValid.Should().BeFalse();

        // Missing aud
        Dictionary<string, object?> missingAud = ValidPayload(Ulid.NewUlid(), Ulid.NewUlid(), BaseTime.AddMinutes(5));
        missingAud.Remove("aud");
        validator.Validate(MintJwt(SigningKey, missingAud)).IsValid.Should().BeFalse();

        // Malformed org_id
        Dictionary<string, object?> badOrg = ValidPayload(Ulid.NewUlid(), Ulid.NewUlid(), BaseTime.AddMinutes(5));
        badOrg["org_id"] = "bad-ulid";
        validator.Validate(MintJwt(SigningKey, badOrg)).IsValid.Should().BeFalse();

        // Missing sub
        Dictionary<string, object?> missingSub = ValidPayload(Ulid.NewUlid(), Ulid.NewUlid(), BaseTime.AddMinutes(5));
        missingSub.Remove("sub");
        validator.Validate(MintJwt(SigningKey, missingSub)).IsValid.Should().BeFalse();
    }

    private static string SignRaw(string headerPart, string payloadPart)
    {
        byte[] sig = HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(SigningKey),
            Encoding.UTF8.GetBytes($"{headerPart}.{payloadPart}"));
        return $"{headerPart}.{payloadPart}.{Base64Url(sig)}";
    }
}
