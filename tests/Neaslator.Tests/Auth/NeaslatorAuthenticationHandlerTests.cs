using System.Security.Claims;
using System.Text.Encodings.Web;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Neaslator.Infrastructure.Auth;
using NSubstitute;

namespace Neaslator.Tests.Auth;

public sealed class NeaslatorAuthenticationHandlerTests
{
    private const string InternalKey = "test-internal-key-secret";
    private const string SigningKey = "test-signing-key-with-at-least-32-bytes!";
    private static readonly DateTimeOffset Now = new(2026, 11, 22, 12, 0, 0, TimeSpan.Zero);

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static async Task<AuthenticateResult> AuthenticateAsync(DefaultHttpContext context, bool includeKeys = true)
    {
        Dictionary<string, string?> settings = includeKeys
            ? new()
            {
                ["MenuService:InternalApiKey"] = InternalKey,
                ["TokenExchange:SigningKey"] = SigningKey,
            }
            : new();

        IConfiguration config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        HubTokenValidator validator = new(config, new FixedTimeProvider(Now));

        IOptionsMonitor<AuthenticationSchemeOptions> options = Substitute.For<IOptionsMonitor<AuthenticationSchemeOptions>>();
        options.Get(Arg.Any<string>()).Returns(new AuthenticationSchemeOptions());

        NeaslatorAuthenticationHandler handler = new(
            options,
            NullLoggerFactory.Instance,
            UrlEncoder.Default,
            config,
            validator);

        await handler.InitializeAsync(
            new AuthenticationScheme(NeaslatorAuthenticationDefaults.SchemeName, null, typeof(NeaslatorAuthenticationHandler)),
            context);

        return await handler.AuthenticateAsync();
    }

    [Fact]
    public async Task GatewayForwarding_ValidHeaders_SucceedsWithExpectedClaims()
    {
        Ulid userId = Ulid.NewUlid();
        Ulid tenantId = Ulid.NewUlid();
        Ulid venueId = Ulid.NewUlid();
        DefaultHttpContext ctx = new();
        ctx.Request.Headers["X-Internal-Key"] = InternalKey;
        ctx.Request.Headers["X-User-Id"] = userId.ToString();
        ctx.Request.Headers["X-Tenant-Id"] = tenantId.ToString();
        ctx.Request.Headers["X-Org-Role"] = "owner";
        ctx.Request.Headers["X-Access-Snapshot"] = $"{tenantId}:{userId}:1.0";
        ctx.Request.Headers["X-Venue-Scope"] = $"Venue:{venueId}";

        AuthenticateResult result = await AuthenticateAsync(ctx);

        result.Succeeded.Should().BeTrue();
        ClaimsPrincipal principal = result.Principal!;
        principal.FindFirstValue(NeaslatorHubClaims.UserId).Should().Be(userId.ToString());
        principal.FindFirstValue(NeaslatorHubClaims.TenantId).Should().Be(tenantId.ToString());
        principal.FindFirstValue(NeaslatorHubClaims.AccessSnapshot).Should().Be($"{tenantId}:{userId}:1.0");
        principal.FindFirstValue(NeaslatorHubClaims.VenueScopeEntry).Should().Be($"Venue:{venueId}");
        principal.FindFirstValue(NeaslatorHubClaims.AuthMode).Should().Be("gateway");
    }

    [Fact]
    public async Task GatewayForwarding_ServiceCallWithoutUserId_ReturnsNoResult()
    {
        DefaultHttpContext ctx = new();
        ctx.Request.Headers["X-Internal-Key"] = InternalKey;

        AuthenticateResult result = await AuthenticateAsync(ctx);

        result.None.Should().BeTrue();
        result.Succeeded.Should().BeFalse();
    }

    [Fact]
    public async Task GatewayForwarding_SpoofedHeadersWithoutInternalKey_ReturnsNoResult()
    {
        DefaultHttpContext ctx = new();
        ctx.Request.Headers["X-User-Id"] = Ulid.NewUlid().ToString();
        ctx.Request.Headers["X-Tenant-Id"] = Ulid.NewUlid().ToString();

        AuthenticateResult result = await AuthenticateAsync(ctx);

        result.None.Should().BeTrue();
        result.Succeeded.Should().BeFalse();
    }

