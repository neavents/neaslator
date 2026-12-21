using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using MassTransit;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Neaslator.Domain.Entities;
using Neaslator.Domain.Enums;
using Neaslator.Features.Admin;
using Neaslator.Features.QualityUpgrade;
using Neaslator.Features.RetryFailedTranslations;
using Neaslator.Features.TranslateMenu;
using Neaslator.Infrastructure.Cache;
using Neaslator.Infrastructure.Providers;
using Neaslator.Persistence;
using NSubstitute;
using StackExchange.Redis;

namespace Neaslator.Tests.Hardening.Pillar2;

/// <summary>
/// High-precision boundary and telemetry unit tests targeting every branch, limit,
/// ordering clause, clock timestamp, and SaveChanges ordering across modified endpoints
/// and DistributedTranslationLock.
/// </summary>
public sealed class ModifiedFilesMutationKillTests
{
    private sealed class SaveCountInterceptor : SaveChangesInterceptor
    {
        public int SaveCount { get; private set; }
        public List<string> Events { get; } = [];

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            SaveCount++;
            Events.Add("save");
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class AutoAdvancingTimeProvider(DateTimeOffset start, TimeSpan step) : TimeProvider
    {
        private DateTimeOffset _now = start;
        private long _ticks = start.UtcTicks;

        public override DateTimeOffset GetUtcNow() => _now;
        public override long GetTimestamp() => _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _now = _now.Add(step);
            Interlocked.Add(ref _ticks, step.Ticks);
            callback(state);
            return Substitute.For<ITimer>();
        }
    }

    private static async Task<(int Status, string Body)> ExecAsync(IResult result)
    {
        IServiceProvider sp = new ServiceCollection().AddLogging().BuildServiceProvider();
        DefaultHttpContext ctx = new() { RequestServices = sp };
        await using MemoryStream ms = new();
        ctx.Response.Body = ms;
        await result.ExecuteAsync(ctx);
        ms.Position = 0;
        using StreamReader r = new(ms);
        return (ctx.Response.StatusCode, await r.ReadToEndAsync());
    }

    [Fact]
    public async Task RetryEndpoint_FlushesOutboxAfterPublish_PopulatesAllCommandFields_AndWiresRoute()
    {
        DateTimeOffset fixedNow = new(2026, 11, 23, 14, 30, 0, TimeSpan.Zero);
        FakeTimeProvider clock = new(fixedNow);
        SaveCountInterceptor interceptor = new();
        string dbName = $"retry-kill-{Guid.NewGuid():N}";

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddDbContext<NeaslatorDbContext>(o =>
            o.UseInMemoryDatabase(dbName).AddInterceptors(interceptor));
        builder.Services.AddSingleton<TimeProvider>(clock);

        List<StartTranslationCommand> published = [];
        IPublishEndpoint publisher = Substitute.For<IPublishEndpoint>();
        publisher.Publish(Arg.Any<StartTranslationCommand>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                interceptor.Events.Add("publish");
                published.Add(ci.ArgAt<StartTranslationCommand>(0));
                return Task.CompletedTask;
            });
        builder.Services.AddSingleton(publisher);
        Neaslator.ServiceDefaults.NeaslatorServiceRegistration.AddNeaslatorFeatureHandlers(builder.Services);

        await using WebApplication app = builder.Build();
        RetryEndpoint.Map(app.MapGroup("/"));
        await app.StartAsync();

        Ulid menuId = Ulid.NewUlid(), ownerId = Ulid.NewUlid(), tenantId = Ulid.NewUlid();
        using (IServiceScope seed = app.Services.CreateScope())
        {
            NeaslatorDbContext db = seed.ServiceProvider.GetRequiredService<NeaslatorDbContext>();
            db.MenuPublishSnapshots.Add(new MenuPublishSnapshot
            {
                MenuId = menuId, OwnerId = ownerId, TenantId = tenantId, SnapshotJson = "{\"Sections\":[]}", PublishedAt = fixedNow
            });
            await db.SaveChangesAsync();
        }
        interceptor.Events.Clear();

        HttpClient client = app.GetTestClient();
        using HttpRequestMessage req = new(HttpMethod.Post, $"/translate/v1/menu/{menuId}/retry")
        {
            Content = new StringContent(JsonSerializer.Serialize(new RetryTranslationRequest("de", "Bistro", "French")), Encoding.UTF8, "application/json")
        };
        req.Headers.Add("X-User-Id", Ulid.NewUlid().ToString());
        req.Headers.Add("X-Tenant-Id", tenantId.ToString());
        req.Headers.Add("X-Org-Role", GatewayCaller.OwnerRole);
        req.Headers.Add("X-Entitlements", GatewayCaller.QrSmartMenuFeature);

