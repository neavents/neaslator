using System.Diagnostics.Metrics;
using System.Net;
using FluentAssertions;
using MassTransit;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Neavents.Messaging.Contracts.Settings;
using Neaslator.Domain.Entities;
using Neaslator.Domain.Enums;
using Neaslator.Infrastructure.LanguagePolicy;
using Neaslator.Infrastructure.Providers;
using NSubstitute;
using Polly;
using Polly.CircuitBreaker;
using Polly.RateLimiting;
using Polly.Timeout;
using StackExchange.Redis;

namespace Neaslator.Tests.Hardening.Pillar2;

/// <summary>
/// Deep testing for <see cref="TranslationRouter"/> pricing/fallback/health tracking,
/// <see cref="TranslationLanguagePolicy"/>, <see cref="IdentityTranslationLanguagePolicySource"/>,
/// <see cref="TranslationLanguageSettingsChangedConsumer"/>, and domain model bounds.
/// </summary>
public sealed class RouterCostFailoverAndLanguagePolicyTests
{
    private static TranslationBatchRequest BatchReq() => new()
    {
        SourceLanguageCode = "tr",
        TargetLanguageCode = "en",
        VenueType = "Restaurant",
        CuisineType = "Turkish",
        SectionName = "Starters",
        Items = [new TranslationBatchItem { SourceHash = 42L, Name = "Mercimek" }]
    };

    [Theory]
    [InlineData("deepseek", 1_000_000, 1_000_000, 0, 42.0)]
    [InlineData("DEEPSEEK", 1_000_000, 1_000_000, 500_000, 35.0)]
    [InlineData("gemini", 1_000_000, 1_000_000, 0, 50.0)]
    [InlineData("openai", 1_000_000, 1_000_000, 0, 1250.0)]
    [InlineData("anthropic", 1_000_000, 1_000_000, 0, 1800.0)]
    [InlineData("google", 1_000_000, 1_000_000, 0, 37.5)]
    public async Task TranslationRouter_CostCalculation_MatchesPricingTableAcrossAllProviders(
        string providerName, int input, int output, int cached, double expectedCents)
    {
        string uniqueTagProvider = providerName;
        ITranslationProvider p = Substitute.For<ITranslationProvider>();
        p.ProviderName.Returns(uniqueTagProvider);
        p.Tier.Returns(TranslationProviderTier.Primary);
        p.TranslateBatchAsync(Arg.Any<TranslationBatchRequest>(), Arg.Any<CancellationToken>())
            .Returns(new TranslationBatchResult
            {
                IsSuccess = true,
                Translations = [new TranslatedUnit { SourceHash = 42L, TranslatedName = "Lentil" }],
                TokenUsage = new TokenUsage(input, output, cached)
            });

        List<double> observed = [];
        using MeterListener listener = new()
        {
            InstrumentPublished = (inst, l) =>
            {
                if (inst.Meter.Name == "Neaslator" && inst.Name == "neaslator.provider.cost_estimate_cents")
                    l.EnableMeasurementEvents(inst);
            }
        };
        listener.SetMeasurementEventCallback<double>((_, val, tags, _) =>
        {
            foreach (KeyValuePair<string, object?> t in tags)
            {
                if (t.Key == "provider" && string.Equals(t.Value?.ToString(), uniqueTagProvider, StringComparison.Ordinal))
                    lock (observed) observed.Add(val);
            }
        });
        listener.Start();

        TranslationRouter router = new(
            [new ProviderRegistration { Provider = p, Pipeline = ResiliencePipeline<TranslationBatchResult>.Empty }],
            NullLogger<TranslationRouter>.Instance);

        await router.TranslateAsync(BatchReq(), CancellationToken.None);

        observed.Should().Contain(v => Math.Abs(v - expectedCents) < 1e-6);
    }

