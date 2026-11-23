using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Neaslator.Domain.Entities;
using Neaslator.Infrastructure.Access;
using Neaslator.Infrastructure.Auth;
using Neaslator.Infrastructure.Notifications;
using Neaslator.Persistence;
using NSubstitute;
using StackExchange.Redis;

namespace Neaslator.Tests.Hardening.Pillar1;

/// <summary>
/// Exhaustive security matrix for <see cref="HubTokenValidator"/>, <see cref="NeaslatorAuthenticationHandler"/>,
/// <see cref="TranslationGroupAuthorizer"/>, and <see cref="TranslationHub"/>.
/// </summary>
public sealed class SignalRHubSecurityAndAuthorizerMatrixTests : IDisposable
{
    private const string SigningKey = "p1-hub-signing-key-with-at-least-32-bytes!!";
    private const string InternalKey = "p1-internal-gateway-secret";
    private static readonly DateTimeOffset BaseNow = new(2026, 11, 23, 12, 0, 0, TimeSpan.Zero);

    private readonly NeaslatorDbContext _db;

    public SignalRHubSecurityAndAuthorizerMatrixTests()
    {
        _db = new NeaslatorDbContext(new DbContextOptionsBuilder<NeaslatorDbContext>()
            .UseInMemoryDatabase($"p1-hub-{Guid.NewGuid():N}")
            .Options);
    }

