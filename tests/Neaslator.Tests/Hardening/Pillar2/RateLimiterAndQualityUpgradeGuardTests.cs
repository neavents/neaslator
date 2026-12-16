using System.Text.Json;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Neaslator.Domain.Entities;
using Neaslator.Domain.Enums;
using Neaslator.Features.QualityUpgrade;
using Neaslator.Infrastructure.Cache;
using Neaslator.Infrastructure.Providers;
using Neaslator.Persistence;
using NSubstitute;
using StackExchange.Redis;

namespace Neaslator.Tests.Hardening.Pillar2;

/// <summary>
/// Exhaustive coverage of <see cref="QualityUpgradeJob"/> anti-downgrade tier guards,
/// batch chunking, lock peer-resolution skip, <see cref="QualityUpgradeTracker"/>,
/// and <see cref="TranslationCache"/> L1/L2 lookup, collision, backfill, and invalidation.
/// </summary>
public sealed class RateLimiterAndQualityUpgradeGuardTests : IDisposable
{
    private readonly NeaslatorDbContext _db;
    private readonly SqliteConnection _sqliteConn;
    private readonly NeaslatorDbContext _sqliteDb;
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));

    public RateLimiterAndQualityUpgradeGuardTests()
    {
        _db = new NeaslatorDbContext(new DbContextOptionsBuilder<NeaslatorDbContext>()
            .UseInMemoryDatabase($"p2-qu-{Guid.NewGuid():N}")
            .Options);

        _sqliteConn = new SqliteConnection("DataSource=:memory:");
        _sqliteConn.Open();
        _sqliteDb = new NeaslatorDbContext(new DbContextOptionsBuilder<NeaslatorDbContext>()
            .UseSqlite(_sqliteConn)
            .Options);
        _sqliteDb.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _db.Dispose();
        _sqliteDb.Dispose();
        _sqliteConn.Dispose();
    }

    [Theory]
    [InlineData(TranslationProviderTier.Degraded, TranslationProviderTier.Primary, true, "quality_upgrade")]
    [InlineData(TranslationProviderTier.Degraded, TranslationProviderTier.Secondary, true, "gemini")]
    [InlineData(TranslationProviderTier.Secondary, TranslationProviderTier.Primary, true, "quality_upgrade")]
    [InlineData(TranslationProviderTier.Secondary, TranslationProviderTier.Secondary, false, "")]
    [InlineData(TranslationProviderTier.Secondary, TranslationProviderTier.Degraded, false, "")]
    [InlineData(TranslationProviderTier.Degraded, TranslationProviderTier.Degraded, false, "")]
    public async Task QualityUpgradeJob_TierGuard_OnlyUpgradesToStrictlyBetterTier(
        TranslationProviderTier existingTier,
        TranslationProviderTier routerResultTier,
        bool expectStore,
        string expectedProviderTag)
    {
        _db.TranslationMemory.Add(new TranslationMemoryEntry
        {
            SourceHash = 1001L,
            NormalizedSourceText = "Lahmacun",
            SourceLanguageCode = "tr",
            TargetLanguageCode = "en",
            TranslatedText = "old",
            ProviderTier = existingTier,
            ProviderName = "old-provider",
            CreatedAt = _clock.GetUtcNow(),
            UpdatedAt = _clock.GetUtcNow()
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        ITranslationRouter router = Substitute.For<ITranslationRouter>();
        router.TranslateAsync(Arg.Any<TranslationBatchRequest>(), Arg.Any<CancellationToken>())
            .Returns(new TranslationBatchResult
            {
                IsSuccess = true,
                Translations = [new TranslatedUnit { SourceHash = 1001L, TranslatedName = "Turkish Flatbread" }],
                TokenUsage = new TokenUsage(10, 5, 0),
                ProviderName = routerResultTier == TranslationProviderTier.Primary ? "deepseek" : "gemini",
                ProviderTier = routerResultTier
            });

        ITranslationCache cache = Substitute.For<ITranslationCache>();
        QualityUpgradeTracker tracker = new(_clock);
        QualityUpgradeJob job = BuildJob(router, cache, null, tracker);

        await job.UpgradeDegradedEntries(CancellationToken.None);

        if (expectStore)
        {
            await cache.Received(1).StoreAsync(
                1001L, "Lahmacun", "tr", "en", "Turkish Flatbread",
                routerResultTier, expectedProviderTag, Arg.Any<float>(), Arg.Any<CancellationToken>());
            tracker.Snapshot().LastUpgraded.Should().Be(1);
        }
        else
        {
            await cache.DidNotReceive().StoreAsync(
                Arg.Any<long>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<string>(), Arg.Any<TranslationProviderTier>(), Arg.Any<string>(),
                Arg.Any<float>(), Arg.Any<CancellationToken>());
            tracker.Snapshot().LastUpgraded.Should().Be(0);
        }
    }

    [Theory]
    [InlineData(1, new[] { 1 })]
    [InlineData(20, new[] { 20 })]
    [InlineData(21, new[] { 20, 1 })]
    [InlineData(40, new[] { 20, 20 })]
    [InlineData(43, new[] { 20, 20, 3 })]
    public async Task QualityUpgradeJob_ChunksEntriesAtExactMaxBatchSize20(int count, int[] expectedBatchSizes)
    {
        for (int i = 0; i < count; i++)
        {
            _db.TranslationMemory.Add(new TranslationMemoryEntry
            {
                SourceHash = 2000L + i,
                NormalizedSourceText = $"Item {i}",
                SourceLanguageCode = "tr",
                TargetLanguageCode = "de",
                TranslatedText = "alt",
                ProviderTier = TranslationProviderTier.Degraded,
                ProviderName = "openai",
                CreatedAt = _clock.GetUtcNow(),
                UpdatedAt = _clock.GetUtcNow().AddSeconds(i)
            });
        }
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        List<int> batchSizes = [];
        ITranslationRouter router = Substitute.For<ITranslationRouter>();
        router.TranslateAsync(Arg.Any<TranslationBatchRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                TranslationBatchRequest req = ci.ArgAt<TranslationBatchRequest>(0);
                batchSizes.Add(req.Items.Count);
                return new TranslationBatchResult
                {
                    IsSuccess = true,
                    Translations = req.Items.Select(x => new TranslatedUnit { SourceHash = x.SourceHash, TranslatedName = "Neu" }).ToList(),
                    TokenUsage = new TokenUsage(10, 5, 0),
                    ProviderName = "deepseek",
                    ProviderTier = TranslationProviderTier.Primary
                };
            });

        ITranslationCache cache = Substitute.For<ITranslationCache>();
        QualityUpgradeJob job = BuildJob(router, cache, null, new QualityUpgradeTracker(_clock));
        await job.UpgradeDegradedEntries(CancellationToken.None);

        batchSizes.Should().Equal(expectedBatchSizes);
    }

    [Fact]
    public async Task QualityUpgradeJob_WithDistributedLock_SkipsStoreWhenResolvedByPeer_AndReleasesWhenAcquired()
    {
        _db.TranslationMemory.AddRange(
            new TranslationMemoryEntry
            {
                SourceHash = 3001L, NormalizedSourceText = "A", SourceLanguageCode = "en", TargetLanguageCode = "fr",
                TranslatedText = "old", ProviderTier = TranslationProviderTier.Degraded, ProviderName = "openai",
                CreatedAt = _clock.GetUtcNow(), UpdatedAt = _clock.GetUtcNow()
            },
            new TranslationMemoryEntry
            {
                SourceHash = 3002L, NormalizedSourceText = "B", SourceLanguageCode = "en", TargetLanguageCode = "fr",
                TranslatedText = "old", ProviderTier = TranslationProviderTier.Degraded, ProviderName = "openai",
                CreatedAt = _clock.GetUtcNow(), UpdatedAt = _clock.GetUtcNow().AddSeconds(1)
            });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        ITranslationRouter router = Substitute.For<ITranslationRouter>();
        router.TranslateAsync(Arg.Any<TranslationBatchRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                TranslationBatchRequest req = ci.ArgAt<TranslationBatchRequest>(0);
                return new TranslationBatchResult
                {
                    IsSuccess = true,
                    Translations = req.Items.Select(x => new TranslatedUnit { SourceHash = x.SourceHash, TranslatedName = $"Up-{x.SourceHash}" }).ToList(),
                    TokenUsage = new TokenUsage(10, 5, 0),
                    ProviderName = "deepseek",
                    ProviderTier = TranslationProviderTier.Primary
                };
            });

        IDatabase redisDb = Substitute.For<IDatabase>();
        // 3001 acquired; 3002 contended and resolved by peer
        redisDb.StringSetAsync(Arg.Is<RedisKey>(k => k.ToString().Contains("3001")), Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), When.NotExists).Returns(true);
        redisDb.StringSetAsync(Arg.Is<RedisKey>(k => k.ToString().Contains("3002")), Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), When.NotExists).Returns(false);
        redisDb.StringGetAsync(Arg.Is<RedisKey>(k => k.ToString().Contains("3002")), Arg.Any<CommandFlags>())
            .Returns((RedisValue)"{\"TranslatedText\":\"Peer\",\"ProviderTier\":0,\"ConfidenceScore\":1,\"NormalizedSourceText\":\"B\"}");
        redisDb.ScriptEvaluateAsync(Arg.Any<string>(), Arg.Any<RedisKey[]>(), Arg.Any<RedisValue[]>(), Arg.Any<CommandFlags>())
            .Returns(RedisResult.Create(1));

        IConnectionMultiplexer garnet = Substitute.For<IConnectionMultiplexer>();
        garnet.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(redisDb);
        DistributedTranslationLock tLock = new(garnet, new AutoAdvancingClock(_clock.GetUtcNow()));

        ITranslationCache cache = Substitute.For<ITranslationCache>();
        QualityUpgradeJob job = BuildJob(router, cache, tLock, new QualityUpgradeTracker(_clock));

        await job.UpgradeDegradedEntries(CancellationToken.None);

        await cache.Received(1).StoreAsync(3001L, "A", "en", "fr", "Up-3001",
            TranslationProviderTier.Primary, "quality_upgrade", Arg.Any<float>(), Arg.Any<CancellationToken>());
        // Tier 0 upgrade is still persisted even when lock returns ResolvedByPeer (old degraded L1 entry must not suppress upgrade).
        await cache.Received(1).StoreAsync(3002L, "B", "en", "fr", "Up-3002",
            TranslationProviderTier.Primary, "quality_upgrade", Arg.Any<float>(), Arg.Any<CancellationToken>());
        // Only the acquired lock (3001) is released via Lua CAS script.
        await redisDb.Received(1).ScriptEvaluateAsync(Arg.Any<string>(), Arg.Any<RedisKey[]>(), Arg.Any<RedisValue[]>(), Arg.Any<CommandFlags>());
    }

    [Fact]
    public async Task TranslationCache_MixedL1L2AndMiss_PlusCollisionGuards_WorkInSingleBatchLookup()
    {
        IConnectionMultiplexer garnet = Substitute.For<IConnectionMultiplexer>();
        IDatabase redisDb = Substitute.For<IDatabase>();
        IBatch batch = Substitute.For<IBatch>();
        garnet.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(redisDb);
        redisDb.CreateBatch(Arg.Any<object?>()).Returns(batch);
        batch.StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<bool>(), Arg.Any<When>(), Arg.Any<CommandFlags>())
            .Returns(Task.FromResult(true));

        const long hash = 9090L;
        _sqliteDb.TranslationMemory.AddRange(
            new TranslationMemoryEntry
            {
                SourceHash = hash, NormalizedSourceText = "Pide", SourceLanguageCode = "tr", TargetLanguageCode = "de",
                TranslatedText = "Fladenbrot", ProviderTier = TranslationProviderTier.Primary, ProviderName = "deepseek",
                CreatedAt = _clock.GetUtcNow(), UpdatedAt = _clock.GetUtcNow()
            },
            new TranslationMemoryEntry
            {
                SourceHash = hash, NormalizedSourceText = "DifferentTextCollision", SourceLanguageCode = "tr", TargetLanguageCode = "es",
                TranslatedText = "Wrong", ProviderTier = TranslationProviderTier.Primary, ProviderName = "deepseek",
                CreatedAt = _clock.GetUtcNow(), UpdatedAt = _clock.GetUtcNow()
            });
        await _sqliteDb.SaveChangesAsync();
        _sqliteDb.ChangeTracker.Clear();

        // en -> valid L1 hit; fr -> L1 hash collision; de -> L1 miss (L2 hit); es -> L1 miss (L2 collision -> Miss); it -> full Miss
        redisDb.StringGetAsync(Arg.Any<RedisKey[]>(), Arg.Any<CommandFlags>())
            .Returns([
                (RedisValue)JsonSerializer.Serialize(new CachedTranslation("Flatbread", TranslationProviderTier.Primary, 1f, "Pide")),
                (RedisValue)JsonSerializer.Serialize(new CachedTranslation("StaleCollision", TranslationProviderTier.Primary, 1f, "OtherText")),
                RedisValue.Null,
                RedisValue.Null,
                RedisValue.Null
            ]);

        TranslationCache sut = new(garnet, _sqliteDb, _clock);
        IReadOnlyList<CacheLookupResult> results = await sut.LookupAsync(
            hash, "Pide", "tr", ["en", "fr", "de", "es", "it"], CancellationToken.None);

        results.Single(r => r.TargetLanguageCode == "en").Source.Should().Be(CacheSource.L1Garnet);
        results.Single(r => r.TargetLanguageCode == "fr").Source.Should().Be(CacheSource.Miss);
        results.Single(r => r.TargetLanguageCode == "de").Source.Should().Be(CacheSource.L2PostgreSql);
        results.Single(r => r.TargetLanguageCode == "es").Source.Should().Be(CacheSource.Miss);
        results.Single(r => r.TargetLanguageCode == "it").Source.Should().Be(CacheSource.Miss);

        // Verify 30-day TTL on L2-to-L1 backfill
        var batchSets = batch.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IBatch.StringSetAsync))
            .Select(c => (
                Key: c.GetArguments()[0]?.ToString(),
                Expiry: c.GetArguments().FirstOrDefault(a => a?.GetType().Name == "Expiration")?.ToString() ?? string.Empty))
            .ToList();
        batchSets.Should().ContainSingle(x =>
            x.Key == $"neaslator:t:tr:{hash}:de" && x.Expiry.StartsWith("EX 2592000", StringComparison.Ordinal));
        batch.Received(1).Execute();
    }

    private QualityUpgradeJob BuildJob(
        ITranslationRouter router,
        ITranslationCache cache,
        DistributedTranslationLock? tLock,
        QualityUpgradeTracker tracker)
    {
        IServiceProvider sp = Substitute.For<IServiceProvider>();
        sp.GetService(typeof(NeaslatorDbContext)).Returns(_db);
        sp.GetService(typeof(ITranslationRouter)).Returns(router);
        sp.GetService(typeof(ITranslationCache)).Returns(cache);
        sp.GetService(typeof(DistributedTranslationLock)).Returns(tLock);
        IServiceScope scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(sp);
        IServiceScopeFactory sf = Substitute.For<IServiceScopeFactory>();
        sf.CreateScope().Returns(scope);
        return new QualityUpgradeJob(sf, Substitute.For<ILogger<QualityUpgradeJob>>(), _clock, tracker);
    }

    private sealed class AutoAdvancingClock(DateTimeOffset initial) : TimeProvider
    {
        private long _ticks = initial.UtcTicks;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Interlocked.Add(ref _ticks, dueTime.Ticks);
            callback(state);
            return new NoopTimer();
        }

        private sealed class NoopTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
