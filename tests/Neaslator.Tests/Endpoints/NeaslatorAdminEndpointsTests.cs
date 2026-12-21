using System.Text.Json;
using FluentAssertions;
using MassTransit;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Neaslator.Domain.Entities;
using Neaslator.Domain.Enums;
using Neaslator.Features.Admin;
using Neaslator.Features.OnDemandTranslation;
using Neaslator.Features.ProviderHealth;
using Neaslator.Features.QualityUpgrade;
using Neaslator.Features.TranslateMenu;
using Neaslator.Features.TranslationMemoryStats;
using Neaslator.Infrastructure.Cache;
using Neaslator.Infrastructure.Providers;
using Neaslator.Persistence;
using NSubstitute;
using Polly;
using StackExchange.Redis;

namespace Neaslator.Tests.Endpoints;

public sealed class NeaslatorAdminEndpointsTests : IDisposable
{
    private readonly NeaslatorDbContext _db;
    private readonly FakeClock _clock = new(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));
    private static readonly IServiceProvider Services = new ServiceCollection().AddLogging().BuildServiceProvider();

    public NeaslatorAdminEndpointsTests()
    {
        DbContextOptions<NeaslatorDbContext> options = new DbContextOptionsBuilder<NeaslatorDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        _db = new NeaslatorDbContext(options);
    }

    public void Dispose() => _db.Dispose();

    private static GatewayCaller NonAdminMember => new(Ulid.NewUlid(), IsPlatformAdmin: false, IsServiceCall: false);
    private static GatewayCaller PlatformAdmin => new(null, IsPlatformAdmin: true, IsServiceCall: false);

    private static async Task<(int Status, string Body)> Execute(IResult result)
    {
        DefaultHttpContext ctx = new() { RequestServices = Services };
        using MemoryStream ms = new();
        ctx.Response.Body = ms;
        await result.ExecuteAsync(ctx);
        ms.Position = 0;
        return (ctx.Response.StatusCode, await new StreamReader(ms).ReadToEndAsync());
    }

    [Fact]
    public async Task AllAdminEndpoints_RejectNonPlatformAdminCaller_With403()
    {
        ProviderHealthRegistry health = new(_clock);
        QualityUpgradeTracker tracker = new(_clock);
        IPublishEndpoint publisher = Substitute.For<IPublishEndpoint>();
        ITranslationCache cache = Substitute.For<ITranslationCache>();
        IConnectionMultiplexer garnet = Substitute.For<IConnectionMultiplexer>();

        (await Execute(await NeaslatorAdminEndpoints.GetJobsAsync(NonAdminMember, _db, health, tracker, CancellationToken.None)))
            .Status.Should().Be(StatusCodes.Status403Forbidden);

        (await Execute(await NeaslatorAdminEndpoints.GetDlqAsync(NonAdminMember, _db, CancellationToken.None)))
            .Status.Should().Be(StatusCodes.Status403Forbidden);

        (await Execute(await NeaslatorAdminEndpoints.RetryDlqMenuAsync(Ulid.NewUlid().ToString(), NonAdminMember, _db, publisher, _clock, CancellationToken.None)))
            .Status.Should().Be(StatusCodes.Status403Forbidden);

        (await Execute(await NeaslatorAdminEndpoints.TriggerQualityUpgradeAsync(NonAdminMember, null, tracker, CancellationToken.None)))
            .Status.Should().Be(StatusCodes.Status403Forbidden);

        (await Execute(await NeaslatorAdminEndpoints.PurgeCacheAsync(new PurgeCacheRequest("l1_all"), NonAdminMember, _db, cache, garnet, CancellationToken.None)))
            .Status.Should().Be(StatusCodes.Status403Forbidden);

        (await Execute(await MemoryStatsEndpoint.HandleAsync(NonAdminMember, _db, CancellationToken.None)))
            .Status.Should().Be(StatusCodes.Status403Forbidden);

        await publisher.DidNotReceive().Publish(Arg.Any<StartTranslationCommand>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PlatformAdmin_JobsAndDlqAndRetry_Return200AndPublishRetry()
    {
        Ulid menuId = Ulid.NewUlid();
        Ulid olderMenuId = Ulid.NewUlid();
        Ulid ownerId = Ulid.NewUlid();
        Ulid tenantId = Ulid.NewUlid();

        _db.MenuPublishSnapshots.AddRange(
            new MenuPublishSnapshot
            {
                MenuId = olderMenuId,
                OwnerId = ownerId,
                TenantId = tenantId,
                SnapshotJson = "{}",
                PublishedAt = _clock.GetUtcNow().AddHours(-1)
            },
            new MenuPublishSnapshot
            {
                MenuId = menuId,
                OwnerId = ownerId,
                TenantId = tenantId,
                SnapshotJson = "{}",
                PublishedAt = _clock.GetUtcNow()
            });
        _db.TranslationMemory.AddRange(
            new TranslationMemoryEntry
            {
                SourceHash = 554L,
                NormalizedSourceText = "Ayran",
                SourceLanguageCode = "tr",
                TargetLanguageCode = "en",
                TranslatedText = "Ayran",
                ProviderTier = TranslationProviderTier.Primary,
                ProviderName = "deepseek",
                CreatedAt = _clock.GetUtcNow(),
                UpdatedAt = _clock.GetUtcNow()
            },
            new TranslationMemoryEntry
            {
                SourceHash = 555L,
                NormalizedSourceText = new string('K', 80),
                SourceLanguageCode = "tr",
                TargetLanguageCode = "en",
                TranslatedText = "K80",
                ProviderTier = TranslationProviderTier.Secondary,
                ProviderName = "gemini",
                CreatedAt = _clock.GetUtcNow(),
                UpdatedAt = _clock.GetUtcNow().AddMinutes(5)
            },
            new TranslationMemoryEntry
            {
                SourceHash = 556L,
                NormalizedSourceText = new string('M', 81),
                SourceLanguageCode = "tr",
                TargetLanguageCode = "de",
                TranslatedText = "M81",
                ProviderTier = TranslationProviderTier.Degraded,
                ProviderName = "openai",
                CreatedAt = _clock.GetUtcNow(),
                UpdatedAt = _clock.GetUtcNow()
            });
        await _db.SaveChangesAsync();

        ProviderHealthRegistry health = new(_clock);
        health.Register("deepseek", TranslationProviderTier.Primary, "deepseek-chat", true);
        QualityUpgradeTracker tracker = new(_clock);

        (int jobsStatus, string jobsBody) = await Execute(
            await NeaslatorAdminEndpoints.GetJobsAsync(PlatformAdmin, _db, health, tracker, CancellationToken.None));
        jobsStatus.Should().Be(StatusCodes.Status200OK);
        using (JsonDocument doc = JsonDocument.Parse(jobsBody))
        {
            doc.RootElement.GetProperty("pendingDegradedCount").GetInt64().Should().Be(2);
            doc.RootElement.GetProperty("totalMemoryEntries").GetInt64().Should().Be(3);
            doc.RootElement.GetProperty("providers").GetArrayLength().Should().Be(1);
            JsonElement snaps = doc.RootElement.GetProperty("recentSnapshots");
            snaps.GetArrayLength().Should().Be(2);
            snaps[0].GetProperty("menuId").GetString().Should().Be(menuId.ToString());
        }

        (int dlqStatus, string dlqBody) = await Execute(
            await NeaslatorAdminEndpoints.GetDlqAsync(PlatformAdmin, _db, CancellationToken.None));
        dlqStatus.Should().Be(StatusCodes.Status200OK);
        dlqBody.Should().NotContain("Ayran");
        using (JsonDocument dlqDoc = JsonDocument.Parse(dlqBody))
        {
            dlqDoc.RootElement.GetProperty("degradedCount").GetInt64().Should().Be(2);
            dlqDoc.RootElement.GetProperty("degradedByProvider").GetArrayLength().Should().Be(2);
            dlqDoc.RootElement.GetProperty("recentMenus")[0].GetProperty("menuId").GetString().Should().Be(menuId.ToString());
            JsonElement entries = dlqDoc.RootElement.GetProperty("degradedEntries");
            entries.GetArrayLength().Should().Be(2);
            entries[0].GetProperty("sourceHash").GetInt64().Should().Be(556L);
            entries[0].GetProperty("preview").GetString()!.Length.Should().Be(80);
            entries[1].GetProperty("preview").GetString()!.Length.Should().Be(80);
            entries[0].GetProperty("preview").GetString().Should().Be(new string('M', 80));
            entries[1].GetProperty("preview").GetString().Should().Be(new string('K', 80));
        }

        IPublishEndpoint publisher = Substitute.For<IPublishEndpoint>();
        (int retryStatus, _) = await Execute(
            await NeaslatorAdminEndpoints.RetryDlqMenuAsync(menuId.ToString(), PlatformAdmin, _db, publisher, _clock, CancellationToken.None));
        retryStatus.Should().Be(StatusCodes.Status202Accepted);
        await publisher.Received(1).Publish(
            Arg.Is<StartTranslationCommand>(c => c.MenuId == menuId && c.IgnorePreviousSnapshot && c.TriggeredAt == _clock.GetUtcNow()),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PlatformAdmin_CachePurge_L1Entry_InvalidatesSpecificKey()
    {
        ITranslationCache cache = Substitute.For<ITranslationCache>();
        IConnectionMultiplexer garnet = Substitute.For<IConnectionMultiplexer>();

        (int status, string body) = await Execute(
            await NeaslatorAdminEndpoints.PurgeCacheAsync(
                new PurgeCacheRequest("l1_entry", SourceHash: 42L, TargetLanguageCode: "fr"),
                PlatformAdmin, _db, cache, garnet, CancellationToken.None));

        status.Should().Be(StatusCodes.Status200OK);
        body.Should().Contain("\"purgedL1Keys\":1");
        await cache.Received(1).InvalidateAsync(42L, "fr");

        // Invalid mode and missing params for l1_entry return 400
        (await Execute(await NeaslatorAdminEndpoints.PurgeCacheAsync(
            new PurgeCacheRequest("l1_entry"), PlatformAdmin, _db, cache, garnet, CancellationToken.None)))
            .Status.Should().Be(StatusCodes.Status400BadRequest);
        (await Execute(await NeaslatorAdminEndpoints.PurgeCacheAsync(
            new PurgeCacheRequest("l1_entry", SourceHash: 42L, TargetLanguageCode: " "), PlatformAdmin, _db, cache, garnet, CancellationToken.None)))
            .Status.Should().Be(StatusCodes.Status400BadRequest);
        (await Execute(await NeaslatorAdminEndpoints.PurgeCacheAsync(
            new PurgeCacheRequest("unknown_mode"), PlatformAdmin, _db, cache, garnet, CancellationToken.None)))
            .Status.Should().Be(StatusCodes.Status400BadRequest);

        // Retry with invalid ULID -> 400; missing snapshot -> 404
        IPublishEndpoint pub = Substitute.For<IPublishEndpoint>();
        (await Execute(await NeaslatorAdminEndpoints.RetryDlqMenuAsync("not-ulid", PlatformAdmin, _db, pub, _clock, CancellationToken.None)))
            .Status.Should().Be(StatusCodes.Status400BadRequest);
        (await Execute(await NeaslatorAdminEndpoints.RetryDlqMenuAsync(Ulid.NewUlid().ToString(), PlatformAdmin, _db, pub, _clock, CancellationToken.None)))
            .Status.Should().Be(StatusCodes.Status404NotFound);
    }

    [Fact]
    public async Task PlatformAdmin_TriggerQualityUpgrade_RunsJobAndReturnsSnapshot()
    {
        ITranslationRouter router = Substitute.For<ITranslationRouter>();
        ITranslationCache cache = Substitute.For<ITranslationCache>();
        QualityUpgradeTracker tracker = new(_clock);

        IServiceProvider sp = Substitute.For<IServiceProvider>();
        sp.GetService(typeof(NeaslatorDbContext)).Returns(_db);
        sp.GetService(typeof(ITranslationRouter)).Returns(router);
        sp.GetService(typeof(ITranslationCache)).Returns(cache);
        IServiceScope scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(sp);
        IServiceScopeFactory sf = Substitute.For<IServiceScopeFactory>();
        sf.CreateScope().Returns(scope);

        QualityUpgradeJob job = new(sf, Substitute.For<ILogger<QualityUpgradeJob>>(), _clock, tracker);

        (int missingStatus, _) = await Execute(
            await NeaslatorAdminEndpoints.TriggerQualityUpgradeAsync(PlatformAdmin, null, tracker, CancellationToken.None));
        missingStatus.Should().Be(StatusCodes.Status503ServiceUnavailable);

        (int okStatus, string body) = await Execute(
            await NeaslatorAdminEndpoints.TriggerQualityUpgradeAsync(PlatformAdmin, job, tracker, CancellationToken.None));
        okStatus.Should().Be(StatusCodes.Status200OK);
        body.Should().Contain("\"isRunning\":false");
    }

    [Fact]
    public async Task PlatformAdmin_CachePurge_L1All_ScansAndDeletesKeys()
    {
        ITranslationCache cache = Substitute.For<ITranslationCache>();
        IConnectionMultiplexer garnet = Substitute.For<IConnectionMultiplexer>();
        IDatabase redisDb = Substitute.For<IDatabase>();
        IServer server = Substitute.For<IServer>();
        System.Net.EndPoint ep = new System.Net.DnsEndPoint("localhost", 6379);

        garnet.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(redisDb);
        garnet.GetEndPoints(Arg.Any<bool>()).Returns([ep]);
        garnet.GetServer(ep, Arg.Any<object?>()).Returns(server);
        List<RedisKey> keys = Enumerable.Range(0, 257).Select(i => new RedisKey($"neaslator:t:{i}:fr")).ToList();
        server.KeysAsync(Arg.Any<int>(), Arg.Any<RedisValue>(), Arg.Any<int>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CommandFlags>())
            .Returns(ToAsyncEnumerable(keys));
        redisDb.KeyDeleteAsync(Arg.Any<RedisKey[]>(), Arg.Any<CommandFlags>())
            .Returns(ci => ci.ArgAt<RedisKey[]>(0).Length);

        (int status, string body) = await Execute(
            await NeaslatorAdminEndpoints.PurgeCacheAsync(
                new PurgeCacheRequest("l1_all"), PlatformAdmin, _db, cache, garnet, CancellationToken.None));

        status.Should().Be(StatusCodes.Status200OK);
        body.Should().Contain("\"purgedL1Keys\":257");
    }

    [Fact]
    public async Task PlatformAdmin_CachePurge_DegradedDb_DeletesOnlyDegradedRowsAndInvalidatesL1()
    {
        ITranslationCache cache = Substitute.For<ITranslationCache>();
        IConnectionMultiplexer garnet = Substitute.For<IConnectionMultiplexer>();

        using var conn = new Microsoft.Data.Sqlite.SqliteConnection("DataSource=:memory:");
        await conn.OpenAsync();
        await using var sqliteDb = new NeaslatorDbContext(new DbContextOptionsBuilder<NeaslatorDbContext>().UseSqlite(conn).Options);
        await sqliteDb.Database.EnsureCreatedAsync();
        sqliteDb.TranslationMemory.AddRange(
            new TranslationMemoryEntry
            {
                SourceHash = 10L,
                NormalizedSourceText = "Primary Dish",
                SourceLanguageCode = "tr",
                TargetLanguageCode = "en",
                TranslatedText = "Primary Dish",
                ProviderTier = TranslationProviderTier.Primary,
                ProviderName = "deepseek",
                CreatedAt = _clock.GetUtcNow(),
                UpdatedAt = _clock.GetUtcNow()
            },
            new TranslationMemoryEntry
            {
                SourceHash = 20L,
                NormalizedSourceText = "Fallback Dish",
                SourceLanguageCode = "tr",
                TargetLanguageCode = "de",
                TranslatedText = "Fallback Dish",
                ProviderTier = TranslationProviderTier.Secondary,
                ProviderName = "gemini",
                CreatedAt = _clock.GetUtcNow(),
                UpdatedAt = _clock.GetUtcNow()
            });
        await sqliteDb.SaveChangesAsync();

        (int status, string body) = await Execute(
            await NeaslatorAdminEndpoints.PurgeCacheAsync(
                new PurgeCacheRequest("degraded_db"), PlatformAdmin, sqliteDb, cache, garnet, CancellationToken.None));

        status.Should().Be(StatusCodes.Status200OK);
        body.Should().Contain("\"purgedL1Keys\":1");
        body.Should().Contain("\"purgedDbEntries\":1");
        await cache.Received(1).InvalidateAsync("tr", 20L, "de");
        await cache.DidNotReceive().InvalidateAsync("tr", 10L, "en");
        (await sqliteDb.TranslationMemory.CountAsync()).Should().Be(1);
    }

    private static async IAsyncEnumerable<RedisKey> ToAsyncEnumerable(IEnumerable<RedisKey> keys)
    {
        foreach (RedisKey k in keys)
            yield return k;
        await Task.CompletedTask;
    }

    [Fact]
    public async Task MinimalApiRouteMappings_AdminHealthAndOnDemand_WireAndEnforceContracts()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        string dbName = Guid.NewGuid().ToString();
        builder.Services.AddDbContext<NeaslatorDbContext>(o => o.UseInMemoryDatabase(dbName));
        builder.Services.AddSingleton<TimeProvider>(_clock);
        builder.Services.AddSingleton(new ProviderHealthRegistry(_clock));
        builder.Services.AddSingleton(new QualityUpgradeTracker(_clock));

        ITranslationProvider mockProvider = Substitute.For<ITranslationProvider>();
        mockProvider.ProviderName.Returns("deepseek");
        mockProvider.Tier.Returns(TranslationProviderTier.Primary);
        mockProvider.IsHealthyAsync(Arg.Any<CancellationToken>()).Returns(true);
        builder.Services.AddSingleton<IReadOnlyList<ProviderRegistration>>(
            [new ProviderRegistration { Provider = mockProvider, Pipeline = ResiliencePipeline<TranslationBatchResult>.Empty }]);

        ITranslationCache mockCache = Substitute.For<ITranslationCache>();
        mockCache.LookupAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns([new CacheLookupResult("tr", new CachedTranslation("Corba", TranslationProviderTier.Primary, 1f, "Soup"), CacheSource.L1Garnet)]);
        builder.Services.AddSingleton(mockCache);
        ITranslationRouter mockRouter = Substitute.For<ITranslationRouter>();
        mockRouter.TranslateAsync(Arg.Any<TranslationBatchRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                TranslationBatchRequest req = ci.ArgAt<TranslationBatchRequest>(0);
                return new TranslationBatchResult
                {
                    IsSuccess = true,
                    Translations = req.Items.Select(x => new TranslatedUnit { SourceHash = x.SourceHash, TranslatedName = "Up" }).ToList(),
                    TokenUsage = new TokenUsage(1, 1, 0),
                    ProviderName = "deepseek",
                    ProviderTier = TranslationProviderTier.Primary
                };
            });
        builder.Services.AddSingleton(mockRouter);
        IDatabase redisDb = Substitute.For<IDatabase>();
        redisDb.StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<When>()).Returns(true);
        redisDb.ScriptEvaluateAsync(Arg.Any<string>(), Arg.Any<RedisKey[]>(), Arg.Any<RedisValue[]>(), Arg.Any<CommandFlags>()).Returns(RedisResult.Create(1));
        IConnectionMultiplexer garnet = Substitute.For<IConnectionMultiplexer>();
        garnet.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(redisDb);
        builder.Services.AddSingleton(garnet);
        builder.Services.AddSingleton(new DistributedTranslationLock(garnet));
        builder.Services.Configure<OnDemandTranslationOptions>(o => { o.MaxTextLength = 50; o.RateLimitPermitLimit = 10; });
        builder.Services.AddSingleton<TenantOnDemandRateLimiter>();
        builder.Services.AddSingleton(Substitute.For<IPublishEndpoint>());
        builder.Services.AddHostedService(sp =>
            new QualityUpgradeJob(sp.GetRequiredService<IServiceScopeFactory>(), Substitute.For<ILogger<QualityUpgradeJob>>(), _clock, sp.GetRequiredService<QualityUpgradeTracker>()));
        Neaslator.ServiceDefaults.NeaslatorServiceRegistration.AddNeaslatorFeatureHandlers(builder.Services);

        await using WebApplication app = builder.Build();
        RouteGroupBuilder api = app.MapGroup("/");
        NeaslatorAdminEndpoints.Map(api);
        ProviderHealthEndpoint.Map(api);
        OnDemandTranslationEndpoint.Map(api);
        await app.StartAsync();

        Ulid seededMenu = Ulid.NewUlid();
        using (IServiceScope seedScope = app.Services.CreateScope())
        {
            NeaslatorDbContext seedDb = seedScope.ServiceProvider.GetRequiredService<NeaslatorDbContext>();
            seedDb.MenuPublishSnapshots.Add(new MenuPublishSnapshot
            {
                MenuId = seededMenu,
                OwnerId = Ulid.NewUlid(),
                TenantId = Ulid.NewUlid(),
                SnapshotJson = "{}",
                PublishedAt = _clock.GetUtcNow()
            });
            seedDb.TranslationMemory.Add(new TranslationMemoryEntry
            {
                SourceHash = 777L,
                NormalizedSourceText = "Kebap",
                SourceLanguageCode = "tr",
                TargetLanguageCode = "en",
                TranslatedText = "Kebab",
                ProviderTier = TranslationProviderTier.Degraded,
                ProviderName = "openai",
                CreatedAt = _clock.GetUtcNow(),
                UpdatedAt = _clock.GetUtcNow()
            });
            await seedDb.SaveChangesAsync();
        }

        HttpClient client = app.GetTestClient();

        // Non-admin member gets 403 on every admin route
        using HttpRequestMessage jobsDenied = new(HttpMethod.Get, "/translate/v1/admin/jobs");
        jobsDenied.Headers.Add("X-User-Id", Ulid.NewUlid().ToString());
        jobsDenied.Headers.Add("X-Tenant-Id", Ulid.NewUlid().ToString());
        jobsDenied.Headers.Add("X-Account-Role", "owner");
        (await client.SendAsync(jobsDenied)).StatusCode.Should().Be(System.Net.HttpStatusCode.Forbidden);

        // Platform admin gets 200 on admin routes
        using HttpRequestMessage jobsAdmin = new(HttpMethod.Get, "/translate/v1/admin/jobs");
        jobsAdmin.Headers.Add("X-User-Id", Ulid.NewUlid().ToString());
        jobsAdmin.Headers.Add("X-Account-Role", "platform_admin");
        (await client.SendAsync(jobsAdmin)).StatusCode.Should().Be(System.Net.HttpStatusCode.OK);

        using HttpRequestMessage dlqAdmin = new(HttpMethod.Get, "/translate/v1/admin/dlq");
        dlqAdmin.Headers.Add("X-User-Id", Ulid.NewUlid().ToString());
        dlqAdmin.Headers.Add("X-Account-Role", "platform_admin");
        (await client.SendAsync(dlqAdmin)).StatusCode.Should().Be(System.Net.HttpStatusCode.OK);

        using HttpRequestMessage dlqRetryAdmin = new(HttpMethod.Post, $"/translate/v1/admin/dlq/{seededMenu}/retry");
        dlqRetryAdmin.Headers.Add("X-User-Id", Ulid.NewUlid().ToString());
        dlqRetryAdmin.Headers.Add("X-Account-Role", "platform_admin");
        (await client.SendAsync(dlqRetryAdmin)).StatusCode.Should().Be(System.Net.HttpStatusCode.Accepted);

        using HttpRequestMessage upgradeRunAdmin = new(HttpMethod.Post, "/translate/v1/admin/quality-upgrade/run");
        upgradeRunAdmin.Headers.Add("X-User-Id", Ulid.NewUlid().ToString());
        upgradeRunAdmin.Headers.Add("X-Account-Role", "platform_admin");
        HttpResponseMessage upgResp = await client.SendAsync(upgradeRunAdmin);
        upgResp.StatusCode.Should().Be(System.Net.HttpStatusCode.OK);
        (await upgResp.Content.ReadAsStringAsync()).Should().Contain("\"lastUpgraded\":1");

        using HttpRequestMessage purgeAdmin = new(HttpMethod.Post, "/translate/v1/admin/cache/purge")
        {
            Content = new StringContent("{\"mode\":\"l1_entry\",\"sourceHash\":1,\"targetLanguageCode\":\"tr\"}", System.Text.Encoding.UTF8, "application/json")
        };
        purgeAdmin.Headers.Add("X-User-Id", Ulid.NewUlid().ToString());
        purgeAdmin.Headers.Add("X-Account-Role", "platform_admin");
        (await client.SendAsync(purgeAdmin)).StatusCode.Should().Be(System.Net.HttpStatusCode.OK);

        // Provider health route
        (await client.GetAsync("/translate/v1/providers/health")).StatusCode.Should().Be(System.Net.HttpStatusCode.OK);

        // On-demand route: 413 on oversized text, 200 on valid
        using HttpRequestMessage tooBig = new(HttpMethod.Post, "/translate/v1/on-demand")
        {
            Content = new StringContent(JsonSerializer.Serialize(new OnDemandTranslationRequest(new string('X', 51), "en", "tr")), System.Text.Encoding.UTF8, "application/json")
        };
        (await client.SendAsync(tooBig)).StatusCode.Should().Be(System.Net.HttpStatusCode.RequestEntityTooLarge);

        using HttpRequestMessage okReq = new(HttpMethod.Post, "/translate/v1/on-demand")
        {
            Content = new StringContent(JsonSerializer.Serialize(new OnDemandTranslationRequest("Soup", "en", "tr")), System.Text.Encoding.UTF8, "application/json")
        };
        (await client.SendAsync(okReq)).StatusCode.Should().Be(System.Net.HttpStatusCode.OK);
    }

    private sealed class FakeClock(DateTimeOffset initial) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => initial;
    }
}