    public void Dispose() => _db.Dispose();

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string SignJwt(Dictionary<string, object?> header, Dictionary<string, object?> payload, string key = SigningKey)
    {
        string h = Base64Url(JsonSerializer.SerializeToUtf8Bytes(header));
        string p = Base64Url(JsonSerializer.SerializeToUtf8Bytes(payload));
        byte[] sig = HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes($"{h}.{p}"));
        return $"{h}.{p}.{Base64Url(sig)}";
    }

    private static Dictionary<string, object?> ValidClaims(Ulid userId, Ulid tenantId, DateTimeOffset exp) => new()
    {
        ["sub"] = userId.ToString(),
        ["org_id"] = tenantId.ToString(),
        ["org_role"] = "owner",
        ["iss"] = "neavents-identity",
        ["aud"] = "neavents-services",
        ["exp"] = exp.ToUnixTimeSeconds()
    };

    private static HubTokenValidator CreateValidator(FakeTimeProvider? clock = null, string? keyConfigPath = "TokenExchange:SigningKey", string? signingKey = SigningKey)
    {
        Dictionary<string, string?> cfg = [];
        if (keyConfigPath is not null && signingKey is not null)
            cfg[keyConfigPath] = signingKey;
        return new HubTokenValidator(new ConfigurationBuilder().AddInMemoryCollection(cfg).Build(), clock ?? new FakeTimeProvider(BaseNow));
    }

    [Theory]
    [InlineData("TokenExchange:SigningKey")]
    [InlineData("HubAuth:SigningKey")]
    public void HubTokenValidator_AcceptsPrimaryAndFallbackSigningKeyConfigs(string configPath)
    {
        HubTokenValidator validator = CreateValidator(keyConfigPath: configPath);
        string jwt = SignJwt(
            new() { ["alg"] = "HS256", ["typ"] = "JWT" },
            ValidClaims(Ulid.NewUlid(), Ulid.NewUlid(), BaseNow.AddMinutes(5)));

        HubTokenValidationResult res = validator.Validate(jwt);
        res.IsValid.Should().BeTrue();
        res.Principal!.FindFirstValue(NeaslatorHubClaims.AuthMode).Should().Be("jwt");
    }

    [Theory]
    [InlineData("none")]
    [InlineData("RS256")]
    [InlineData("HS512")]
    [InlineData("hs256")]
    [InlineData("HS384")]
    [InlineData("")]
    public void HubTokenValidator_RejectsUnsupportedAlgorithm(string alg)
    {
        string jwt = SignJwt(
            new() { ["alg"] = alg, ["typ"] = "JWT" },
            ValidClaims(Ulid.NewUlid(), Ulid.NewUlid(), BaseNow.AddMinutes(5)));

        HubTokenValidationResult res = CreateValidator().Validate(jwt);
        res.IsValid.Should().BeFalse();
        res.Error.Should().Contain("algorithm");
    }

    [Theory]
    [InlineData("at+jwt", false)]
    [InlineData("JWE", false)]
    [InlineData("JWT", true)]
    [InlineData("jwt", true)]
    [InlineData(null, true)]
    public void HubTokenValidator_ValidatesTypHeader(string? typ, bool expectedValid)
    {
        Dictionary<string, object?> header = new() { ["alg"] = "HS256" };
        if (typ is not null) header["typ"] = typ;

        string jwt = SignJwt(header, ValidClaims(Ulid.NewUlid(), Ulid.NewUlid(), BaseNow.AddMinutes(5)));
        CreateValidator().Validate(jwt).IsValid.Should().Be(expectedValid);
    }

    [Theory]
    [InlineData(-60, false)]
    [InlineData(-1, false)]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(300, true)]
    public void HubTokenValidator_ExpirationBoundary_CheckedAgainstTimeProvider(int offsetSeconds, bool expectedValid)
    {
        string jwt = SignJwt(
            new() { ["alg"] = "HS256", ["typ"] = "JWT" },
            ValidClaims(Ulid.NewUlid(), Ulid.NewUlid(), BaseNow.AddSeconds(offsetSeconds)));

        CreateValidator().Validate(jwt).IsValid.Should().Be(expectedValid);
    }

    [Theory]
    [InlineData(-10, true)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(60, false)]
    public void HubTokenValidator_NotBeforeBoundary_CheckedAgainstTimeProvider(int nbfOffsetSeconds, bool expectedValid)
    {
        Dictionary<string, object?> claims = ValidClaims(Ulid.NewUlid(), Ulid.NewUlid(), BaseNow.AddMinutes(10));
        claims["nbf"] = BaseNow.AddSeconds(nbfOffsetSeconds).ToUnixTimeSeconds();

        string jwt = SignJwt(new() { ["alg"] = "HS256" }, claims);
        CreateValidator().Validate(jwt).IsValid.Should().Be(expectedValid);
    }

    [Theory]
    [InlineData("tenant_id", true)]
    [InlineData("org_id", true)]
    public void HubTokenValidator_SupportsOrgIdAndTenantIdAndRejectsEmptyOrMalformed(string claimName, bool valid)
    {
        Ulid tid = Ulid.NewUlid();
        Dictionary<string, object?> claims = ValidClaims(Ulid.NewUlid(), tid, BaseNow.AddMinutes(5));
        claims.Remove("org_id");
        claims[claimName] = tid.ToString();

        HubTokenValidationResult res = CreateValidator().Validate(SignJwt(new() { ["alg"] = "HS256" }, claims));
        res.IsValid.Should().Be(valid);
        res.Principal!.FindFirstValue(NeaslatorHubClaims.TenantId).Should().Be(tid.ToString());

        // Ulid.Empty rejected
        claims[claimName] = Ulid.Empty.ToString();
        CreateValidator().Validate(SignJwt(new() { ["alg"] = "HS256" }, claims)).IsValid.Should().BeFalse();

        // Non-ULID rejected
        claims[claimName] = "not-ulid";
        CreateValidator().Validate(SignJwt(new() { ["alg"] = "HS256" }, claims)).IsValid.Should().BeFalse();
    }

    [Theory]
    [InlineData("delegated_scope")]
    [InlineData("venue_scope")]
    public void HubTokenValidator_ParsesVenueScopeClaims_AndRejectsOversizedToken(string scopeKey)
    {
        Ulid v1 = Ulid.NewUlid();
        Ulid v2 = Ulid.NewUlid();
        Dictionary<string, object?> claims = ValidClaims(Ulid.NewUlid(), Ulid.NewUlid(), BaseNow.AddMinutes(5));
        claims[scopeKey] = $"Venue:{v1}, Venue:{v2}";

        HubTokenValidationResult res = CreateValidator().Validate(SignJwt(new() { ["alg"] = "HS256" }, claims));
        res.IsValid.Should().BeTrue();
        res.Principal!.FindAll(NeaslatorHubClaims.VenueScopeEntry).Select(c => c.Value)
            .Should().BeEquivalentTo([$"Venue:{v1}", $"Venue:{v2}"]);

        // > 8192 length token rejected immediately before crypto work
        CreateValidator().Validate(new string('a', 8193) + ".bb.cc").IsValid.Should().BeFalse();
    }

    [Theory]
    [InlineData("X-User-Id")]
    [InlineData("X-Tenant-Id")]
    [InlineData("X-Org-Role")]
    [InlineData("X-Account-Role")]
    [InlineData("X-Access-Snapshot")]
    [InlineData("X-Venue-Scope")]
    [InlineData("X-User-Permissions")]
    public async Task AuthHandler_RejectsDuplicateOrControlCharInAnyGatewayHeader(string headerName)
    {
        // Duplicate header
        DefaultHttpContext dupCtx = CreateGatewayContext(Ulid.NewUlid(), Ulid.NewUlid());
        dupCtx.Request.Headers.Append(headerName, "second-value");
        (await AuthenticateAsync(dupCtx)).Failure.Should().NotBeNull();

        // Control char (\r) in header
        DefaultHttpContext ctrlCtx = CreateGatewayContext(Ulid.NewUlid(), Ulid.NewUlid());
        ctrlCtx.Request.Headers[headerName] = $"{Ulid.NewUlid()}\r";
        (await AuthenticateAsync(ctrlCtx)).Failure.Should().NotBeNull();
    }

    [Theory]
    [InlineData("/hubs/translation", "?access_token=", true)]
    [InlineData("/hubs/translation", "?hub_token=", true)]
    [InlineData("/hubs/translation/negotiate", "?access_token=", true)]
    [InlineData("/translate/v1/languages", "?access_token=", false)]
    [InlineData("/translate/v1/admin/jobs", "?hub_token=", false)]
    public async Task AuthHandler_QueryTokenOnlyHonoredOnHubPaths(string path, string queryPrefix, bool expectedSuccess)
    {
        string jwt = SignJwt(
            new() { ["alg"] = "HS256" },
            ValidClaims(Ulid.NewUlid(), Ulid.NewUlid(), BaseNow.AddMinutes(5)));
        DefaultHttpContext ctx = new();
        ctx.Request.Path = path;
        ctx.Request.QueryString = new QueryString($"{queryPrefix}{Uri.EscapeDataString(jwt)}");

        AuthenticateResult res = await AuthenticateAsync(ctx);
        res.Succeeded.Should().Be(expectedSuccess);
    }

    [Theory]
    [InlineData("Basic dXNlcjpwYXNz")]
    [InlineData("Digest abc")]
    [InlineData("Bearer")]
    [InlineData("Bearer   ")]
    public async Task AuthHandler_RejectsMalformedAuthorizationHeader(string authHeader)
    {
        DefaultHttpContext ctx = new();
        ctx.Request.Headers.Authorization = authHeader;
        (await AuthenticateAsync(ctx)).Failure.Should().NotBeNull();
    }

    [Fact]
    public async Task AuthHandler_SameTokenInBothAccessTokenAndHubTokenQueryParams_Succeeds()
    {
        string jwt = SignJwt(
            new() { ["alg"] = "HS256" },
            ValidClaims(Ulid.NewUlid(), Ulid.NewUlid(), BaseNow.AddMinutes(5)));
        DefaultHttpContext ctx = new();
        ctx.Request.Path = "/hubs/translation";
        ctx.Request.QueryString = new QueryString($"?access_token={Uri.EscapeDataString(jwt)}&hub_token={Uri.EscapeDataString(jwt)}");

        (await AuthenticateAsync(ctx)).Succeeded.Should().BeTrue();
    }

    [Fact]
    public async Task TranslationHub_JoinVenueAndMenuGroup_DelegatesAuthorizationAndAddsGroupOnSuccess()
    {
        Ulid userId = Ulid.NewUlid();
        Ulid tenantId = Ulid.NewUlid();
        Ulid venueId = Ulid.NewUlid();
        Ulid menuId = Ulid.NewUlid();
        Ulid otherMenu = Ulid.NewUlid();

        _db.MenuPublishSnapshots.Add(new MenuPublishSnapshot
        {
            MenuId = menuId,
            OwnerId = venueId,
            TenantId = tenantId,
            SnapshotJson = "{}",
            PublishedAt = BaseNow
        });
        await _db.SaveChangesAsync();

        IConnectionMultiplexer garnet = Substitute.For<IConnectionMultiplexer>();
        IDatabase redis = Substitute.For<IDatabase>();
        garnet.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(redis);
        redis.StringGetAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>()).Returns(RedisValue.Null);

        IIdentityVenueClient identity = Substitute.For<IIdentityVenueClient>();
        identity.GetVenueOwnerAsync(venueId, Arg.Any<CancellationToken>())
            .Returns(new VenueLookupResult(VenueLookupOutcome.Found, tenantId));

        TranslationGroupAuthorizer authorizer = new(
            new AccessSnapshotClient(garnet: null),
            garnet,
            _db,
            identity,
            NullLogger<TranslationGroupAuthorizer>.Instance);

        IGroupManager groups = Substitute.For<IGroupManager>();
        HubCallerContext hubCtx = Substitute.For<HubCallerContext>();
        hubCtx.ConnectionId.Returns("conn-1");
        hubCtx.ConnectionAborted.Returns(CancellationToken.None);
        hubCtx.User.Returns(new ClaimsPrincipal(new ClaimsIdentity(
        [
            new(NeaslatorHubClaims.UserId, userId.ToString()),
            new(NeaslatorHubClaims.TenantId, tenantId.ToString()),
        ], NeaslatorAuthenticationDefaults.SchemeName)));

        TranslationHub hub = new(authorizer) { Context = hubCtx, Groups = groups };

        await hub.JoinVenueGroup(venueId);
        await groups.Received(1).AddToGroupAsync("conn-1", $"venue:{venueId}", CancellationToken.None);

        await hub.JoinMenuGroup(menuId);
        await groups.Received(1).AddToGroupAsync("conn-1", $"menu:{menuId}", CancellationToken.None);

        await Assert.ThrowsAsync<HubException>(() => hub.JoinMenuGroup(otherMenu));
        await groups.DidNotReceive().AddToGroupAsync("conn-1", $"menu:{otherMenu}", Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("Venue:01ARZ3NDEKTSV4RRFFQ69G5FAV", true)]
    public void NeaslatorHubClaims_ParseVenueScope_ProducesNarrowedFlagOnlyWhenNonEmpty(string? raw, bool expectClaims)
    {
        List<Claim> claims = NeaslatorHubClaims.ParseVenueScope(raw).ToList();
        if (expectClaims)
        {
            claims.Should().Contain(c => c.Type == NeaslatorHubClaims.VenueScopeNarrowed);
            claims.Should().Contain(c => c.Type == NeaslatorHubClaims.VenueScopeEntry);
        }
        else
        {
            claims.Should().BeEmpty();
        }
    }

    private static DefaultHttpContext CreateGatewayContext(Ulid userId, Ulid tenantId)
    {
        DefaultHttpContext ctx = new();
        ctx.Request.Headers["X-Internal-Key"] = InternalKey;
        ctx.Request.Headers["X-User-Id"] = userId.ToString();
        ctx.Request.Headers["X-Tenant-Id"] = tenantId.ToString();
        ctx.Request.Headers["X-Org-Role"] = "owner";
        ctx.Request.Headers["X-Account-Role"] = "member";
        ctx.Request.Headers["X-Access-Snapshot"] = $"{tenantId}:{userId}:1.0";
        ctx.Request.Headers["X-Venue-Scope"] = $"Venue:{Ulid.NewUlid()}";
        ctx.Request.Headers["X-User-Permissions"] = "menu.read";
        return ctx;
    }

    private static async Task<AuthenticateResult> AuthenticateAsync(DefaultHttpContext ctx)
    {
        IConfiguration cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["MenuService:InternalApiKey"] = InternalKey,
            ["TokenExchange:SigningKey"] = SigningKey,
        }).Build();

        HubTokenValidator validator = new(cfg, new FakeTimeProvider(BaseNow));
        IOptionsMonitor<AuthenticationSchemeOptions> opts = Substitute.For<IOptionsMonitor<AuthenticationSchemeOptions>>();
        opts.Get(Arg.Any<string>()).Returns(new AuthenticationSchemeOptions());

        NeaslatorAuthenticationHandler handler = new(opts, NullLoggerFactory.Instance, UrlEncoder.Default, cfg, validator);
        await handler.InitializeAsync(
            new AuthenticationScheme(NeaslatorAuthenticationDefaults.SchemeName, null, typeof(NeaslatorAuthenticationHandler)),
            ctx);
        return await handler.AuthenticateAsync();
    }
}