    [Fact]
    public async Task GatewayForwarding_WrongOrDuplicateInternalKey_Fails()
    {
        DefaultHttpContext wrong = new();
        wrong.Request.Headers["X-Internal-Key"] = "wrong";
        wrong.Request.Headers["X-User-Id"] = Ulid.NewUlid().ToString();
        (await AuthenticateAsync(wrong)).Failure.Should().NotBeNull();

        DefaultHttpContext duplicate = new();
        duplicate.Request.Headers.Append("X-Internal-Key", InternalKey);
        duplicate.Request.Headers.Append("X-Internal-Key", InternalKey);
        duplicate.Request.Headers["X-User-Id"] = Ulid.NewUlid().ToString();
        (await AuthenticateAsync(duplicate)).Failure.Should().NotBeNull();
    }

    [Fact]
    public async Task BearerToken_ValidJwt_Succeeds()
    {
        Ulid userId = Ulid.NewUlid();
        Ulid tenantId = Ulid.NewUlid();
        string token = HubTokenValidatorTests.MintJwt(SigningKey, new()
        {
            ["sub"] = userId.ToString(),
            ["org_id"] = tenantId.ToString(),
            ["iss"] = "neavents-identity",
            ["aud"] = "neavents-services",
            ["exp"] = Now.AddMinutes(5).ToUnixTimeSeconds(),
        });

        DefaultHttpContext ctx = new();
        ctx.Request.Headers.Authorization = $"Bearer {token}";

        AuthenticateResult result = await AuthenticateAsync(ctx);

        result.Succeeded.Should().BeTrue();
        ClaimsPrincipal principal = result.Principal!;
        principal.FindFirstValue(NeaslatorHubClaims.UserId).Should().Be(userId.ToString());
        principal.FindFirstValue(NeaslatorHubClaims.TenantId).Should().Be(tenantId.ToString());
    }

    [Theory]
    [InlineData("access_token")]
    [InlineData("hub_token")]
    public async Task QueryToken_OnHubPath_ValidJwt_Succeeds(string paramName)
    {
        Ulid userId = Ulid.NewUlid();
        Ulid tenantId = Ulid.NewUlid();
        string token = HubTokenValidatorTests.MintJwt(SigningKey, new()
        {
            ["sub"] = userId.ToString(),
            ["org_id"] = tenantId.ToString(),
            ["iss"] = "neavents-identity",
            ["aud"] = "neavents-services",
            ["exp"] = Now.AddMinutes(5).ToUnixTimeSeconds(),
        });

        DefaultHttpContext ctx = new();
        ctx.Request.Path = "/hubs/translation";
        ctx.Request.QueryString = new QueryString($"?{paramName}={Uri.EscapeDataString(token)}");

        AuthenticateResult result = await AuthenticateAsync(ctx);

        result.Succeeded.Should().BeTrue();
        result.Principal!.FindFirstValue(NeaslatorHubClaims.TenantId).Should().Be(tenantId.ToString());
    }

    [Fact]
    public async Task QueryToken_OnNonHubPath_IsIgnored()
    {
        string token = HubTokenValidatorTests.MintJwt(SigningKey, new()
        {
            ["sub"] = Ulid.NewUlid().ToString(),
            ["org_id"] = Ulid.NewUlid().ToString(),
            ["iss"] = "neavents-identity",
            ["aud"] = "neavents-services",
            ["exp"] = Now.AddMinutes(5).ToUnixTimeSeconds(),
        });

        DefaultHttpContext ctx = new();
        ctx.Request.Path = "/translate/v1/languages";
        ctx.Request.QueryString = new QueryString($"?access_token={Uri.EscapeDataString(token)}");

        AuthenticateResult result = await AuthenticateAsync(ctx);

        result.None.Should().BeTrue();
        result.Succeeded.Should().BeFalse();
    }

