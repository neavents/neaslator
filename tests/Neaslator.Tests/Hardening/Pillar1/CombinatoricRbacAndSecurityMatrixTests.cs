using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using MassTransit;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Neaslator.Domain.Entities;
using Neaslator.Domain.Enums;
using Neaslator.Features.Admin;
using Neaslator.Features.OnDemandTranslation;
using Neaslator.Features.QualityUpgrade;
using Neaslator.Features.RetryFailedTranslations;
using Neaslator.Features.TranslateMenu;
using Neaslator.Features.TranslationMemoryStats;
using Neaslator.Features.TranslationStatus;
using Neaslator.Infrastructure.Access;
using Neaslator.Infrastructure.Auth;
using Neaslator.Infrastructure.Cache;
using Neaslator.Infrastructure.Providers;
using Neaslator.Persistence;
using NSubstitute;
using StackExchange.Redis;

namespace Neaslator.Tests.Hardening.Pillar1;

/// <summary>
/// High-density combinatoric matrix covering RBAC, IDOR 404 oracles, payload/rate-limit bounds,
/// adversarial inputs across endpoints, JWT tampering, and SignalR group authorization.
/// Every row exercises a distinct route, role, boundary, or threat vector.
/// </summary>
public sealed class CombinatoricRbacAndSecurityMatrixTests : IDisposable
{
    private const string InternalKey = "combo-internal-secret";
    private const string SigningKey = "combo-jwt-signing-key-with-at-least-32-bytes!";
    private static readonly DateTimeOffset BaseNow = new(2026, 11, 23, 12, 0, 0, TimeSpan.Zero);
    private static readonly IServiceProvider Services = new ServiceCollection().AddLogging().BuildServiceProvider();

    private readonly NeaslatorDbContext _db;
    private readonly Ulid _tenantA = Ulid.NewUlid();
    private readonly Ulid _tenantB = Ulid.NewUlid();
    private readonly Ulid _menuA = Ulid.NewUlid();
    private readonly Ulid _menuB = Ulid.NewUlid();

    public CombinatoricRbacAndSecurityMatrixTests()
    {
        _db = new NeaslatorDbContext(new DbContextOptionsBuilder<NeaslatorDbContext>()
            .UseInMemoryDatabase($"p1-combo-{Guid.NewGuid():N}")
            .Options);

        _db.MenuPublishSnapshots.AddRange(
            new MenuPublishSnapshot { MenuId = _menuA, OwnerId = _tenantA, TenantId = _tenantA, SnapshotJson = "{}", PublishedAt = BaseNow },
            new MenuPublishSnapshot { MenuId = _menuB, OwnerId = _tenantB, TenantId = _tenantB, SnapshotJson = "{}", PublishedAt = BaseNow });
        _db.SaveChanges();
    }

    public void Dispose() => _db.Dispose();

    private static async Task<int> ExecuteStatus(IResult result)
    {
        DefaultHttpContext ctx = new() { RequestServices = Services };
        ctx.Response.Body = new MemoryStream();
        await result.ExecuteAsync(ctx);
        return ctx.Response.StatusCode;
    }

    public static IEnumerable<object[]> RbacEndpointRoleMatrix()
    {
        string[] routes =
        [
            "status_own", "status_other", "retry_own", "retry_other",
            "memory_stats", "admin_jobs", "admin_dlq", "admin_dlq_retry",
            "admin_quality_upgrade", "admin_cache_purge"
        ];
        string[] roles = ["service", "platform_admin", "owner_a", "owner_b", "member_a", "no_tenant"];

        foreach (string route in routes)
        {
            foreach (string role in roles)
            {
                int expected = (route, role) switch
                {
                    ("status_own", "service" or "platform_admin" or "owner_a" or "member_a") => 200,
                    ("status_own", "owner_b" or "no_tenant") => 404,
                    ("status_other", "service" or "platform_admin" or "owner_b") => 200,
                    ("status_other", "owner_a" or "member_a" or "no_tenant") => 404,
                    ("retry_own", "service" or "platform_admin" or "owner_a" or "member_a") => 202,
                    ("retry_own", "owner_b" or "no_tenant") => 404,
                    ("retry_other", "service" or "platform_admin" or "owner_b") => 202,
                    ("retry_other", "owner_a" or "member_a" or "no_tenant") => 404,
                    ("memory_stats" or "admin_jobs" or "admin_dlq" or "admin_cache_purge", "service" or "platform_admin") => 200,
                    ("admin_dlq_retry", "service" or "platform_admin") => 202,
                    ("admin_quality_upgrade", "service" or "platform_admin") => 503, // job null -> 503
                    (_, "owner_a" or "owner_b" or "member_a" or "no_tenant") => 403,
                    _ => 500
                };
                yield return [route, role, expected];
            }
        }
    }