        HttpResponseMessage resp = await client.SendAsync(req);
        resp.StatusCode.Should().Be(HttpStatusCode.Accepted);
        string body = await resp.Content.ReadAsStringAsync();
        body.Should().Contain(menuId.ToString()).And.Contain("retry_scheduled");

        interceptor.Events.Should().Equal("publish", "save");
        published.Should().ContainSingle();
        published[0].MenuId.Should().Be(menuId);
        published[0].OwnerId.Should().Be(ownerId);
        published[0].TenantId.Should().Be(tenantId);
        published[0].SourceLanguageCode.Should().Be("de");
        published[0].VenueType.Should().Be("Bistro");
        published[0].CuisineType.Should().Be("French");
        published[0].TriggeredAt.Should().Be(fixedNow);
    }

    [Fact]
    public async Task RetryEndpoint_ValidationRejectsControlCharsAndBlankInEveryField()
    {
        await using NeaslatorDbContext db = new(new DbContextOptionsBuilder<NeaslatorDbContext>()
            .UseInMemoryDatabase($"retry-val-{Guid.NewGuid():N}").Options);
        IPublishEndpoint pub = Substitute.For<IPublishEndpoint>();
        GatewayCaller caller = new(null, true, false);
        string id = Ulid.NewUlid().ToString();

        (await ExecAsync(await RetryEndpoint.HandleAsync("bad-id", new("tr", "Cafe", "Tea"), caller, db, pub, CancellationToken.None))).Status.Should().Be(400);
        (await ExecAsync(await RetryEndpoint.HandleAsync(id, new("", "Cafe", "Tea"), caller, db, pub, CancellationToken.None))).Status.Should().Be(400);
        (await ExecAsync(await RetryEndpoint.HandleAsync(id, new("tr\n", "Cafe", "Tea"), caller, db, pub, CancellationToken.None))).Status.Should().Be(400);
        (await ExecAsync(await RetryEndpoint.HandleAsync(id, new("tr", "  ", "Tea"), caller, db, pub, CancellationToken.None))).Status.Should().Be(400);
        (await ExecAsync(await RetryEndpoint.HandleAsync(id, new("tr", "Cafe\0", "Tea"), caller, db, pub, CancellationToken.None))).Status.Should().Be(400);
        (await ExecAsync(await RetryEndpoint.HandleAsync(id, new("tr", "Cafe", ""), caller, db, pub, CancellationToken.None))).Status.Should().Be(400);
        (await ExecAsync(await RetryEndpoint.HandleAsync(id, new("tr", "Cafe", "Tea\x07"), caller, db, pub, CancellationToken.None))).Status.Should().Be(400);
    }

    [Fact]
    public async Task AdminEndpoints_GetJobs_AndGetDlq_RespectLimitsOrderingAnd80CharBoundary()
    {
        DateTimeOffset now = new(2026, 11, 23, 12, 0, 0, TimeSpan.Zero);
        FakeTimeProvider clock = new(now);
        await using NeaslatorDbContext db = new(new DbContextOptionsBuilder<NeaslatorDbContext>()
            .UseInMemoryDatabase($"admin-limits-{Guid.NewGuid():N}").Options);

        // Seed 60 snapshots -> GetJobs takes top 50 descending, GetDlq takes top 25 descending
        for (int i = 0; i < 60; i++)
        {
            db.MenuPublishSnapshots.Add(new MenuPublishSnapshot
            {
                MenuId = Ulid.NewUlid(),
                OwnerId = Ulid.NewUlid(),
                TenantId = Ulid.NewUlid(),
                SnapshotJson = "{\"Sections\":[]}",
                PublishedAt = now.AddMinutes(i)
            });
        }

        // Seed 60 degraded entries + 2 primary entries -> degraded takes top 50 ascending by UpdatedAt; 80 vs 81 preview truncation
        db.TranslationMemory.Add(new TranslationMemoryEntry
        {
            SourceHash = 1L, NormalizedSourceText = "Primary", SourceLanguageCode = "tr", TargetLanguageCode = "en",
            TranslatedText = "P", ProviderTier = TranslationProviderTier.Primary, ProviderName = "deepseek",
            CreatedAt = now, UpdatedAt = now
        });

        string exact80 = new('x', 80);
        string over81 = new string('y', 80) + "Z";
        db.TranslationMemory.Add(new TranslationMemoryEntry
        {
            SourceHash = 2L, NormalizedSourceText = exact80, SourceLanguageCode = "tr", TargetLanguageCode = "en",
            TranslatedText = "D80", ProviderTier = TranslationProviderTier.Secondary, ProviderName = "gemini",
            CreatedAt = now, UpdatedAt = now.AddMinutes(-100)
        });
        db.TranslationMemory.Add(new TranslationMemoryEntry
        {
            SourceHash = 3L, NormalizedSourceText = over81, SourceLanguageCode = "tr", TargetLanguageCode = "de",
            TranslatedText = "D81", ProviderTier = TranslationProviderTier.Degraded, ProviderName = "openai",
            CreatedAt = now, UpdatedAt = now.AddMinutes(-99)
        });

        for (int i = 0; i < 55; i++)
        {
            db.TranslationMemory.Add(new TranslationMemoryEntry
            {
                SourceHash = 100L + i, NormalizedSourceText = $"Deg-{i}", SourceLanguageCode = "tr", TargetLanguageCode = "fr",
                TranslatedText = "D", ProviderTier = TranslationProviderTier.Degraded, ProviderName = "openai",
                CreatedAt = now, UpdatedAt = now.AddMinutes(i)
            });
        }
        await db.SaveChangesAsync();

        GatewayCaller admin = new(null, true, false);
        (int jStatus, string jBody) = await ExecAsync(await NeaslatorAdminEndpoints.GetJobsAsync(
            admin, db, new ProviderHealthRegistry(clock), new QualityUpgradeTracker(clock), CancellationToken.None));
        jStatus.Should().Be(200);
        using JsonDocument jDoc = JsonDocument.Parse(jBody);
        jDoc.RootElement.GetProperty("pendingDegradedCount").GetInt64().Should().Be(57);
        jDoc.RootElement.GetProperty("totalMemoryEntries").GetInt64().Should().Be(58);
        JsonElement recentSnaps = jDoc.RootElement.GetProperty("recentSnapshots");
        recentSnaps.GetArrayLength().Should().Be(50);
        recentSnaps[0].GetProperty("publishedAt").GetDateTimeOffset().Should().Be(now.AddMinutes(59));

        (int dStatus, string dBody) = await ExecAsync(await NeaslatorAdminEndpoints.GetDlqAsync(admin, db, CancellationToken.None));
        dStatus.Should().Be(200);
        using JsonDocument dDoc = JsonDocument.Parse(dBody);
        dDoc.RootElement.GetProperty("degradedCount").GetInt64().Should().Be(57);
        JsonElement degEntries = dDoc.RootElement.GetProperty("degradedEntries");
        degEntries.GetArrayLength().Should().Be(50);
        degEntries[0].GetProperty("preview").GetString().Should().Be(exact80);
        degEntries[1].GetProperty("preview").GetString().Should().HaveLength(80).And.NotContain("Z");
        JsonElement recentMenus = dDoc.RootElement.GetProperty("recentMenus");
        recentMenus.GetArrayLength().Should().Be(25);
        recentMenus[0].GetProperty("publishedAt").GetDateTimeOffset().Should().Be(now.AddMinutes(59));
    }

    [Fact]
    public async Task AdminEndpoints_RetryDlq_FlushesOutboxAfterPublish_AndHandlesMissingAndInvalid()
    {
        DateTimeOffset fixedNow = new(2026, 11, 23, 15, 0, 0, TimeSpan.Zero);
        FakeTimeProvider clock = new(fixedNow);
        SaveCountInterceptor interceptor = new();
        await using NeaslatorDbContext db = new(new DbContextOptionsBuilder<NeaslatorDbContext>()
            .UseInMemoryDatabase($"admin-dlq-retry-{Guid.NewGuid():N}")
            .AddInterceptors(interceptor)
            .Options);

        Ulid menuId = Ulid.NewUlid(), ownerId = Ulid.NewUlid(), tenantId = Ulid.NewUlid();
        db.MenuPublishSnapshots.Add(new MenuPublishSnapshot
        {
            MenuId = menuId, OwnerId = ownerId, TenantId = tenantId, SnapshotJson = "{\"Sections\":[]}", PublishedAt = fixedNow
        });
        await db.SaveChangesAsync();
        interceptor.Events.Clear();

        List<StartTranslationCommand> published = [];
        IPublishEndpoint pub = Substitute.For<IPublishEndpoint>();
        pub.Publish(Arg.Any<StartTranslationCommand>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                interceptor.Events.Add("publish");
                published.Add(ci.ArgAt<StartTranslationCommand>(0));
                return Task.CompletedTask;
            });

        GatewayCaller admin = new(null, true, false);
        (await ExecAsync(await NeaslatorAdminEndpoints.RetryDlqMenuAsync("bad", admin, db, pub, clock, CancellationToken.None))).Status.Should().Be(400);
        (await ExecAsync(await NeaslatorAdminEndpoints.RetryDlqMenuAsync(Ulid.NewUlid().ToString(), admin, db, pub, clock, CancellationToken.None))).Status.Should().Be(404);

        (int status, string body) = await ExecAsync(await NeaslatorAdminEndpoints.RetryDlqMenuAsync(menuId.ToString(), admin, db, pub, clock, CancellationToken.None));
        status.Should().Be(202);
        body.Should().Contain(menuId.ToString()).And.Contain("retry_scheduled");

        interceptor.Events.Should().Equal("publish", "save");
        published.Should().ContainSingle();
        published[0].IgnorePreviousSnapshot.Should().BeTrue();
        published[0].SourceLanguageCode.Should().Be("tr");
        published[0].VenueType.Should().Be("Restaurant");
        published[0].CuisineType.Should().Be("General");
        published[0].TriggeredAt.Should().Be(fixedNow);
    }

    [Fact]
    public async Task AdminEndpoints_PurgeCache_L1AllBatching257Keys_AndL1EntryTrim_ExecuteAccurately()
    {
        await using NeaslatorDbContext db = new(new DbContextOptionsBuilder<NeaslatorDbContext>()
            .UseInMemoryDatabase($"admin-purge-{Guid.NewGuid():N}").Options);
        ITranslationCache cache = Substitute.For<ITranslationCache>();

        List<RedisKey> keys = Enumerable.Range(0, 257).Select(i => (RedisKey)$"neaslator:t:{i}:tr").ToList();
        async IAsyncEnumerable<RedisKey> EnumerateKeys()
        {
            foreach (RedisKey k in keys)
            {
                yield return k;
                await Task.CompletedTask;
            }
        }

        EndPoint ep = new DnsEndPoint("localhost", 6379);
        IServer server = Substitute.For<IServer>();
        server.KeysAsync(Arg.Any<int>(), Arg.Any<RedisValue>(), Arg.Any<int>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CommandFlags>())
            .Returns(_ => EnumerateKeys());

        IDatabase redis = Substitute.For<IDatabase>();
        redis.KeyDeleteAsync(Arg.Any<RedisKey[]>(), Arg.Any<CommandFlags>())
            .Returns(ci => Task.FromResult<long>(ci.ArgAt<RedisKey[]>(0).Length));

        IConnectionMultiplexer garnet = Substitute.For<IConnectionMultiplexer>();
        garnet.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(redis);
        garnet.GetEndPoints(Arg.Any<bool>()).Returns([ep]);
        garnet.GetServer(ep, Arg.Any<object?>()).Returns(server);

        GatewayCaller admin = new(null, true, false);
        (int sAll, string bAll) = await ExecAsync(await NeaslatorAdminEndpoints.PurgeCacheAsync(
            new PurgeCacheRequest("  L1_ALL  "), admin, db, cache, garnet, CancellationToken.None));
        sAll.Should().Be(200);
        bAll.Should().Contain("\"purgedL1Keys\":257");
        await redis.Received(1).KeyDeleteAsync(Arg.Is<RedisKey[]>(a => a.Length == 256), Arg.Any<CommandFlags>());
        await redis.Received(1).KeyDeleteAsync(Arg.Is<RedisKey[]>(a => a.Length == 1), Arg.Any<CommandFlags>());

        // l1_entry trims whitespace on targetLanguageCode and defaults SourceHash
        (int sEntry, string bEntry) = await ExecAsync(await NeaslatorAdminEndpoints.PurgeCacheAsync(
            new PurgeCacheRequest("l1_entry", 555L, "  de  "), admin, db, cache, garnet, CancellationToken.None));
        sEntry.Should().Be(200);
        bEntry.Should().Contain("\"purgedL1Keys\":1");
        await cache.Received(1).InvalidateAsync(555L, "de");
    }

    [Fact]
    public async Task DistributedTranslationLock_ActivityTelemetryMetricsAndCancellation_VerifiedWithTimeProvider()
    {
        List<Activity> activities = [];
        using ActivityListener actListener = new()
        {
            ShouldListenTo = s => s.Name == "Neaslator.Lock",
            Sample = (ref _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activities.Add
        };
        ActivitySource.AddActivityListener(actListener);

        List<string> metricNames = [];
        using MeterListener meterListener = new();
        meterListener.InstrumentPublished = (inst, listener) =>
        {
            if (inst.Meter.Name == "Neaslator")
                listener.EnableMeasurementEvents(inst);
        };
        meterListener.SetMeasurementEventCallback<long>((inst, _, _, _) => metricNames.Add(inst.Name));
        meterListener.Start();

        // 1. Acquired first attempt
        IDatabase dbAcq = Substitute.For<IDatabase>();
        dbAcq.StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), TimeSpan.FromSeconds(30), When.NotExists).Returns(true);
        IConnectionMultiplexer gAcq = Substitute.For<IConnectionMultiplexer>();
        gAcq.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(dbAcq);

        DistributedTranslationLock lockAcq = new(gAcq, new AutoAdvancingTimeProvider(new(2026, 11, 23, 12, 0, 0, TimeSpan.Zero), TimeSpan.FromSeconds(5)));
        LockResult r1 = await lockAcq.TryAcquireAsync(111L, "tr", CancellationToken.None);
        r1.Outcome.Should().Be(LockOutcome.Acquired);
        r1.LockKey.Should().Be("neaslator:lock:111:tr");

        // 2. Peer resolves after 2 polls (10s elapsed) -> WaitMs recorded
        int gets = 0;
        IDatabase dbPeer = Substitute.For<IDatabase>();
        dbPeer.StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), When.NotExists).Returns(false);
        dbPeer.StringGetAsync((RedisKey)"neaslator:t:222:en", Arg.Any<CommandFlags>())
            .Returns(_ => ++gets >= 2 ? (RedisValue)"cached-peer" : RedisValue.Null);
        IConnectionMultiplexer gPeer = Substitute.For<IConnectionMultiplexer>();
        gPeer.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(dbPeer);

        DistributedTranslationLock lockPeer = new(gPeer, new AutoAdvancingTimeProvider(new(2026, 11, 23, 12, 0, 0, TimeSpan.Zero), TimeSpan.FromSeconds(5)));
        LockResult r2 = await lockPeer.TryAcquireAsync(222L, "en", CancellationToken.None);
        r2.Outcome.Should().Be(LockOutcome.ResolvedByPeer);
        r2.CachedValue.Should().Be("cached-peer");

        // 3. Exact 45s timeout forced acquisition (step 15s -> ticks 15, 30, 45 -> exits < 45 loop)
        IDatabase dbForce = Substitute.For<IDatabase>();
        dbForce.StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), TimeSpan.FromSeconds(30), When.NotExists).Returns(false);
        dbForce.StringGetAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>()).Returns(RedisValue.Null);
        IConnectionMultiplexer gForce = Substitute.For<IConnectionMultiplexer>();
        gForce.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(dbForce);

        DistributedTranslationLock lockForce = new(gForce, new AutoAdvancingTimeProvider(new(2026, 11, 23, 12, 0, 0, TimeSpan.Zero), TimeSpan.FromSeconds(15)));
        LockResult r3 = await lockForce.TryAcquireAsync(333L, "de", CancellationToken.None);
        r3.Outcome.Should().Be(LockOutcome.ForcedAcquisition);
        await dbForce.Received(1).StringSetAsync((RedisKey)"neaslator:lock:333:de", Arg.Any<RedisValue>(), TimeSpan.FromSeconds(30), When.Always);

        // 4. Cancellation honored immediately inside poll loop
        using CancellationTokenSource cts = new();
        cts.Cancel();
        Func<Task> cancelled = () => lockForce.TryAcquireAsync(444L, "fr", cts.Token);
        await cancelled.Should().ThrowAsync<OperationCanceledException>();

        activities.Should().Contain(a => (string?)a.GetTagItem("neaslator.lock.outcome") == "acquired");
        activities.Should().Contain(a => (string?)a.GetTagItem("neaslator.lock.outcome") == "resolved_by_peer"
                                      && Convert.ToDouble(a.GetTagItem("neaslator.lock.wait_duration_ms")) >= 10000d);
        activities.Should().Contain(a => (string?)a.GetTagItem("neaslator.lock.outcome") == "forced_acquisition"
                                      && Convert.ToDouble(a.GetTagItem("neaslator.lock.wait_duration_ms")) >= 45000d);
        metricNames.Should().Contain("neaslator.lock.acquired_total")
            .And.Contain("neaslator.lock.waited_total")
            .And.Contain("neaslator.lock.forced_total");
    }
}