    [Theory]
    [InlineData("failure_result")]
    [InlineData("broken_circuit")]
    [InlineData("rate_limiter")]
    [InlineData("timeout")]
    public async Task TranslationRouter_FailsOverAcrossAllPollyAndResultFailureModes(string failureMode)
    {
        FakeTimeProvider clock = new(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));
        ProviderHealthRegistry registry = new(clock);
        registry.Register("deepseek", TranslationProviderTier.Primary, "ds", true);
        registry.Register("gemini", TranslationProviderTier.Secondary, "gm", true);
        registry.Register("openai", TranslationProviderTier.Degraded, "oa", true);

        ITranslationProvider ds = Substitute.For<ITranslationProvider>();
        ds.ProviderName.Returns("deepseek");
        ds.Tier.Returns(TranslationProviderTier.Primary);
        ds.TranslateBatchAsync(Arg.Any<TranslationBatchRequest>(), Arg.Any<CancellationToken>())
            .Returns<TranslationBatchResult>(_ => failureMode switch
            {
                "broken_circuit" => throw new BrokenCircuitException("open"),
                "rate_limiter" => throw new RateLimiterRejectedException(),
                "timeout" => throw new TimeoutRejectedException(),
                _ => new TranslationBatchResult { IsSuccess = false, Translations = [], TokenUsage = new(0, 0, 0), ErrorMessage = "429" }
            });

        ITranslationProvider gm = Substitute.For<ITranslationProvider>();
        gm.ProviderName.Returns("gemini");
        gm.Tier.Returns(TranslationProviderTier.Secondary);
        gm.TranslateBatchAsync(Arg.Any<TranslationBatchRequest>(), Arg.Any<CancellationToken>())
            .Returns(new TranslationBatchResult { IsSuccess = false, Translations = [], TokenUsage = new(0, 0, 0), ErrorMessage = "503" });

        ITranslationProvider oa = Substitute.For<ITranslationProvider>();
        oa.ProviderName.Returns("openai");
        oa.Tier.Returns(TranslationProviderTier.Degraded);
        oa.TranslateBatchAsync(Arg.Any<TranslationBatchRequest>(), Arg.Any<CancellationToken>())
            .Returns(new TranslationBatchResult
            {
                IsSuccess = true,
                Translations = [new TranslatedUnit { SourceHash = 42L, TranslatedName = "Lentil Soup" }],
                TokenUsage = new TokenUsage(10, 5, 0)
            });

        TranslationRouter router = new(
            [
                new ProviderRegistration { Provider = ds, Pipeline = ResiliencePipeline<TranslationBatchResult>.Empty, IsAvailable = true },
                new ProviderRegistration { Provider = gm, Pipeline = ResiliencePipeline<TranslationBatchResult>.Empty, IsAvailable = true },
                new ProviderRegistration { Provider = oa, Pipeline = ResiliencePipeline<TranslationBatchResult>.Empty, IsAvailable = true },
            ],
            NullLogger<TranslationRouter>.Instance,
            registry);

        TranslationBatchResult res = await router.TranslateAsync(BatchReq(), CancellationToken.None);
        res.IsSuccess.Should().BeTrue();
        res.ProviderName.Should().Be("openai");
        res.ProviderTier.Should().Be(TranslationProviderTier.Degraded);