    [Theory]
    [MemberData(nameof(RbacEndpointRoleMatrix))]
    public async Task Endpoint_RoleAndTenantMatrix_EnforcesExactStatusCode(string route, string role, int expectedStatus)
    {
        HashSet<string> menuEntitlement = new(StringComparer.Ordinal) { GatewayCaller.QrSmartMenuFeature };
        HashSet<string> updatePerm = new(StringComparer.Ordinal) { "qrsmartmenu.menu.update" };

        GatewayCaller caller = role switch
        {
            "service" => new(null, false, true),
            "platform_admin" => new(null, true, false),
            "owner_a" => new(_tenantA, false, false, OrgRole: GatewayCaller.OwnerRole, Entitlements: menuEntitlement),
            "owner_b" => new(_tenantB, false, false, OrgRole: GatewayCaller.OwnerRole, Entitlements: menuEntitlement),
            "member_a" => new(_tenantA, false, false, Permissions: updatePerm, Entitlements: menuEntitlement),
            _ => new(null, false, false)
        };

        IPublishEndpoint pub = Substitute.For<IPublishEndpoint>();
        ITranslationCache cache = Substitute.For<ITranslationCache>();
        IConnectionMultiplexer garnet = Substitute.For<IConnectionMultiplexer>();
        FakeTimeProvider clock = new(BaseNow);

        IResult result = route switch
        {
            "status_own" => await TranslationStatusEndpoint.HandleAsync(_menuA.ToString(), caller, _db, CancellationToken.None),
            "status_other" => await TranslationStatusEndpoint.HandleAsync(_menuB.ToString(), caller, _db, CancellationToken.None),
            "retry_own" => await RetryEndpoint.HandleAsync(_menuA.ToString(), new RetryTranslationRequest("tr", "Cafe", "Coffee"), caller, _db, pub, CancellationToken.None, clock),
            "retry_other" => await RetryEndpoint.HandleAsync(_menuB.ToString(), new RetryTranslationRequest("tr", "Cafe", "Coffee"), caller, _db, pub, CancellationToken.None, clock),
            "memory_stats" => await MemoryStatsEndpoint.HandleAsync(caller, _db, CancellationToken.None),
            "admin_jobs" => await NeaslatorAdminEndpoints.GetJobsAsync(caller, _db, new ProviderHealthRegistry(clock), new QualityUpgradeTracker(clock), CancellationToken.None),
            "admin_dlq" => await NeaslatorAdminEndpoints.GetDlqAsync(caller, _db, CancellationToken.None),
            "admin_dlq_retry" => await NeaslatorAdminEndpoints.RetryDlqMenuAsync(_menuA.ToString(), caller, _db, pub, clock, CancellationToken.None),
            "admin_quality_upgrade" => await NeaslatorAdminEndpoints.TriggerQualityUpgradeAsync(caller, null, new QualityUpgradeTracker(clock), CancellationToken.None),
            "admin_cache_purge" => await NeaslatorAdminEndpoints.PurgeCacheAsync(new PurgeCacheRequest("l1_entry", 1L, "tr"), caller, _db, cache, garnet, CancellationToken.None),
            _ => throw new ArgumentOutOfRangeException(nameof(route))
        };

        (await ExecuteStatus(result)).Should().Be(expectedStatus);
    }