    [Fact]
    public async Task GatewayForwarding_MissingSecretOrMalformedHeaders_Fails()
    {
        DefaultHttpContext noSecret = new();
        noSecret.Request.Headers["X-Internal-Key"] = InternalKey;
        noSecret.Request.Headers["X-User-Id"] = Ulid.NewUlid().ToString();
        (await AuthenticateAsync(noSecret, includeKeys: false)).Failure.Should().NotBeNull();

        DefaultHttpContext badUser = new();
        badUser.Request.Headers["X-Internal-Key"] = InternalKey;
        badUser.Request.Headers["X-User-Id"] = "not-a-ulid";
        (await AuthenticateAsync(badUser)).Failure.Should().NotBeNull();

        DefaultHttpContext badTenant = new();
        badTenant.Request.Headers["X-Internal-Key"] = InternalKey;
        badTenant.Request.Headers["X-User-Id"] = Ulid.NewUlid().ToString();
        badTenant.Request.Headers["X-Tenant-Id"] = "not-a-ulid";
        (await AuthenticateAsync(badTenant)).Failure.Should().NotBeNull();

        DefaultHttpContext dupRole = new();
        dupRole.Request.Headers["X-Internal-Key"] = InternalKey;
        dupRole.Request.Headers["X-User-Id"] = Ulid.NewUlid().ToString();
        dupRole.Request.Headers.Append("X-Org-Role", "owner");
        dupRole.Request.Headers.Append("X-Org-Role", "member");
        (await AuthenticateAsync(dupRole)).Failure.Should().NotBeNull();

        DefaultHttpContext ctrlChar = new();
        ctrlChar.Request.Headers["X-Internal-Key"] = InternalKey;
        ctrlChar.Request.Headers["X-User-Id"] = Ulid.NewUlid().ToString();
        ctrlChar.Request.Headers["X-Org-Role"] = "owner\n";
        (await AuthenticateAsync(ctrlChar)).Failure.Should().NotBeNull();
    }

    [Fact]
    public async Task GatewayForwarding_PlatformAdminAndPermissions_AreMapped()
    {
        DefaultHttpContext ctx = new();
        ctx.Request.Headers["X-Internal-Key"] = InternalKey;
        ctx.Request.Headers["X-User-Id"] = Ulid.NewUlid().ToString();
        ctx.Request.Headers["X-Account-Role"] = "platform_admin";
        ctx.Request.Headers["X-User-Permissions"] = "menu.read, menu.edit";

        AuthenticateResult result = await AuthenticateAsync(ctx);

        result.Succeeded.Should().BeTrue();
        ClaimsPrincipal principal = result.Principal!;
        principal.FindFirstValue(NeaslatorHubClaims.AccountRole).Should().Be("platform_admin");
        principal.FindAll(NeaslatorHubClaims.UserPermission).Select(c => c.Value).Should().BeEquivalentTo(["menu.read", "menu.edit"]);
    }

    [Fact]
    public async Task BearerAndQueryTokens_MalformedOrConflictingOrInvalid_Fail()
    {
        DefaultHttpContext dupAuth = new();
        dupAuth.Request.Headers.Append("Authorization", "Bearer a");
        dupAuth.Request.Headers.Append("Authorization", "Bearer b");
        (await AuthenticateAsync(dupAuth)).Failure.Should().NotBeNull();

        DefaultHttpContext nonBearer = new();
        nonBearer.Request.Headers.Authorization = "Basic abc";
        (await AuthenticateAsync(nonBearer)).Failure.Should().NotBeNull();

        DefaultHttpContext emptyBearer = new();
        emptyBearer.Request.Headers.Authorization = "Bearer   ";
        (await AuthenticateAsync(emptyBearer)).Failure.Should().NotBeNull();

        DefaultHttpContext dupQuery = new();
        dupQuery.Request.Path = "/hubs/translation";
        dupQuery.Request.QueryString = new QueryString("?access_token=a&access_token=b");
        (await AuthenticateAsync(dupQuery)).Failure.Should().NotBeNull();

        DefaultHttpContext conflictQuery = new();
        conflictQuery.Request.Path = "/hubs/translation";
        conflictQuery.Request.QueryString = new QueryString("?access_token=a&hub_token=b");
        (await AuthenticateAsync(conflictQuery)).Failure.Should().NotBeNull();

        DefaultHttpContext emptyQuery = new();
        emptyQuery.Request.Path = "/hubs/translation";
        emptyQuery.Request.QueryString = new QueryString("?hub_token=%20");
        (await AuthenticateAsync(emptyQuery)).Failure.Should().NotBeNull();

        DefaultHttpContext invalidJwt = new();
        invalidJwt.Request.Path = "/hubs/translation";
        invalidJwt.Request.QueryString = new QueryString("?hub_token=bad.token.here");
        (await AuthenticateAsync(invalidJwt)).Failure.Should().NotBeNull();
    }
}
