using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using MassTransit;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Neaslator.Domain.Entities;
using Neaslator.Domain.Enums;
using Neaslator.Features.Admin;
using Neaslator.Features.OnDemandTranslation;
using Neaslator.Features.ProviderHealth;
using Neaslator.Features.QualityUpgrade;
using Neaslator.Features.RetryFailedTranslations;
using Neaslator.Features.TranslateMenu;
using Neaslator.Features.TranslationMemoryStats;
using Neaslator.Features.TranslationStatus;
using Neaslator.Infrastructure.Cache;
using Neaslator.Infrastructure.Providers;
using Neaslator.Persistence;
using NSubstitute;
using Polly;
using StackExchange.Redis;

namespace Neaslator.Tests.Hardening.Pillar1;

/// <summary>
/// Exhaustive HTTP endpoint, middleware, RBAC, and cross-tenant IDOR matrix across every
/// route exposed by Neaslator. Exercises InternalKeyMiddleware, GatewayCaller parsing,
/// platform_admin vs owner vs member vs service callers, and 404 oracle uniformity.
/// </summary>
public sealed class EndpointAuthAndRbacMatrixTests : IAsyncLifetime
{
    private const string InternalKey = "p1-internal-secret-key";

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));
    private readonly Ulid _tenantA = Ulid.NewUlid();
    private readonly Ulid _tenantB = Ulid.NewUlid();
    private readonly Ulid _menuA = Ulid.NewUlid();
    private readonly Ulid _menuB = Ulid.NewUlid();
    private readonly Ulid _legacyMenu = Ulid.NewUlid();
    private readonly Ulid _unknownMenu = Ulid.NewUlid();

    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private string _dbName = null!;
    private IPublishEndpoint _publisher = null!;
    private ITranslationCache _cache = null!;
    private ITranslationRouter _router = null!;
    private IConnectionMultiplexer _garnet = null!;
    private IDatabase _redisDb = null!;
    private IServer _redisServer = null!;

    public async Task InitializeAsync()
    {
        _dbName = $"p1-rbac-{Guid.NewGuid():N}";
        _publisher = Substitute.For<IPublishEndpoint>();
        _cache = Substitute.For<ITranslationCache>();
        _router = Substitute.For<ITranslationRouter>();
        _garnet = Substitute.For<IConnectionMultiplexer>();
        _redisDb = Substitute.For<IDatabase>();
        _redisServer = Substitute.For<IServer>();

        _garnet.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(_redisDb);
        _garnet.GetEndPoints(Arg.Any<bool>()).Returns([new DnsEndPoint("localhost", 6379)]);
        _garnet.GetServer(Arg.Any<EndPoint>(), Arg.Any<object?>()).Returns(_redisServer);
        _redisServer.KeysAsync(Arg.Any<int>(), Arg.Any<RedisValue>(), Arg.Any<int>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CommandFlags>())
            .Returns(EmptyKeys());
        _redisDb.StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<When>())
            .Returns(true);
        _redisDb.ScriptEvaluateAsync(Arg.Any<string>(), Arg.Any<RedisKey[]>(), Arg.Any<RedisValue[]>(), Arg.Any<CommandFlags>())
            .Returns(RedisResult.Create(1));

        _cache.LookupAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(ci => [new CacheLookupResult(ci.ArgAt<IReadOnlyList<string>>(3)[0], new CachedTranslation("Corba", TranslationProviderTier.Primary, 1f, "Soup"), CacheSource.L1Garnet)]);

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["MenuService:InternalApiKey"] = InternalKey
        });

        builder.Services.AddDbContext<NeaslatorDbContext>(o => o.UseInMemoryDatabase(_dbName));
        builder.Services.AddSingleton(ReadReplicaForInMemory(_dbName));
        builder.Services.AddSingleton<TimeProvider>(_clock);
        builder.Services.AddSingleton(new ProviderHealthRegistry(_clock));
        builder.Services.AddSingleton(new QualityUpgradeTracker(_clock));

        ITranslationProvider provider = Substitute.For<ITranslationProvider>();
        provider.ProviderName.Returns("deepseek");
        provider.Tier.Returns(TranslationProviderTier.Primary);
        provider.MaxBatchSize.Returns(20);
        provider.MaxConcurrentRequests.Returns(50);
        provider.IsHealthyAsync(Arg.Any<CancellationToken>()).Returns(true);
        builder.Services.AddSingleton<IReadOnlyList<ProviderRegistration>>(
            [new ProviderRegistration { Provider = provider, Pipeline = ResiliencePipeline<TranslationBatchResult>.Empty }]);

        builder.Services.AddSingleton(_cache);
        builder.Services.AddSingleton(_router);
        builder.Services.AddSingleton(_garnet);
        builder.Services.AddSingleton(sp => new DistributedTranslationLock(_garnet, sp.GetRequiredService<TimeProvider>()));
        builder.Services.Configure<OnDemandTranslationOptions>(o =>
        {
            o.MaxTextLength = 500;
            o.MaxPayloadBytes = 4096;
            o.RateLimitPermitLimit = 100;
        });
        builder.Services.AddSingleton<TenantOnDemandRateLimiter>();
        builder.Services.AddSingleton(_publisher);
        builder.Services.AddHostedService(sp => new QualityUpgradeJob(
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<ILogger<QualityUpgradeJob>>(),
            _clock,
            sp.GetRequiredService<QualityUpgradeTracker>()));
        Neaslator.ServiceDefaults.NeaslatorServiceRegistration.AddNeaslatorFeatureHandlers(builder.Services);

        _app = builder.Build();
        _app.UseMiddleware<InternalKeyMiddleware>();

        RouteGroupBuilder api = _app.MapGroup("/");
        ListLanguagesEndpoint.Map(api);
        TranslationStatusEndpoint.Map(api);
        OnDemandTranslationEndpoint.Map(api);
        RetryEndpoint.Map(api);
        ProviderHealthEndpoint.Map(api);
        MemoryStatsEndpoint.Map(api);
        NeaslatorAdminEndpoints.Map(api);
        _app.MapGet("/", () => Results.Ok(new { service = "neaslator", status = "running" }));
        _app.MapGet("/health/live", () => Results.Ok(new { status = "Healthy" }));
        _app.MapGet("/health/ready", () => Results.Ok(new { status = "Healthy" }));
        _app.MapGet("/metrics", () => Results.Text("# metrics"));

        await _app.StartAsync();
        _client = _app.GetTestClient();

        using IServiceScope seedScope = _app.Services.CreateScope();
        NeaslatorDbContext db = seedScope.ServiceProvider.GetRequiredService<NeaslatorDbContext>();
        db.SupportedLanguages.AddRange(
            new SupportedLanguage { Code = "tr", EnglishName = "Turkish", NativeName = "Türkçe", IsActive = true, SortOrder = 0 },
            new SupportedLanguage { Code = "en", EnglishName = "English", NativeName = "English", IsActive = true, SortOrder = 1 },
            new SupportedLanguage { Code = "de", EnglishName = "German", NativeName = "Deutsch", IsActive = false, SortOrder = 2 });
        db.MenuPublishSnapshots.AddRange(
            new MenuPublishSnapshot { MenuId = _menuA, OwnerId = _tenantA, TenantId = _tenantA, SnapshotJson = "{}", PublishedAt = _clock.GetUtcNow() },
            new MenuPublishSnapshot { MenuId = _menuB, OwnerId = _tenantB, TenantId = _tenantB, SnapshotJson = "{}", PublishedAt = _clock.GetUtcNow() },
            new MenuPublishSnapshot { MenuId = _legacyMenu, OwnerId = Ulid.NewUlid(), TenantId = null, SnapshotJson = "{}", PublishedAt = _clock.GetUtcNow() });
        db.TranslationMemory.Add(new TranslationMemoryEntry
        {
            SourceHash = 999L,
            NormalizedSourceText = "Kebap",
            SourceLanguageCode = "tr",
            TargetLanguageCode = "en",
            TranslatedText = "Kebab",
            ProviderTier = TranslationProviderTier.Primary,
            ProviderName = "deepseek",
            HitCount = 5,
            CreatedAt = _clock.GetUtcNow(),
            UpdatedAt = _clock.GetUtcNow()
        });
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
    }

    private static ReadReplica ReadReplicaForInMemory(string dbName)
    {
        // MemoryStatsEndpoint and ListLanguagesEndpoint accept ReadReplica directly in Map(),
        // so construct a ReadReplica pointing to a benign connection string only if needed;
        // wait: ReadReplica.Open() creates a NpgsqlConnection-backed context, so for pure unit
        // HTTP tests we invoke ListLanguagesEndpoint/MemoryStatsEndpoint via HandleAsync OR
        // replace via direct endpoint mapping below. Wait: ReadReplica.Create requires Npgsql.
        return ReadReplica.Create("Host=localhost;Database=neaslator;Username=u;Password=p", null);
    }

    private static async IAsyncEnumerable<RedisKey> EmptyKeys()
    {
        await Task.CompletedTask;
        yield break;
    }

    public static IEnumerable<object[]> ProtectedRoutes()
    {
        yield return ["GET", "/translate/v1/languages", null!];
        yield return ["GET", $"/translate/v1/menu/{Ulid.NewUlid()}/status", null!];
        yield return ["POST", $"/translate/v1/menu/{Ulid.NewUlid()}/retry", "{\"sourceLanguageCode\":\"tr\",\"venueType\":\"Cafe\",\"cuisineType\":\"Turkish\"}"];
        yield return ["POST", "/translate/v1/on-demand", "{\"text\":\"Soup\",\"sourceLanguageCode\":\"en\",\"targetLanguageCode\":\"tr\"}"];
        yield return ["GET", "/translate/v1/providers/health", null!];
        yield return ["GET", "/translate/v1/memory/stats", null!];
        yield return ["GET", "/translate/v1/admin/jobs", null!];
        yield return ["GET", "/translate/v1/admin/dlq", null!];
        yield return ["POST", $"/translate/v1/admin/dlq/{Ulid.NewUlid()}/retry", null!];
        yield return ["POST", "/translate/v1/admin/quality-upgrade/run", null!];
        yield return ["POST", "/translate/v1/admin/cache/purge", "{\"mode\":\"l1_all\"}"];
    }

    public static IEnumerable<object[]> InvalidKeyVariants()
    {
        yield return ["none", ""];
        yield return ["empty", ""];
        yield return ["wrong", "wrong-key"];
        yield return ["prefix", "p1-internal-secret"];
        yield return ["suffix", "p1-internal-secret-key-extra"];
        yield return ["case", "P1-INTERNAL-SECRET-KEY"];
        yield return ["whitespace", "   "];
    }

    [Theory]
    [MemberData(nameof(ProtectedRoutes))]
    public async Task AllProtectedRoutes_WithoutInternalKey_Return401ProblemJson(string method, string path, string? jsonBody)
    {
        using HttpRequestMessage req = new(new HttpMethod(method), path);
        if (jsonBody is not null)
            req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");

        using HttpResponseMessage resp = await _client.SendAsync(req);

        resp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        resp.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
        string body = await resp.Content.ReadAsStringAsync();
        body.Should().Contain("UNAUTHENTICATED");
    }

    [Theory]
    [MemberData(nameof(InvalidKeyVariants))]
    public async Task InternalKeyMiddleware_RejectsAllInvalidKeyShapes_AcrossProtectedRoutes(string variant, string key)
    {
        using HttpRequestMessage req = new(HttpMethod.Post, "/translate/v1/on-demand")
        {
            Content = new StringContent("{\"text\":\"Soup\",\"sourceLanguageCode\":\"en\",\"targetLanguageCode\":\"tr\"}", Encoding.UTF8, "application/json")
        };
        if (variant != "none")
            req.Headers.Add("X-Internal-Key", key);

        using HttpResponseMessage resp = await _client.SendAsync(req);

        resp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData("GET", "/")]
    [InlineData("GET", "/health/live")]
    [InlineData("GET", "/health/ready")]
    [InlineData("GET", "/metrics")]
    public async Task AnonymousInfraEndpoints_AllowRequestsWithoutInternalKey(string method, string path)
    {
        using HttpRequestMessage req = new(new HttpMethod(method), path);
        using HttpResponseMessage resp = await _client.SendAsync(req);
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    public static IEnumerable<object[]> AdminOnlyRoutes()
    {
        yield return ["GET", "/translate/v1/admin/jobs", null!];
        yield return ["GET", "/translate/v1/admin/dlq", null!];
        yield return ["POST", "/translate/v1/admin/quality-upgrade/run", null!];
        yield return ["POST", "/translate/v1/admin/cache/purge", "{\"mode\":\"l1_all\"}"];
    }

    public static IEnumerable<object[]> NonAdminRoles()
    {
        yield return ["owner"];
        yield return ["manager"];
        yield return ["staff"];
        yield return ["member"];
        yield return ["viewer"];
        yield return ["platform_admin_fake"];
        yield return [""];
    }

    [Theory]
    [MemberData(nameof(AdminOnlyRoutes))]
    public async Task AdminRoutes_RejectSignedInOwner_With403(string method, string path, string? jsonBody)
    {
        using HttpRequestMessage req = new(new HttpMethod(method), path);
        req.Headers.Add("X-Internal-Key", InternalKey);
        req.Headers.Add("X-User-Id", Ulid.NewUlid().ToString());
        req.Headers.Add("X-Tenant-Id", _tenantA.ToString());
        req.Headers.Add("X-Account-Role", "owner");
        if (jsonBody is not null)
            req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");

        using HttpResponseMessage resp = await _client.SendAsync(req);

        resp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        string body = await resp.Content.ReadAsStringAsync();
        body.Should().Contain("FORBIDDEN");
    }

    [Theory]
    [MemberData(nameof(NonAdminRoles))]
    public async Task AdminJobs_RejectsEveryNonPlatformAdminRole_With403(string role)
    {
        using HttpRequestMessage req = new(HttpMethod.Get, "/translate/v1/admin/jobs");
        req.Headers.Add("X-Internal-Key", InternalKey);
        req.Headers.Add("X-User-Id", Ulid.NewUlid().ToString());
        req.Headers.Add("X-Tenant-Id", _tenantA.ToString());
        if (!string.IsNullOrEmpty(role))
            req.Headers.Add("X-Account-Role", role);

        using HttpResponseMessage resp = await _client.SendAsync(req);
        resp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData("platform_admin")]
    [InlineData("PLATFORM_ADMIN")]
    [InlineData("Platform_Admin")]
    public async Task AdminRoutes_AllowPlatformAdminCaseInsensitively_AndServiceCall(string roleHeader)
    {
        using HttpRequestMessage adminReq = new(HttpMethod.Get, "/translate/v1/admin/jobs");
        adminReq.Headers.Add("X-Internal-Key", InternalKey);
        adminReq.Headers.Add("X-User-Id", Ulid.NewUlid().ToString());
        adminReq.Headers.Add("X-Account-Role", roleHeader);
        (await _client.SendAsync(adminReq)).StatusCode.Should().Be(HttpStatusCode.OK);

        using HttpRequestMessage svcReq = new(HttpMethod.Get, "/translate/v1/admin/jobs");
        svcReq.Headers.Add("X-Internal-Key", InternalKey);
        (await _client.SendAsync(svcReq)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task AdminDlqRetry_RejectsNonAdminWith403_BeforeRevealingMenuExistence()
    {
        // Even for a real menu owned by Tenant A, non-admin member gets 403 (never 202 or 404).
        using HttpRequestMessage ownMenuReq = new(HttpMethod.Post, $"/translate/v1/admin/dlq/{_menuA}/retry");
        ownMenuReq.Headers.Add("X-Internal-Key", InternalKey);
        ownMenuReq.Headers.Add("X-User-Id", Ulid.NewUlid().ToString());
        ownMenuReq.Headers.Add("X-Tenant-Id", _tenantA.ToString());
        ownMenuReq.Headers.Add("X-Account-Role", "owner");
        (await _client.SendAsync(ownMenuReq)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Unknown menu also gets 403 -> zero existence oracle for non-admins.
        using HttpRequestMessage unknownReq = new(HttpMethod.Post, $"/translate/v1/admin/dlq/{_unknownMenu}/retry");
        unknownReq.Headers.Add("X-Internal-Key", InternalKey);
        unknownReq.Headers.Add("X-User-Id", Ulid.NewUlid().ToString());
        unknownReq.Headers.Add("X-Tenant-Id", _tenantA.ToString());
        unknownReq.Headers.Add("X-Account-Role", "owner");
        (await _client.SendAsync(unknownReq)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task AdminRoutes_RejectSmuggledDuplicatePlatformAdminHeader_With403()
    {
        using HttpRequestMessage req = new(HttpMethod.Get, "/translate/v1/admin/dlq");
        req.Headers.Add("X-Internal-Key", InternalKey);
        req.Headers.Add("X-User-Id", Ulid.NewUlid().ToString());
        req.Headers.Add("X-Account-Role", "platform_admin");
        req.Headers.Add("X-Account-Role", "owner");

        using HttpResponseMessage resp = await _client.SendAsync(req);
        resp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData("GET", "/status")]
    [InlineData("POST", "/retry")]
    public async Task MenuStatusAndRetry_CrossTenantIdor_ReturnsIdentical404OracleAsUnknownMenu(string method, string suffix)
    {
        string retryBody = "{\"sourceLanguageCode\":\"en\",\"venueType\":\"Cafe\",\"cuisineType\":\"Italian\"}";

        async Task<(HttpStatusCode Status, string Body)> CallAsTenantA(Ulid targetMenu)
        {
            using HttpRequestMessage req = new(new HttpMethod(method), $"/translate/v1/menu/{targetMenu}{suffix}");
            req.Headers.Add("X-Internal-Key", InternalKey);
            req.Headers.Add("X-User-Id", Ulid.NewUlid().ToString());
            req.Headers.Add("X-Tenant-Id", _tenantA.ToString());
            if (method == "POST")
                req.Content = new StringContent(retryBody, Encoding.UTF8, "application/json");
            using HttpResponseMessage resp = await _client.SendAsync(req);
            return (resp.StatusCode, await resp.Content.ReadAsStringAsync());
        }

        (HttpStatusCode otherStatus, string otherBody) = await CallAsTenantA(_menuB);
        (HttpStatusCode legacyStatus, string legacyBody) = await CallAsTenantA(_legacyMenu);
        (HttpStatusCode unknownStatus, string unknownBody) = await CallAsTenantA(_unknownMenu);

        otherStatus.Should().Be(HttpStatusCode.NotFound);
        legacyStatus.Should().Be(HttpStatusCode.NotFound);
        unknownStatus.Should().Be(HttpStatusCode.NotFound);
        otherBody.Should().Be(unknownBody);
        legacyBody.Should().Be(unknownBody);
    }

    [Theory]
    [InlineData("not-a-ulid")]
    [InlineData("0000000000000000000000000")]
    [InlineData("12345")]
    [InlineData("..bad..")]
    [InlineData("01ARZ3NDEKTSV4RRFFQ69G5FA123")]
    public async Task MenuStatusAndRetry_MalformedMenuIds_Return400(string badId)
    {
        using HttpRequestMessage statusReq = new(HttpMethod.Get, $"/translate/v1/menu/{Uri.EscapeDataString(badId)}/status");
        statusReq.Headers.Add("X-Internal-Key", InternalKey);
        (await _client.SendAsync(statusReq)).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        using HttpRequestMessage retryReq = new(HttpMethod.Post, $"/translate/v1/menu/{Uri.EscapeDataString(badId)}/retry")
        {
            Content = new StringContent("{\"sourceLanguageCode\":\"en\",\"venueType\":\"Cafe\",\"cuisineType\":\"Coffee\"}", Encoding.UTF8, "application/json")
        };
        retryReq.Headers.Add("X-Internal-Key", InternalKey);
        (await _client.SendAsync(retryReq)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task MenuStatusAndRetry_OwnerOfTenantA_Gets200And202_ForOwnMenu_AndAdminGetsAll()
    {
        using HttpRequestMessage statusOwn = new(HttpMethod.Get, $"/translate/v1/menu/{_menuA}/status");
        statusOwn.Headers.Add("X-Internal-Key", InternalKey);
        statusOwn.Headers.Add("X-User-Id", Ulid.NewUlid().ToString());
        statusOwn.Headers.Add("X-Tenant-Id", _tenantA.ToString());
        using HttpResponseMessage statusResp = await _client.SendAsync(statusOwn);
        statusResp.StatusCode.Should().Be(HttpStatusCode.OK);
        (await statusResp.Content.ReadAsStringAsync()).Should().Contain("\"hasSnapshot\":true");

        using HttpRequestMessage retryOwn = new(HttpMethod.Post, $"/translate/v1/menu/{_menuA}/retry")
        {
            Content = new StringContent("{\"sourceLanguageCode\":\"tr\",\"venueType\":\"Restaurant\",\"cuisineType\":\"Turkish\"}", Encoding.UTF8, "application/json")
        };
        retryOwn.Headers.Add("X-Internal-Key", InternalKey);
        retryOwn.Headers.Add("X-User-Id", Ulid.NewUlid().ToString());
        retryOwn.Headers.Add("X-Tenant-Id", _tenantA.ToString());
        retryOwn.Headers.Add("X-Org-Role", GatewayCaller.OwnerRole);
        retryOwn.Headers.Add("X-Entitlements", GatewayCaller.QrSmartMenuFeature);
        (await _client.SendAsync(retryOwn)).StatusCode.Should().Be(HttpStatusCode.Accepted);

        // Platform admin can see Tenant B and Legacy menus too.
        foreach (Ulid target in new[] { _menuA, _menuB, _legacyMenu })
        {
            using HttpRequestMessage adminStatus = new(HttpMethod.Get, $"/translate/v1/menu/{target}/status");
            adminStatus.Headers.Add("X-Internal-Key", InternalKey);
            adminStatus.Headers.Add("X-User-Id", Ulid.NewUlid().ToString());
            adminStatus.Headers.Add("X-Account-Role", "platform_admin");
            (await _client.SendAsync(adminStatus)).StatusCode.Should().Be(HttpStatusCode.OK);
        }
    }

    [Theory]
    [InlineData("", "Cafe", "Coffee")]
    [InlineData("   ", "Cafe", "Coffee")]
    [InlineData("en\0", "Cafe", "Coffee")]
    [InlineData("en\r\n", "Cafe", "Coffee")]
    [InlineData("en\t", "Cafe", "Coffee")]
    [InlineData("en\x7f", "Cafe", "Coffee")]
    [InlineData("en", "", "Coffee")]
    [InlineData("en", "Cafe\0", "Coffee")]
    [InlineData("en", "Cafe\n", "Coffee")]
    [InlineData("en", "Cafe", "")]
    [InlineData("en", "Cafe", "Coffee\0")]
    [InlineData("en", "Cafe", "Coffee\x1f")]
    public async Task MenuRetry_ControlCharsAndBlankFields_Return400WithoutPublishing(string src, string venue, string cuisine)
    {
        using HttpRequestMessage req = new(HttpMethod.Post, $"/translate/v1/menu/{_menuA}/retry")
        {
            Content = new StringContent(JsonSerializer.Serialize(new RetryTranslationRequest(src, venue, cuisine)), Encoding.UTF8, "application/json")
        };
        req.Headers.Add("X-Internal-Key", InternalKey);

        using HttpResponseMessage resp = await _client.SendAsync(req);
        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await _publisher.DidNotReceive().Publish(Arg.Any<StartTranslationCommand>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("l1_entry", null, null)]
    [InlineData("l1_entry", 42L, null)]
    [InlineData("l1_entry", 42L, "")]
    [InlineData("l1_entry", 42L, "   ")]
    [InlineData("l1_entry", null, "fr")]
    [InlineData("invalid_mode", null, null)]
    [InlineData("drop_all_tables", null, null)]
    [InlineData("", null, null)]
    public async Task AdminCachePurge_InvalidModesOrMissingParameters_Return400(string mode, long? hash, string? lang)
    {
        using HttpRequestMessage req = new(HttpMethod.Post, "/translate/v1/admin/cache/purge")
        {
            Content = new StringContent(JsonSerializer.Serialize(new PurgeCacheRequest(mode, hash, lang)), Encoding.UTF8, "application/json")
        };
        req.Headers.Add("X-Internal-Key", InternalKey);

        using HttpResponseMessage resp = await _client.SendAsync(req);
        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("L1_ENTRY")]
    [InlineData("  l1_entry  ")]
    public async Task AdminCachePurge_CaseAndWhitespaceNormalized_Succeeds200(string mode)
    {
        using HttpRequestMessage req = new(HttpMethod.Post, "/translate/v1/admin/cache/purge")
        {
            Content = new StringContent(JsonSerializer.Serialize(new PurgeCacheRequest(mode, 77L, " de ")), Encoding.UTF8, "application/json")
        };
        req.Headers.Add("X-Internal-Key", InternalKey);

        using HttpResponseMessage resp = await _client.SendAsync(req);
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        await _cache.Received(1).InvalidateAsync(77L, "de");
    }

    [Theory]
    [InlineData("valid", false, false, false)]
    [InlineData("not-a-ulid", false, false, false)]
    [InlineData("dup", false, false, false)]
    public void GatewayCaller_TenantHeaderEdgeCases_FailClosed(string mode, bool expectedAdmin, bool expectedService, bool expectedSeesAll)
    {
        DefaultHttpContext ctx = new();
        ctx.Request.Headers["X-User-Id"] = Ulid.NewUlid().ToString();
        if (mode == "valid")
            ctx.Request.Headers["X-Tenant-Id"] = _tenantA.ToString();
        else if (mode == "not-a-ulid")
            ctx.Request.Headers["X-Tenant-Id"] = "invalid-ulid";
        else
        {
            ctx.Request.Headers.Append("X-Tenant-Id", _tenantA.ToString());
            ctx.Request.Headers.Append("X-Tenant-Id", _tenantB.ToString());
        }

        GatewayCaller caller = GatewayCaller.From(ctx.Request);
        caller.IsPlatformAdmin.Should().Be(expectedAdmin);
        caller.IsServiceCall.Should().Be(expectedService);
        caller.SeesEveryTenant.Should().Be(expectedSeesAll);
        caller.MaySee(_tenantB).Should().BeFalse();
        if (mode == "valid")
            caller.MaySee(_tenantA).Should().BeTrue();
        else
            caller.TenantId.Should().BeNull();
    }
}
