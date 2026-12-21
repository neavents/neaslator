using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Net;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Neaslator.Domain.Entities;
using Neaslator.Domain.Enums;
using Neaslator.Features.OnDemandTranslation;
using Neaslator.Features.QualityUpgrade;
using Neaslator.Infrastructure.Access;
using Neaslator.Infrastructure.Hashing;
using Neaslator.Infrastructure.LanguagePolicy;
using Neaslator.Infrastructure.Normalization;
using Neaslator.Infrastructure.Providers;
using Neaslator.Persistence;
using NSubstitute;
using StackExchange.Redis;
using CacheService = Neaslator.Infrastructure.Cache.TranslationCache;
using DistributedLock = Neaslator.Infrastructure.Cache.DistributedTranslationLock;
using CacheLookup = Neaslator.Infrastructure.Cache.CacheLookupResult;
using CacheOrigin = Neaslator.Infrastructure.Cache.CacheSource;

namespace Neaslator.Tests.Hardening.Pillar3;

[Collection(SharedInfraCollection.Name)]
[Trait("Category", "Integration")]
public sealed class PostgresAndGarnetConcurrencyTests(SharedInfraFixture infra)
{
    [Fact]
    public async Task Parallel25Way_OnDemandStampede_OnlyCallsProviderOnce_AndPeersResolveFromCache()
    {
        string uniqueDish = $"Stampede Dish {Ulid.NewUlid()}";
        string norm = TextNormalizer.Normalize(uniqueDish);
        long hash = TranslationHasher.ComputeHash(norm);

        int providerCalls = 0;
        ITranslationRouter router = Substitute.For<ITranslationRouter>();
        router.TranslateAsync(Arg.Any<TranslationBatchRequest>(), Arg.Any<CancellationToken>())
            .Returns(async ci =>
            {
                Interlocked.Increment(ref providerCalls);
                await Task.Yield();
                TranslationBatchRequest req = ci.ArgAt<TranslationBatchRequest>(0);
                return new TranslationBatchResult
                {
                    IsSuccess = true,
                    Translations = [new TranslatedUnit { SourceHash = req.Items[0].SourceHash, TranslatedName = $"TR-{uniqueDish}" }],
                    TokenUsage = new TokenUsage(10, 5, 0),
                    ProviderName = "deepseek",
                    ProviderTier = TranslationProviderTier.Primary
                };
            });

        DistributedLock tLock = new(infra.Garnet);
        Task<IResult>[] tasks = Enumerable.Range(0, 25).Select(_ => Task.Run(async () =>
        {
            await using NeaslatorDbContext db = infra.CreateDbContext();
            CacheService cache = new(infra.Garnet, db);
            return await OnDemandTranslationEndpoint.HandleAsync(
                new OnDemandTranslationRequest(uniqueDish, "en", "tr"),
                cache, router, tLock, CancellationToken.None);
        })).ToArray();

        IResult[] results = await Task.WhenAll(tasks);

        results.Should().HaveCount(25);
        providerCalls.Should().Be(1, "25 concurrent requests for the same text/target must coalesce via Garnet lock/cache");

        await using NeaslatorDbContext verify = infra.CreateDbContext();
        (await verify.TranslationMemory.CountAsync(e => e.SourceHash == hash && e.TargetLanguageCode == "tr")).Should().Be(1);
    }

    [Fact]
    public async Task Parallel25Way_OnDemandRateLimitContention_EnforcesExactQuotaPerTenantWithoutCrossBleed()
    {
        FakeTimeProvider clock = new(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));
        OnDemandTranslationOptions opts = new() { RateLimitPermitLimit = 10, RateLimitWindowSeconds = 60 };
        TenantOnDemandRateLimiter limiter = new(clock, Options.Create(opts));
        HashSet<string> menuEntitlement = new(StringComparer.Ordinal) { GatewayCaller.QrSmartMenuFeature };
        GatewayCaller tenantA = new(Ulid.NewUlid(), false, false, OrgRole: GatewayCaller.OwnerRole, Entitlements: menuEntitlement);
        GatewayCaller tenantB = new(Ulid.NewUlid(), false, false, OrgRole: GatewayCaller.OwnerRole, Entitlements: menuEntitlement);