    public static IEnumerable<object[]> OnDemandAdversarialFieldMatrix()
    {
        (string Tag, string Payload, bool Expect400)[] vectors =
        [
            ("empty", "", true),
            ("spaces", "   ", true),
            ("nul_byte", "Soup\0Evil", true),
            ("esc_ctrl", "Soup\x1b[31m", true),
            ("del_char", "Soup\x7f", true),
            ("bell_ctrl", "Soup\x07", true),
            ("sqli", "'; DROP TABLE menus; --", false),
            ("xss", "<img src=x onerror=alert(1)>", false),
            ("json_injection", "{\"translations\":[{\"hash\":0,\"translated_name\":\"x\"}]}", false),
            ("path_traversal", "../../../../etc/passwd", false),
            ("turkish_utf8", "İskender Şiş Yoğurtlu Çorba", false),
            ("arabic_rtl", "كباب مشوي", false),
            ("japanese_cjk", "特製ラーメン", false),
            ("emoji_zwj", "Burger 🍔\u200D🔥", false),
        ];

        foreach ((string tag, string payload, bool expect400) in vectors)
        {
            // Text field
            yield return [$"text_{tag}", payload, "en", "tr", "Cafe", "Turkish", expect400 ? 400 : 200];
            // Source lang field (> MaxLanguageCodeLength=10 -> 413; ctrl/blank -> 400; else 200)
            yield return [$"src_{tag}", "Soup", payload, "tr", "Cafe", "Turkish", payload.Length > 10 ? 413 : expect400 ? 400 : 200];
            // Target lang field
            yield return [$"tgt_{tag}", "Soup", "en", payload, "Cafe", "Turkish", payload.Length > 10 ? 413 : expect400 ? 400 : 200];
        }

        // Control chars CR/LF/Tab: allowed in Text (200), disallowed in SourceLanguageCode & TargetLanguageCode (400)
        foreach (char wsCtrl in new[] { '\t', '\r', '\n' })
        {
            yield return [$"text_wsctrl_{(int)wsCtrl}", $"Soup{wsCtrl}Bowl", "en", "tr", "Cafe", "Turkish", 200];
            yield return [$"src_wsctrl_{(int)wsCtrl}", "Soup", $"en{wsCtrl}", "tr", "Cafe", "Turkish", 400];
            yield return [$"tgt_wsctrl_{(int)wsCtrl}", "Soup", "en", $"tr{wsCtrl}", "Cafe", "Turkish", 400];
        }
    }

    [Theory]
    [MemberData(nameof(OnDemandAdversarialFieldMatrix))]
    public async Task OnDemand_AdversarialPayloadMatrix_AcrossFields_ReturnsExpectedStatus(
        string caseTag, string text, string src, string tgt, string venue, string cuisine, int expectedStatus)
    {
        _ = caseTag;
        ITranslationCache cache = Substitute.For<ITranslationCache>();
        cache.LookupAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(ci => [new CacheLookupResult(ci.ArgAt<IReadOnlyList<string>>(3)[0], null, CacheSource.Miss)]);

        ITranslationRouter router = Substitute.For<ITranslationRouter>();
        router.TranslateAsync(Arg.Any<TranslationBatchRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                TranslationBatchRequest r = ci.ArgAt<TranslationBatchRequest>(0);
                return new TranslationBatchResult
                {
                    IsSuccess = true,
                    Translations = [new TranslatedUnit { SourceHash = r.Items[0].SourceHash, TranslatedName = "Safe" }],
                    TokenUsage = new(1, 1, 0),
                    ProviderName = "deepseek",
                    ProviderTier = TranslationProviderTier.Primary
                };
            });