        IReadOnlyList<ProviderHealthSnapshot> snap = registry.Snapshot();
        snap.Single(s => s.ProviderName == "openai").TotalFallbacksTo.Should().Be(1);
        snap.Single(s => s.ProviderName == "gemini").TotalFallbacksFrom.Should().Be(1);
    }

    [Fact]
    public async Task TranslationRouter_SkipsUnavailableProviders_AndThrowsDescriptiveErrorWhenAllExhausted()
    {
        ITranslationProvider ds = Substitute.For<ITranslationProvider>();
        ds.ProviderName.Returns("deepseek");
        ITranslationProvider gm = Substitute.For<ITranslationProvider>();
        gm.ProviderName.Returns("gemini");

        TranslationRouter router = new(
            [
                new ProviderRegistration { Provider = ds, Pipeline = ResiliencePipeline<TranslationBatchResult>.Empty, IsAvailable = false },
                new ProviderRegistration { Provider = gm, Pipeline = ResiliencePipeline<TranslationBatchResult>.Empty, IsAvailable = false },
            ],
            NullLogger<TranslationRouter>.Instance);

        Func<Task> act = () => router.TranslateAsync(BatchReq(), CancellationToken.None);
        (await act.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("no provider was available");
    }

    [Theory]
    [InlineData(null, "fr", true)]
    [InlineData(new[] { "fr", "de" }, "FR", true)]
    [InlineData(new[] { "fr", "de" }, "es", false)]
    [InlineData(new string[0], "fr", false)]
    public void TranslationLanguagePolicy_Permits_CaseInsensitiveAndUnrestricted(
        string[]? allowed, string candidate, bool expected)
    {
        TranslationLanguagePolicy policy = new(allowed);
        policy.Permits(candidate).Should().Be(expected);
    }

    [Theory]
    [InlineData("identity", TranslationLanguageSettingsChangedConsumer.SettingKey, true)]
    [InlineData("identity", TranslationLanguageSettingsChangedConsumer.ManageTogetherKey, true)]
    [InlineData("identity", "other.setting", false)]
    [InlineData("menu", TranslationLanguageSettingsChangedConsumer.SettingKey, false)]
    [InlineData("pos", TranslationLanguageSettingsChangedConsumer.ManageTogetherKey, false)]
    public async Task SettingsChangedConsumer_ForgetsOnlyForIdentityTranslationOrManageTogetherKeys(
        string owningService, string key, bool shouldForget)
    {
        ITranslationLanguagePolicySource source = Substitute.For<ITranslationLanguagePolicySource>();
        TranslationLanguageSettingsChangedConsumer consumer = new(source);
        Ulid orgId = Ulid.NewUlid();

        ConsumeContext<SettingsChanged> ctx = Substitute.For<ConsumeContext<SettingsChanged>>();
        ctx.Message.Returns(new SettingsChanged
        {
            OrgId = orgId,
            OwningService = owningService,
            Keys = [key],
            Level = "org",
            ScopeId = orgId,
            Change = SettingsChanged.ValueChanged,
            Timestamp = DateTimeOffset.UtcNow
        });

        await consumer.Consume(ctx);

        if (shouldForget)
            await source.Received(1).ForgetOrganisationAsync(orgId, Arg.Any<CancellationToken>());
        else
            await source.DidNotReceive().ForgetOrganisationAsync(Arg.Any<Ulid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task IdentityLanguagePolicySource_HandlesGarnetExceptionsAndHttp404And503()
    {
        Ulid ownerId = Ulid.NewUlid();
        Ulid orgId = Ulid.NewUlid();
        IConnectionMultiplexer garnet = Substitute.For<IConnectionMultiplexer>();
        IDatabase redisDb = Substitute.For<IDatabase>();
        garnet.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(redisDb);
        redisDb.StringGetAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
            .Returns<RedisValue>(_ => throw new RedisConnectionException(ConnectionFailureType.UnableToConnect, "down"));

        HttpStatusCode status = HttpStatusCode.OK;
        string body = $"{{\"orgId\":\"{orgId}\",\"translationLanguages\":[\"tr\",\"de\"]}}";
        using HttpClient http = new(new StubMessageHandler(() => new HttpResponseMessage(status) { Content = new StringContent(body) }))
        {
            BaseAddress = new Uri("http://identity.local")
        };

        IdentityTranslationLanguagePolicySource sut = new(http, garnet, NullLogger<IdentityTranslationLanguagePolicySource>.Instance);

        TranslationLanguagePolicy p = await sut.GetAsync(ownerId, CancellationToken.None);
        p.Permits("de").Should().BeTrue();
        p.Permits("fr").Should().BeFalse();

        status = HttpStatusCode.NotFound;
        TranslationLanguagePolicy unrestricted = await sut.GetAsync(ownerId, CancellationToken.None);
        unrestricted.Allowed.Should().BeNull();

        status = HttpStatusCode.ServiceUnavailable;
        Func<Task> fail = () => sut.GetAsync(ownerId, CancellationToken.None);
        await fail.Should().ThrowAsync<HttpRequestException>();
    }

    private sealed class StubMessageHandler(Func<HttpResponseMessage> factory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(factory());
    }
}