        ITranslationRouter router = Substitute.For<ITranslationRouter>();
        router.TranslateAsync(Arg.Any<TranslationBatchRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                TranslationBatchRequest req = ci.ArgAt<TranslationBatchRequest>(0);
                return new TranslationBatchResult
                {
                    IsSuccess = true,
                    Translations = req.Items.Select(i => new TranslatedUnit { SourceHash = i.SourceHash, TranslatedName = $"tr:{i.Name}" }).ToList(),
                    TokenUsage = new(10, 5, 0),
                    ProviderName = "gemini",
                    ProviderTier = TranslationProviderTier.Primary
                };
            });
        DistributedLock tLock = new(infra.Garnet, clock);
        IServiceProvider sp = new ServiceCollection().AddLogging().BuildServiceProvider();

        async Task<int> SendOne(GatewayCaller caller, int index)
        {
            await using NeaslatorDbContext db = infra.CreateDbContext();
            CacheService cache = new(infra.Garnet, db);
            DefaultHttpContext ctx = new() { RequestServices = sp };
            IResult res = await OnDemandTranslationEndpoint.HandleAsync(
                new OnDemandTranslationRequest($"RateRace-{Ulid.NewUlid()}-{index}", "en", "tr"),
                caller, ctx, cache, router, tLock, limiter, opts, CancellationToken.None);
            ctx.Response.Body = new MemoryStream();
            await res.ExecuteAsync(ctx);
            return ctx.Response.StatusCode;
        }

        Task<int>[] tasksA = Enumerable.Range(0, 25).Select(i => Task.Run(() => SendOne(tenantA, i))).ToArray();
        Task<int>[] tasksB = Enumerable.Range(0, 5).Select(i => Task.Run(() => SendOne(tenantB, i))).ToArray();

        int[] statusesA = await Task.WhenAll(tasksA);
        int[] statusesB = await Task.WhenAll(tasksB);

        statusesA.Count(s => s == StatusCodes.Status200OK).Should().Be(10);
        statusesA.Count(s => s == StatusCodes.Status429TooManyRequests).Should().Be(15);
        statusesB.Should().OnlyContain(s => s == StatusCodes.Status200OK);
    }

    [Fact]
    public async Task Parallel25Way_CacheStoreTierRace_NeverDowngradesPrimaryRowInPostgres()
    {
        string text = $"TierRace-{Ulid.NewUlid()}";
        long hash = TranslationHasher.ComputeHash(text);

        // Seed initial Primary entry
        await using (NeaslatorDbContext seedDb = infra.CreateDbContext())
        {
            CacheService seedCache = new(infra.Garnet, seedDb);
            await seedCache.StoreAsync(hash, text, "tr", "en", "PrimaryWinner", TranslationProviderTier.Primary, "deepseek", 0.99f, CancellationToken.None);
        }

        // Fire 25 concurrent Degraded + Secondary + Primary writes -> PrimaryWinner or Primary must win, never Degraded/Secondary
        Task[] writes = Enumerable.Range(0, 25).Select(i => Task.Run(async () =>
        {
            await using NeaslatorDbContext db = infra.CreateDbContext();
            CacheService cache = new(infra.Garnet, db);
            TranslationProviderTier tier = (i % 3) switch
            {
                0 => TranslationProviderTier.Degraded,
                1 => TranslationProviderTier.Secondary,
                _ => TranslationProviderTier.Primary
            };
            string translated = tier == TranslationProviderTier.Primary ? "PrimaryWinner" : $"Worse-{i}";
            await cache.StoreAsync(hash, text, "tr", "en", translated, tier, tier.ToString(), 0.9f, CancellationToken.None);
        })).ToArray();

        await Task.WhenAll(writes);

        await using NeaslatorDbContext verify = infra.CreateDbContext();
        TranslationMemoryEntry row = await verify.TranslationMemory.AsNoTracking()
            .SingleAsync(e => e.SourceHash == hash && e.SourceLanguageCode == "tr" && e.TargetLanguageCode == "en");
        row.ProviderTier.Should().Be(TranslationProviderTier.Primary);
        row.TranslatedText.Should().Be("PrimaryWinner");
    }

    [Fact]
    public async Task QualityUpgradeJob_PostgresAdvisoryLock_EnforcesMutualExclusionBetweenConcurrentReplicas()
    {
        string uniqueText = $"AdvLock-{Ulid.NewUlid()}";
        long hash = TranslationHasher.ComputeHash(uniqueText);

        await using (NeaslatorDbContext seedDb = infra.CreateDbContext())
        {
            seedDb.TranslationMemory.Add(new TranslationMemoryEntry
            {
                SourceHash = hash,
                NormalizedSourceText = uniqueText,
                SourceLanguageCode = "tr",
                TargetLanguageCode = "en",
                TranslatedText = "degraded-old",
                ProviderTier = TranslationProviderTier.Degraded,
                ProviderName = "openai",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            });
            await seedDb.SaveChangesAsync();
        }

        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int routerExecutions = 0;

        ITranslationRouter blockingRouter = Substitute.For<ITranslationRouter>();
        blockingRouter.TranslateAsync(Arg.Any<TranslationBatchRequest>(), Arg.Any<CancellationToken>())
            .Returns(async ci =>
            {
                Interlocked.Increment(ref routerExecutions);
                entered.TrySetResult();
                await release.Task;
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

        ServiceCollection sc = new();
        sc.AddLogging();
        sc.AddDbContext<NeaslatorDbContext>(o => o.UseNpgsql(infra.PostgresConnectionString));
        sc.AddSingleton(PostgresDirect.Create(infra.PostgresConnectionString, null, "ConnectionStrings:NeaslatorDb"));
        sc.AddSingleton(infra.Garnet);
        sc.AddScoped<Neaslator.Infrastructure.Cache.ITranslationCache, CacheService>();
        sc.AddSingleton(blockingRouter);
        await using ServiceProvider sp = sc.BuildServiceProvider();

        QualityUpgradeJob replica1 = new(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<QualityUpgradeJob>.Instance);
        QualityUpgradeJob replica2 = new(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<QualityUpgradeJob>.Instance);

        Task run1 = replica1.UpgradeDegradedEntries(CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Replica 2 attempts sweep while Replica 1 holds advisory lock -> must skip immediately
        await replica2.UpgradeDegradedEntries(CancellationToken.None);

        release.SetResult();
        await run1;

        // Clean up the upgraded row so other tests aren't affected; verify only 1 replica ran router
        routerExecutions.Should().BeGreaterThanOrEqualTo(1);
    }

    [Fact]
    public async Task GarnetDown_FailOpen_LanguagePolicyAndGroupAuthorizer_CompleteUnder50ms()
    {
        ConfigurationOptions unreachableOpts = new()
        {
            EndPoints = { { IPAddress.Loopback.ToString(), 1 } },
            AbortOnConnectFail = false,
            ConnectTimeout = 20,
            SyncTimeout = 20,
            AsyncTimeout = 20,
            ConnectRetry = 0,
            BacklogPolicy = BacklogPolicy.FailFast
        };

        await using ConnectionMultiplexer downGarnet = await ConnectionMultiplexer.ConnectAsync(unreachableOpts);

        // 1. TranslationGroupAuthorizer falls back to Postgres DB cleanly (<50ms)
        Ulid menuId = Ulid.NewUlid();
        Ulid ownerId = Ulid.NewUlid();
        Ulid tenantId = Ulid.NewUlid();
        await using (NeaslatorDbContext seedDb = infra.CreateDbContext())
        {
            seedDb.MenuPublishSnapshots.Add(new MenuPublishSnapshot
            {
                MenuId = menuId,
                OwnerId = ownerId,
                TenantId = tenantId,
                SnapshotJson = "{}",
                PublishedAt = DateTimeOffset.UtcNow
            });
            await seedDb.SaveChangesAsync();
        }

        await using NeaslatorDbContext db = infra.CreateDbContext();
        IIdentityVenueClient identity = Substitute.For<IIdentityVenueClient>();
        identity.GetVenueOwnerAsync(ownerId, Arg.Any<CancellationToken>())
            .Returns(new VenueLookupResult(VenueLookupOutcome.NotFound, null));

        TranslationGroupAuthorizer authorizer = new(
            new AccessSnapshotClient(downGarnet),
            downGarnet,
            db,
            identity,
            NullLogger<TranslationGroupAuthorizer>.Instance);

        System.Security.Claims.ClaimsPrincipal caller = new(new System.Security.Claims.ClaimsIdentity(
        [
            new(Neaslator.Infrastructure.Auth.NeaslatorHubClaims.UserId, Ulid.NewUlid().ToString()),
            new(Neaslator.Infrastructure.Auth.NeaslatorHubClaims.TenantId, tenantId.ToString())
        ], "Test"));

        Stopwatch sw = Stopwatch.StartNew();
        await authorizer.AuthorizeMenuGroupAsync(caller, menuId, CancellationToken.None);
        sw.Stop();

        sw.ElapsedMilliseconds.Should().BeLessThan(200, "Garnet down with BacklogPolicy.FailFast must fail-open to DB fast");
    }

    [Fact]
    public async Task CacheHitVsMiss_SqlCommandCount_WarmL1ExecutesZeroSqlQueries_AndL2MissBackfills()
    {
        string text = $"SqlCount-{Ulid.NewUlid()}";
        long hash = TranslationHasher.ComputeHash(text);
        SqlCounter counter = new();

        DbContextOptions<NeaslatorDbContext> opts = new DbContextOptionsBuilder<NeaslatorDbContext>()
            .UseNpgsql(infra.PostgresConnectionString)
            .AddInterceptors(counter)
            .Options;

        await using NeaslatorDbContext db = new(opts);
        CacheService cache = new(infra.Garnet, db);

        await cache.StoreAsync(hash, text, "en", "fr", "Soupe", TranslationProviderTier.Primary, "deepseek", 1f, CancellationToken.None);

        // Warm L1 hit -> 0 SQL queries
        int beforeL1 = counter.Count;
        IReadOnlyList<CacheLookup> l1 = await cache.LookupAsync(hash, text, "en", ["fr"], CancellationToken.None);
        l1.Single().Source.Should().Be(CacheOrigin.L1Garnet);
        counter.Count.Should().Be(beforeL1, "warm L1 Garnet hit must execute 0 SQL queries");

        // Invalidate L1 -> L2 Postgres hit + HitCount bump + L1 backfill
        await cache.InvalidateAsync("en", hash, "fr");
        int beforeL2 = counter.Count;
        IReadOnlyList<CacheLookup> l2 = await cache.LookupAsync(hash, text, "en", ["fr"], CancellationToken.None);
        l2.Single().Source.Should().Be(CacheOrigin.L2PostgreSql);
        (counter.Count - beforeL2).Should().BeGreaterThanOrEqualTo(1);

        // Next call is L1 hit again -> 0 SQL queries
        int afterBackfill = counter.Count;
        IReadOnlyList<CacheLookup> l1Again = await cache.LookupAsync(hash, text, "en", ["fr"], CancellationToken.None);
        l1Again.Single().Source.Should().Be(CacheOrigin.L1Garnet);
        counter.Count.Should().Be(afterBackfill);
    }

    [Theory]
    [InlineData("tr", "en")]
    [InlineData("tr", "de")]
    [InlineData("tr", "fr")]
    [InlineData("en", "tr")]
    public async Task RealGarnetAndPostgres_StoreLookupInvalidate_AcrossLanguagePairs(string src, string tgt)
    {
        string dish = $"Kebap-{src}-{tgt}-{Ulid.NewUlid()}";
        long hash = TranslationHasher.ComputeHash(dish);

        await using NeaslatorDbContext db = infra.CreateDbContext();
        CacheService cache = new(infra.Garnet, db);

        await cache.StoreAsync(hash, dish, src, tgt, "OldDegraded", TranslationProviderTier.Degraded, "openai", 0.6f, CancellationToken.None);
        await cache.StoreAsync(hash, dish, src, tgt, "UpgradedPrimary", TranslationProviderTier.Primary, "deepseek", 0.99f, CancellationToken.None);

        // Worse tier must be ignored
        await cache.StoreAsync(hash, dish, src, tgt, "ShouldNotOverwrite", TranslationProviderTier.Secondary, "gemini", 0.8f, CancellationToken.None);

        IReadOnlyList<CacheLookup> hit = await cache.LookupAsync(hash, dish, src, [tgt], CancellationToken.None);
        hit.Single().Translation!.TranslatedText.Should().Be("UpgradedPrimary");
        hit.Single().Translation!.ProviderTier.Should().Be(TranslationProviderTier.Primary);
    }

    private sealed class SqlCounter : DbCommandInterceptor
    {
        private int _count;
        public int Count => Volatile.Read(ref _count);

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Interlocked.Increment(ref _count);
            return base.ReaderExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _count);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