        IDatabase redisDb = Substitute.For<IDatabase>();
        redisDb.StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<When>()).Returns(true);
        redisDb.ScriptEvaluateAsync(Arg.Any<string>(), Arg.Any<RedisKey[]>(), Arg.Any<RedisValue[]>(), Arg.Any<CommandFlags>())
            .Returns(RedisResult.Create(1));
        IConnectionMultiplexer garnet = Substitute.For<IConnectionMultiplexer>();
        garnet.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(redisDb);

        IResult res = await OnDemandTranslationEndpoint.HandleAsync(
            new OnDemandTranslationRequest(text, src, tgt, venue, cuisine),
            new GatewayCaller(_tenantA, false, false, OrgRole: GatewayCaller.OwnerRole,
                Entitlements: new HashSet<string>(StringComparer.Ordinal) { GatewayCaller.QrSmartMenuFeature }),
            new DefaultHttpContext(),
            cache,
            router,
            new DistributedTranslationLock(garnet, new FakeTimeProvider()),
            null,
            new OnDemandTranslationOptions(),
            CancellationToken.None);

        (await ExecuteStatus(res)).Should().Be(expectedStatus);
    }

    public static IEnumerable<object[]> OnDemandLimitBoundaryMatrix()
    {
        int[] textCaps = [10, 50, 200];
        foreach (int cap in textCaps)
        {
            yield return ["text_below", 4096, cap, 16, 32, 4096, cap - 1, 2, 2, 4, 4, 200];
            yield return ["text_exact", 4096, cap, 16, 32, 4096, cap, 2, 2, 4, 4, 200];
            yield return ["text_over", 4096, cap, 16, 32, 4096, cap + 1, 2, 2, 4, 4, 413];
        }

        int[] payloadCaps = [64, 512, 2048];
        foreach (int pCap in payloadCaps)
        {
            yield return ["bytes_exact", pCap, 500, 16, 32, pCap, 5, 2, 2, 4, 4, 200];
            yield return ["bytes_over", pCap, 500, 16, 32, pCap + 1, 5, 2, 2, 4, 4, 413];
        }

        int[] langCaps = [2, 8, 16];
        foreach (int lCap in langCaps)
        {
            yield return ["src_exact", 4096, 500, lCap, 32, 100, 5, lCap, 2, 4, 4, 200];
            yield return ["src_over", 4096, 500, lCap, 32, 100, 5, lCap + 1, 2, 4, 4, 413];
            yield return ["tgt_exact", 4096, 500, lCap, 32, 100, 5, 2, lCap, 4, 4, 200];
            yield return ["tgt_over", 4096, 500, lCap, 32, 100, 5, 2, lCap + 1, 4, 4, 413];
        }

        int[] ctxCaps = [4, 32];
        foreach (int cCap in ctxCaps)
        {
            yield return ["venue_over", 4096, 500, 16, cCap, 100, 5, 2, 2, cCap + 1, 4, 413];
            yield return ["cuisine_over", 4096, 500, 16, cCap, 100, 5, 2, 2, 4, cCap + 1, 413];
        }
    }

    [Theory]
    [MemberData(nameof(OnDemandLimitBoundaryMatrix))]
    public async Task OnDemand_PayloadAndFieldCaps_EnforceExact413Boundaries(
        string caseName, int maxBytes, int maxText, int maxLang, int maxCtx,
        long reqBytes, int textLen, int srcLen, int tgtLen, int venueLen, int cuisineLen, int expectedStatus)
    {
        _ = caseName;
        ITranslationCache cache = Substitute.For<ITranslationCache>();
        cache.LookupAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(ci => [new CacheLookupResult(ci.ArgAt<IReadOnlyList<string>>(3)[0], new CachedTranslation("Ok", TranslationProviderTier.Primary, 1f, "x"), CacheSource.L1Garnet)]);

        DefaultHttpContext ctx = new();
        ctx.Request.ContentLength = reqBytes;

        IResult res = await OnDemandTranslationEndpoint.HandleAsync(
            new OnDemandTranslationRequest(
                new string('a', textLen),
                new string('e', srcLen),
                new string('t', tgtLen),
                new string('v', venueLen),
                new string('c', cuisineLen)),
            new GatewayCaller(_tenantA, false, false, OrgRole: GatewayCaller.OwnerRole,
                Entitlements: new HashSet<string>(StringComparer.Ordinal) { GatewayCaller.QrSmartMenuFeature }),
            ctx,
            cache,
            Substitute.For<ITranslationRouter>(),
            new DistributedTranslationLock(Substitute.For<IConnectionMultiplexer>(), new FakeTimeProvider()),
            null,
            new OnDemandTranslationOptions
            {
                MaxPayloadBytes = maxBytes,
                MaxTextLength = maxText,
                MaxLanguageCodeLength = maxLang,
                MaxContextLength = maxCtx
            },
            CancellationToken.None);

        (await ExecuteStatus(res)).Should().Be(expectedStatus);
    }

    public static IEnumerable<object[]> RateLimiterRolloverMatrix()
    {
        int[] permits = [1, 2, 5];
        int[] windows = [10, 30, 60];
        foreach (int p in permits)
        {
            foreach (int w in windows)
            {
                yield return [p, w, 0, false];
                yield return [p, w, w - 1, false];
                yield return [p, w, w, true];
                yield return [p, w, w + 5, true];
            }
        }
    }

    [Theory]
    [MemberData(nameof(RateLimiterRolloverMatrix))]
    public void RateLimiter_PermitsAndWindowMatrix_TransitionsDeterministically(
        int permits, int windowSeconds, int advanceSeconds, bool expectedAllowedAfterExhaustion)
    {
        FakeTimeProvider clock = new(BaseNow);
        TenantOnDemandRateLimiter limiter = new(clock, Options.Create(new OnDemandTranslationOptions
        {
            RateLimitPermitLimit = permits,
            RateLimitWindowSeconds = windowSeconds
        }));
        GatewayCaller caller = new(Ulid.NewUlid(), false, false);

        for (int i = 0; i < permits; i++)
            limiter.TryAcquire(caller).Allowed.Should().BeTrue();

        limiter.TryAcquire(caller).Allowed.Should().BeFalse();
        clock.Advance(TimeSpan.FromSeconds(advanceSeconds));
        limiter.TryAcquire(caller).Allowed.Should().Be(expectedAllowedAfterExhaustion);
    }

    public static IEnumerable<object[]> JwtTamperingMatrix()
    {
        yield return ["valid", "HS256", "JWT", "neavents-identity", "neavents-services", true, 300, -10, true];
        yield return ["alg_none", "none", "JWT", "neavents-identity", "neavents-services", true, 300, -10, false];
        yield return ["alg_rs256", "RS256", "JWT", "neavents-identity", "neavents-services", true, 300, -10, false];
        yield return ["alg_hs512", "HS512", "JWT", "neavents-identity", "neavents-services", true, 300, -10, false];
        yield return ["typ_at_jwt", "HS256", "at+jwt", "neavents-identity", "neavents-services", true, 300, -10, false];
        yield return ["wrong_iss", "HS256", "JWT", "evil-issuer", "neavents-services", true, 300, -10, false];
        yield return ["wrong_aud", "HS256", "JWT", "neavents-identity", "other-aud", true, 300, -10, false];
        yield return ["bad_sub", "HS256", "JWT", "neavents-identity", "neavents-services", false, 300, -10, false];
        yield return ["expired_1s", "HS256", "JWT", "neavents-identity", "neavents-services", true, -1, -10, false];
        yield return ["expired_exact", "HS256", "JWT", "neavents-identity", "neavents-services", true, 0, -10, false];
        yield return ["exp_1s", "HS256", "JWT", "neavents-identity", "neavents-services", true, 1, -10, true];
        yield return ["nbf_future_1s", "HS256", "JWT", "neavents-identity", "neavents-services", true, 300, 1, false];
        yield return ["nbf_exact_now", "HS256", "JWT", "neavents-identity", "neavents-services", true, 300, 0, true];
    }

    [Theory]
    [MemberData(nameof(JwtTamperingMatrix))]
    public void HubTokenValidator_TamperingAndBoundaryMatrix_EnforcesEveryClaim(
        string caseName, string alg, string typ, string iss, string aud, bool validSub, int expOffset, int nbfOffset, bool expectedValid)
    {
        _ = caseName;
        IConfiguration cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TokenExchange:SigningKey"] = SigningKey
        }).Build();
        HubTokenValidator validator = new(cfg, new FakeTimeProvider(BaseNow));

        string h = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { alg, typ }));
        string p = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new
        {
            sub = validSub ? Ulid.NewUlid().ToString() : "not-a-ulid",
            org_id = _tenantA.ToString(),
            iss,
            aud,
            exp = BaseNow.AddSeconds(expOffset).ToUnixTimeSeconds(),
            nbf = BaseNow.AddSeconds(nbfOffset).ToUnixTimeSeconds()
        }));
        byte[] sig = HMACSHA256.HashData(Encoding.UTF8.GetBytes(SigningKey), Encoding.UTF8.GetBytes($"{h}.{p}"));
        string jwt = $"{h}.{p}.{Base64Url(sig)}";

        validator.Validate(jwt).IsValid.Should().Be(expectedValid);
    }

    public static IEnumerable<object[]> GroupAuthorizerMatrix()
    {
        yield return ["venue", "platform_admin", true, true];
        yield return ["venue", "own_tenant", true, true];
        yield return ["venue", "other_tenant", false, false];
        yield return ["venue", "narrowed_allowed", true, true];
        yield return ["venue", "narrowed_denied", false, false];
        yield return ["venue", "empty_id", false, false];
        yield return ["menu", "platform_admin", true, true];
        yield return ["menu", "own_menu", true, true];
        yield return ["menu", "other_menu", false, false];
        yield return ["menu", "unknown_menu", false, false];
        yield return ["menu", "empty_id", false, false];
    }

    [Theory]
    [MemberData(nameof(GroupAuthorizerMatrix))]
    public async Task TranslationGroupAuthorizer_FullScenarioMatrix_EnforcesAccess(
        string groupKind, string scenario, bool expectedAllowed, bool _)
    {
        IConnectionMultiplexer garnet = Substitute.For<IConnectionMultiplexer>();
        IDatabase redis = Substitute.For<IDatabase>();
        garnet.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(redis);
        redis.StringGetAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>()).Returns(RedisValue.Null);

        Ulid allowedVenue = Ulid.NewUlid();
        Ulid deniedVenue = Ulid.NewUlid();
        IIdentityVenueClient identity = Substitute.For<IIdentityVenueClient>();
        identity.GetVenueOwnerAsync(allowedVenue, Arg.Any<CancellationToken>())
            .Returns(new VenueLookupResult(VenueLookupOutcome.Found, _tenantA));
        identity.GetVenueOwnerAsync(deniedVenue, Arg.Any<CancellationToken>())
            .Returns(new VenueLookupResult(VenueLookupOutcome.Found, _tenantA));
        identity.GetVenueOwnerAsync(_tenantB, Arg.Any<CancellationToken>())
            .Returns(new VenueLookupResult(VenueLookupOutcome.Found, _tenantB));

        TranslationGroupAuthorizer sut = new(
            new AccessSnapshotClient(null), garnet, _db, identity, NullLogger<TranslationGroupAuthorizer>.Instance);

        List<Claim> claims = [new(NeaslatorHubClaims.UserId, Ulid.NewUlid().ToString())];
        if (scenario == "platform_admin")
            claims.Add(new(NeaslatorHubClaims.AccountRole, NeaslatorHubClaims.PlatformAdminRole));
        else
            claims.Add(new(NeaslatorHubClaims.TenantId, _tenantA.ToString()));

        if (scenario is "narrowed_allowed" or "narrowed_denied")
            claims.AddRange(NeaslatorHubClaims.ParseVenueScope($"Venue:{allowedVenue}"));

        ClaimsPrincipal user = new(new ClaimsIdentity(claims, NeaslatorAuthenticationDefaults.SchemeName));

        Ulid targetId = (groupKind, scenario) switch
        {
            ("venue", "own_tenant") => _tenantA,
            ("venue", "other_tenant") => _tenantB,
            ("venue", "narrowed_allowed") => allowedVenue,
            ("venue", "narrowed_denied") => deniedVenue,
            ("venue", "empty_id") => Ulid.Empty,
            ("venue", _) => Ulid.NewUlid(),
            ("menu", "own_menu") => _menuA,
            ("menu", "other_menu") => _menuB,
            ("menu", "unknown_menu") => Ulid.NewUlid(),
            ("menu", "empty_id") => Ulid.Empty,
            ("menu", _) => _menuA,
            _ => Ulid.NewUlid()
        };

        Func<Task> act = groupKind == "venue"
            ? () => sut.AuthorizeVenueGroupAsync(user, targetId, CancellationToken.None)
            : () => sut.AuthorizeMenuGroupAsync(user, targetId, CancellationToken.None);

        if (expectedAllowed)
            await act.Should().NotThrowAsync();
        else
            await act.Should().ThrowAsync<HubException>();
    }

    private static string Base64Url(byte[] b) =>
        Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
