using System.Diagnostics;
using System.Diagnostics.Metrics;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Neaslator.Domain.Enums;
using Neaslator.Features.OnDemandTranslation;
using Neaslator.Infrastructure.Cache;
using Neaslator.Infrastructure.Hashing;
using Neaslator.Infrastructure.Normalization;
using Neaslator.Infrastructure.Providers;
using Neaslator.Observability;
using NSubstitute;
using StackExchange.Redis;

namespace Neaslator.Tests.Endpoints;

public sealed class OnDemandSecurityTests
{
    private static readonly IServiceProvider Services = new ServiceCollection().AddLogging().BuildServiceProvider();

    private static DistributedTranslationLock AlwaysAcquires()
    {
        IDatabase db = Substitute.For<IDatabase>();
        db.StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<When>())
            .Returns(true);
        db.ScriptEvaluateAsync(Arg.Any<string>(), Arg.Any<RedisKey[]>(), Arg.Any<RedisValue[]>(), Arg.Any<CommandFlags>())
            .Returns((RedisResult)null!);
        IConnectionMultiplexer garnet = Substitute.For<IConnectionMultiplexer>();
        garnet.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(db);
        return new DistributedTranslationLock(garnet);
    }

    private static (ITranslationCache Cache, ITranslationRouter Router) CreateMocks()
    {
        ITranslationCache cache = Substitute.For<ITranslationCache>();
        cache.LookupAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(ci => [new CacheLookupResult(ci.ArgAt<IReadOnlyList<string>>(3)[0], null, CacheSource.Miss)]);

        ITranslationRouter router = Substitute.For<ITranslationRouter>();
        router.TranslateAsync(Arg.Any<TranslationBatchRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                TranslationBatchRequest req = ci.ArgAt<TranslationBatchRequest>(0);
                return new TranslationBatchResult
                {
                    IsSuccess = true,
                    Translations = [new TranslatedUnit { SourceHash = req.Items[0].SourceHash, TranslatedName = "Ceviri" }],
                    TokenUsage = new TokenUsage(10, 5, 0),
                    ProviderName = "deepseek",
                    ProviderTier = TranslationProviderTier.Primary
                };
            });

        return (cache, router);
    }

    private static async Task<(int Status, string Body, string? RetryAfter)> Execute(IResult result, DefaultHttpContext? ctx = null)
    {
        ctx ??= new DefaultHttpContext();
        ctx.RequestServices = Services;
        using MemoryStream stream = new();
        ctx.Response.Body = stream;
        await result.ExecuteAsync(ctx);
        stream.Position = 0;
        string body = await new StreamReader(stream).ReadToEndAsync();
        string? retryAfter = ctx.Response.Headers.RetryAfter.FirstOrDefault();
        return (ctx.Response.StatusCode, body, retryAfter);
    }

    private static GatewayCaller AuthorizedTenant(Ulid? tenantId = null) =>
        new(tenantId ?? Ulid.NewUlid(), IsPlatformAdmin: false, IsServiceCall: false,
            OrgRole: GatewayCaller.OwnerRole,
            Entitlements: new HashSet<string>(StringComparer.Ordinal) { GatewayCaller.QrSmartMenuFeature });

    [Fact]
    public async Task OversizedText_Returns413PayloadTooLarge_BeforeCacheRateLimitOrProvider()
    {
        (ITranslationCache cache, ITranslationRouter router) = CreateMocks();
        FakeClock clock = new(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));
        OnDemandTranslationOptions opts = new() { MaxTextLength = 100, RateLimitPermitLimit = 1 };
        TenantOnDemandRateLimiter limiter = new(clock, Options.Create(opts));
        GatewayCaller tenantA = AuthorizedTenant();

        using ActivityListener al = new()
        {
            ShouldListenTo = s => s.Name == NeaslatorActivitySources.OnDemandName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(al);

        System.Collections.Concurrent.ConcurrentBag<string> recordedMetrics = [];
        using MeterListener ml = new()
        {
            InstrumentPublished = (inst, l) => { if (inst.Meter.Name == "Neaslator") l.EnableMeasurementEvents(inst); }
        };
        ml.SetMeasurementEventCallback<long>((inst, _, _, _) => recordedMetrics.Add(inst.Name));
        ml.Start();

        IResult result = await OnDemandTranslationEndpoint.HandleAsync(
            new OnDemandTranslationRequest(new string('A', 101), "en", "tr"),
            tenantA,
            new DefaultHttpContext(),
            cache,
            router,
            AlwaysAcquires(),
            limiter,
            opts,
            CancellationToken.None);

        (int status, string body, _) = await Execute(result);

        status.Should().Be(StatusCodes.Status413PayloadTooLarge);
        body.Should().Contain("PAYLOAD_TOO_LARGE");
        recordedMetrics.Should().Contain("neaslator.on_demand.payload_rejected_total");
        await cache.DidNotReceive().LookupAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>());
        await router.DidNotReceive().TranslateAsync(Arg.Any<TranslationBatchRequest>(), Arg.Any<CancellationToken>());

        // Rejected 413 must not have consumed Tenant A's rate limit quota.
        IResult validAfter = await OnDemandTranslationEndpoint.HandleAsync(
            new OnDemandTranslationRequest("Soup", "en", "tr"),
            tenantA,
            new DefaultHttpContext(),
            cache,
            router,
            AlwaysAcquires(),
            limiter,
            opts,
            CancellationToken.None);
        (int okStatus, _, _) = await Execute(validAfter);
        okStatus.Should().Be(StatusCodes.Status200OK);
    }

    [Fact]
    public async Task OversizedContentLength_OrMetadataField_Returns413()
    {
        (ITranslationCache cache, ITranslationRouter router) = CreateMocks();
        OnDemandTranslationOptions opts = new() { MaxPayloadBytes = 512, MaxLanguageCodeLength = 10, MaxContextLength = 20 };
        GatewayCaller caller = AuthorizedTenant();

        DefaultHttpContext bigContentCtx = new();
        bigContentCtx.Request.ContentLength = 513;

        IResult r1 = await OnDemandTranslationEndpoint.HandleAsync(
            new OnDemandTranslationRequest("Soup", "en", "tr"),
            caller, bigContentCtx, cache, router, AlwaysAcquires(), null, opts, CancellationToken.None);
        (await Execute(r1)).Status.Should().Be(StatusCodes.Status413PayloadTooLarge);

        // Exact boundary 512 bytes, 100 chars, 10-char lang, 20-char context -> allowed (200)
        OnDemandTranslationOptions exactOpts = new() { MaxPayloadBytes = 512, MaxTextLength = 100, MaxLanguageCodeLength = 10, MaxContextLength = 20 };
        DefaultHttpContext exactCtx = new();
        exactCtx.Request.ContentLength = 512;
        IResult okExact = await OnDemandTranslationEndpoint.HandleAsync(
            new OnDemandTranslationRequest(new string('A', 100), new string('e', 10), new string('t', 10), new string('V', 20), new string('C', 20)),
            caller, exactCtx, cache, router, AlwaysAcquires(), null, exactOpts, CancellationToken.None);
        (await Execute(okExact)).Status.Should().Be(StatusCodes.Status200OK);

        IResult r2 = await OnDemandTranslationEndpoint.HandleAsync(
            new OnDemandTranslationRequest("Soup", "en-very-long-code", "tr"),
            caller, new DefaultHttpContext(), cache, router, AlwaysAcquires(), null, opts, CancellationToken.None);
        (await Execute(r2)).Status.Should().Be(StatusCodes.Status413PayloadTooLarge);

        IResult r2b = await OnDemandTranslationEndpoint.HandleAsync(
            new OnDemandTranslationRequest("Soup", "en", "tr-very-long-code"),
            caller, new DefaultHttpContext(), cache, router, AlwaysAcquires(), null, opts, CancellationToken.None);
        (await Execute(r2b)).Status.Should().Be(StatusCodes.Status413PayloadTooLarge);

        IResult r3 = await OnDemandTranslationEndpoint.HandleAsync(
            new OnDemandTranslationRequest("Soup", "en", "tr", VenueType: new string('V', 21)),
            caller, new DefaultHttpContext(), cache, router, AlwaysAcquires(), null, opts, CancellationToken.None);
        (await Execute(r3)).Status.Should().Be(StatusCodes.Status413PayloadTooLarge);

        IResult r4 = await OnDemandTranslationEndpoint.HandleAsync(
            new OnDemandTranslationRequest("Soup", "en", "tr", CuisineType: new string('C', 21)),
            caller, new DefaultHttpContext(), cache, router, AlwaysAcquires(), null, opts, CancellationToken.None);
        (await Execute(r4)).Status.Should().Be(StatusCodes.Status413PayloadTooLarge);
    }

    [Fact]
    public async Task PerTenantRateLimiter_IsolatesTenants_AndResetsAfterWindow()
    {
        (ITranslationCache cache, ITranslationRouter router) = CreateMocks();
        FakeClock clock = new(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));
        OnDemandTranslationOptions opts = new() { RateLimitPermitLimit = 2, RateLimitWindowSeconds = 60 };
        TenantOnDemandRateLimiter limiter = new(clock, Options.Create(opts));

        GatewayCaller tenantA = AuthorizedTenant();
        GatewayCaller tenantB = AuthorizedTenant();

        for (int i = 0; i < 2; i++)
        {
            DefaultHttpContext ctx = new();
            IResult ok = await OnDemandTranslationEndpoint.HandleAsync(
                new OnDemandTranslationRequest($"Dish {i}", "en", "tr"),
                tenantA, ctx, cache, router, AlwaysAcquires(), limiter, opts, CancellationToken.None);
            (await Execute(ok, ctx)).Status.Should().Be(StatusCodes.Status200OK);
        }

        // Direct limiter check on fresh tenant C verifies Remaining == 1 after 1st of 2 permits
        GatewayCaller tenantC = new(Ulid.NewUlid(), IsPlatformAdmin: false, IsServiceCall: false);
        RateLimitDecision cFirst = limiter.TryAcquire(tenantC);
        cFirst.Allowed.Should().BeTrue();
        cFirst.Remaining.Should().Be(1);

        // Tenant A's 3rd request within window is rejected with 429 + Retry-After.
        DefaultHttpContext limitedCtx = new();
        IResult limited = await OnDemandTranslationEndpoint.HandleAsync(
            new OnDemandTranslationRequest("Dish 2", "en", "tr"),
            tenantA, limitedCtx, cache, router, AlwaysAcquires(), limiter, opts, CancellationToken.None);
        (int limitedStatus, string limitedBody, string? retryAfter) = await Execute(limited, limitedCtx);
        limitedStatus.Should().Be(StatusCodes.Status429TooManyRequests);
        limitedBody.Should().Contain("RATE_LIMIT_EXCEEDED");
        retryAfter.Should().Be("60");

        // Tenant B is completely unaffected!
        DefaultHttpContext bCtx = new();
        IResult bOk = await OnDemandTranslationEndpoint.HandleAsync(
            new OnDemandTranslationRequest("Dish 2", "en", "tr"),
            tenantB, bCtx, cache, router, AlwaysAcquires(), limiter, opts, CancellationToken.None);
        (await Execute(bOk, bCtx)).Status.Should().Be(StatusCodes.Status200OK);

        // Advance FakeClock 30s (half window): still blocked, RetryAfter = 30s
        clock.Advance(TimeSpan.FromSeconds(30));
        DefaultHttpContext halfCtx = new();
        IResult half = await OnDemandTranslationEndpoint.HandleAsync(
            new OnDemandTranslationRequest("Dish 2b", "en", "tr"),
            tenantA, halfCtx, cache, router, AlwaysAcquires(), limiter, opts, CancellationToken.None);
        (int halfStatus, _, string? halfRetry) = await Execute(half, halfCtx);
        halfStatus.Should().Be(StatusCodes.Status429TooManyRequests);
        halfRetry.Should().Be("30");

        // Advance FakeClock another 30s (exact 60s window boundary >= window) -> Tenant A is allowed again.
        clock.Advance(TimeSpan.FromSeconds(30));
        DefaultHttpContext aResetCtx = new();
        IResult aReset = await OnDemandTranslationEndpoint.HandleAsync(
            new OnDemandTranslationRequest("Dish 3", "en", "tr"),
            tenantA, aResetCtx, cache, router, AlwaysAcquires(), limiter, opts, CancellationToken.None);
        (await Execute(aReset, aResetCtx)).Status.Should().Be(StatusCodes.Status200OK);
        limiter.TryAcquire(tenantA).Remaining.Should().Be(0);
    }

    [Fact]
    public void RateLimiter_PartitionKeysAndUnlimitedMode_BehaveDeterministically()
    {
        FakeClock clock = new(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));
        TenantOnDemandRateLimiter unlimited = new(clock, Options.Create(new OnDemandTranslationOptions { RateLimitPermitLimit = 0 }));
        GatewayCaller serviceCaller = new(null, IsPlatformAdmin: false, IsServiceCall: true);
        unlimited.TryAcquire(serviceCaller).Allowed.Should().BeTrue();

        DefaultHttpContext userCtx = new();
        userCtx.Request.Headers["X-User-Id"] = "user-42";
        GatewayCaller noTenantUser = new(null, IsPlatformAdmin: false, IsServiceCall: false);
        TenantOnDemandRateLimiter.PartitionKey(noTenantUser, userCtx.Request).Should().Be("user:user-42");
        TenantOnDemandRateLimiter.PartitionKey(noTenantUser, null).Should().Be("anonymous");
        TenantOnDemandRateLimiter.PartitionKey(serviceCaller, null).Should().Be("service");
    }

    [Fact]
    public async Task OnDemandEndpoint_EmitsExpectedTelemetryOnHitAndProviderSuccess()
    {
        using Activity testScope = new Activity("test-od").Start();
        List<Activity> activities = [];
        using ActivityListener al = new()
        {
            ShouldListenTo = s => s.Name == NeaslatorActivitySources.OnDemandName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a => { if (a.TraceId == testScope.TraceId) lock (activities) activities.Add(a); }
        };
        ActivitySource.AddActivityListener(al);

        System.Collections.Concurrent.ConcurrentBag<(string Name, long Val)> counts = [];
        System.Collections.Concurrent.ConcurrentBag<(string Name, double Val)> hist = [];
        using MeterListener ml = new()
        {
            InstrumentPublished = (inst, l) => { if (inst.Meter.Name == "Neaslator") l.EnableMeasurementEvents(inst); }
        };
        ml.SetMeasurementEventCallback<long>((inst, v, _, _) => counts.Add((inst.Name, v)));
        ml.SetMeasurementEventCallback<double>((inst, v, _, _) => hist.Add((inst.Name, v)));
        ml.Start();

        string uniqueVenue = $"Bakery-{Guid.NewGuid():N}";
        (ITranslationCache missCache, ITranslationRouter router) = CreateMocks();
        await Execute(await OnDemandTranslationEndpoint.HandleAsync(
            new OnDemandTranslationRequest("Baklava", "tr", "en", uniqueVenue, "Turkish"),
            missCache, router, AlwaysAcquires(), CancellationToken.None));

        Activity missAct = activities.Single(a => Equals(a.GetTagItem("neaslator.on_demand.venue_type"), uniqueVenue));
        missAct.GetTagItem("neaslator.on_demand.source_language").Should().Be("tr");
        missAct.GetTagItem("neaslator.on_demand.target_language").Should().Be("en");
        missAct.GetTagItem("neaslator.on_demand.text_length").Should().Be(7);
        missAct.GetTagItem("neaslator.on_demand.venue_type").Should().Be(uniqueVenue);
        missAct.GetTagItem("neaslator.on_demand.cuisine_type").Should().Be("Turkish");
        missAct.GetTagItem("neaslator.on_demand.cache_hit").Should().Be(false);
        missAct.GetTagItem("neaslator.on_demand.source").Should().Be("provider");
        missAct.GetTagItem("neaslator.on_demand.provider").Should().Be("deepseek");
        missAct.GetTagItem("neaslator.on_demand.input_tokens").Should().Be(10);
        missAct.GetTagItem("neaslator.on_demand.output_tokens").Should().Be(5);
        missAct.Events.Select(e => e.Name).Should().Contain("cache_miss");
        counts.Should().Contain(c => c.Name == "neaslator.on_demand.requests_total");
        hist.Should().Contain(h => h.Name == "neaslator.on_demand.latency_seconds");
    }

    private sealed class FakeClock(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }
}
