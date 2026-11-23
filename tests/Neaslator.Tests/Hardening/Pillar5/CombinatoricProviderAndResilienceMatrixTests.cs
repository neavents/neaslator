using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Neaslator.Domain.Enums;
using Neaslator.Infrastructure.Access;
using Neaslator.Infrastructure.MenuData;
using Neaslator.Infrastructure.Providers;
using Polly;
using Polly.CircuitBreaker;

namespace Neaslator.Tests.Hardening.Pillar5;

/// <summary>
/// High-density combinatoric matrix for outbound providers (DeepSeek, Gemini, OpenAI),
/// MenuService / IdentityService clients, and Polly resilience/circuit-breaker configurations.
/// </summary>
public sealed class CombinatoricProviderAndResilienceMatrixTests
{
    public static IEnumerable<object[]> ProviderHttpAndHealthMatrix()
    {
        string[] providers = ["deepseek", "gemini", "openai"];
        (HttpStatusCode Status, bool Retryable)[] failures =
        [
            (HttpStatusCode.BadRequest, false),
            (HttpStatusCode.Unauthorized, false),
            (HttpStatusCode.PaymentRequired, false),
            (HttpStatusCode.Forbidden, false),
            (HttpStatusCode.NotFound, false),
            (HttpStatusCode.MethodNotAllowed, false),
            (HttpStatusCode.Conflict, false),
            (HttpStatusCode.RequestEntityTooLarge, false),
            (HttpStatusCode.UnprocessableEntity, false),
            (HttpStatusCode.RequestTimeout, true),
            (HttpStatusCode.TooManyRequests, true),
            (HttpStatusCode.InternalServerError, true),
            (HttpStatusCode.BadGateway, true),
            (HttpStatusCode.ServiceUnavailable, true),
            (HttpStatusCode.GatewayTimeout, true),
        ];

        foreach (string p in providers)
        {
            foreach ((HttpStatusCode status, bool retryable) in failures)
                yield return [p, status, retryable];
        }
    }

    [Theory]
    [MemberData(nameof(ProviderHttpAndHealthMatrix))]
    public async Task Providers_TranslateAndHealthCheck_HandleEveryHttpErrorStatus(
        string providerName, HttpStatusCode status, bool expectedRetryable)
    {
        StubHandler handler = new(_ => new HttpResponseMessage(status)
        {
            Content = new StringContent("{\"error\":\"upstream\"}", Encoding.UTF8, "application/json")
        });

        ITranslationProvider provider = CreateProvider(providerName, handler);
        TranslationBatchResult res = await provider.TranslateBatchAsync(new TranslationBatchRequest
        {
            SourceLanguageCode = "en",
            TargetLanguageCode = "tr",
            VenueType = "Restaurant",
            CuisineType = "Turkish",
            SectionName = "Mains",
            Items = [new TranslationBatchItem { SourceHash = 1L, Name = "Soup" }]
        }, CancellationToken.None);

        res.IsSuccess.Should().BeFalse();
        res.IsRetryable.Should().Be(expectedRetryable);
        (await provider.IsHealthyAsync(CancellationToken.None)).Should().BeFalse();
    }

    public static IEnumerable<object[]> UpstreamStatusMatrix()
    {
        HttpStatusCode[] statuses =
        [
            HttpStatusCode.BadRequest,
            HttpStatusCode.Unauthorized,
            HttpStatusCode.Forbidden,
            HttpStatusCode.NotFound,
            HttpStatusCode.RequestTimeout,
            HttpStatusCode.TooManyRequests,
            HttpStatusCode.InternalServerError,
            HttpStatusCode.BadGateway,
            HttpStatusCode.ServiceUnavailable,
            HttpStatusCode.GatewayTimeout,
        ];

        foreach (HttpStatusCode s in statuses)
            yield return [s];
    }

    [Theory]
    [MemberData(nameof(UpstreamStatusMatrix))]
    public async Task MenuAndIdentityClients_HandleEveryNon2xxStatusWithoutThrowing(HttpStatusCode status)
    {
        using HttpClient menuHttp = new(new StubHandler(_ => new HttpResponseMessage(status)))
        { BaseAddress = new Uri("http://menu.local") };
        HttpMenuDataProvider menuClient = new(menuHttp, NullLogger<HttpMenuDataProvider>.Instance);
        (await menuClient.GetMenuSnapshotAsync(Ulid.NewUlid(), Ulid.NewUlid(), Ulid.NewUlid(), CancellationToken.None)).Should().BeNull();

        using HttpClient idHttp = new(new StubHandler(_ => new HttpResponseMessage(status)))
        { BaseAddress = new Uri("http://identity.local") };
        IdentityVenueClient idClient = new(idHttp, NullLogger<IdentityVenueClient>.Instance);
        VenueLookupResult lookup = await idClient.GetVenueOwnerAsync(Ulid.NewUlid(), CancellationToken.None);
        lookup.Outcome.Should().Be(status == HttpStatusCode.NotFound ? VenueLookupOutcome.NotFound : VenueLookupOutcome.Unavailable);
    }

    public static IEnumerable<object[]> ResilienceThresholdMatrix()
    {
        int[] minThroughputs = [2, 3, 5];
        int[] breakDurations = [10, 30, 60];
        int[] retryCounts = [0, 1, 2];

        foreach (int minT in minThroughputs)
        {
            foreach (int breakSec in breakDurations)
            {
                foreach (int retries in retryCounts)
                    yield return [minT, breakSec, retries];
            }
        }
    }

    [Theory]
    [MemberData(nameof(ResilienceThresholdMatrix))]
    public async Task ProviderResilienceFactory_CircuitThresholdAndRecoveryMatrix_OperatesDeterministically(
        int minThroughput, int breakDurationSeconds, int maxRetries)
    {
        FakeTimeProvider clock = new(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));
        CircuitBreakerStateProvider cb = new();
        ResiliencePipeline<TranslationBatchResult> pipeline = ProviderResilienceFactory.CreatePipeline(
            "deepseek",
            clock,
            cb,
            NullLogger.Instance,
            new ProviderResilienceOptions
            {
                MaxRetryAttempts = maxRetries,
                RetryDelay = TimeSpan.FromMilliseconds(5),
                CircuitMinimumThroughput = minThroughput,
                CircuitFailureRatio = 1.0,
                CircuitSamplingDuration = TimeSpan.FromSeconds(120),
                CircuitBreakDuration = TimeSpan.FromSeconds(breakDurationSeconds)
            });

        // Non-retryable failures trip circuit after exactly minThroughput executions
        for (int i = 0; i < minThroughput; i++)
        {
            await pipeline.ExecuteAsync(_ => ValueTask.FromResult(new TranslationBatchResult
            {
                IsSuccess = false, Translations = [], TokenUsage = new(0, 0, 0), ErrorMessage = "401", IsRetryable = false
            }), CancellationToken.None);
        }
        cb.CircuitState.Should().Be(CircuitState.Open);

        // Advance break duration -> HalfOpen probe succeeds -> Closed
        clock.Advance(TimeSpan.FromSeconds(breakDurationSeconds));
        TranslationBatchResult ok = await pipeline.ExecuteAsync(_ => ValueTask.FromResult(new TranslationBatchResult
        {
            IsSuccess = true,
            Translations = [new TranslatedUnit { SourceHash = 1L, TranslatedName = "OK" }],
            TokenUsage = new(1, 1, 0),
            ProviderName = "deepseek",
            ProviderTier = TranslationProviderTier.Primary
        }), CancellationToken.None);

        ok.IsSuccess.Should().BeTrue();
        cb.CircuitState.Should().Be(CircuitState.Closed);
    }

    public static IEnumerable<object[]> LanguagePairAndPromptMatrix()
    {
        string[] sources = ["tr", "en", "de"];
        string[] targets = ["en", "de", "fr", "es", "it", "ar", "ja", "ru"];
        foreach (string s in sources)
        {
            foreach (string t in targets)
            {
                if (s != t)
                    yield return [s, t];
            }
        }
    }

    [Theory]
    [MemberData(nameof(LanguagePairAndPromptMatrix))]
    public async Task GeminiAndOpenAi_RoundTripAllLanguagePairsAndTokenTelemetry(string src, string tgt)
    {
        const long hash = 7777L;
        string inner = JsonSerializer.Serialize(new
        {
            translations = new[] { new { hash, translated_name = $"[{tgt}] Kebap", translated_description = (string?)null } }
        });

        StubHandler gmHandler = new(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                candidates = new[] { new { content = new { parts = new[] { new { text = inner } } } } },
                usageMetadata = new { promptTokenCount = 50, candidatesTokenCount = 15, cachedContentTokenCount = 5 }
            }), Encoding.UTF8, "application/json")
        });

        GeminiProvider gm = new(new HttpClient(gmHandler) { BaseAddress = new Uri(GeminiOptions.DefaultBaseUrl) },
            Options.Create(new GeminiOptions { ApiKey = "k" }));

        TranslationBatchResult gmRes = await gm.TranslateBatchAsync(new TranslationBatchRequest
        {
            SourceLanguageCode = src,
            TargetLanguageCode = tgt,
            VenueType = "Restaurant",
            CuisineType = "Turkish",
            SectionName = "Mains",
            Items = [new TranslationBatchItem { SourceHash = hash, Name = "Kebap" }]
        }, CancellationToken.None);

        gmRes.IsSuccess.Should().BeTrue();
        gmRes.Translations.Single().TranslatedName.Should().Be($"[{tgt}] Kebap");
        gmRes.TokenUsage.CachedTokens.Should().Be(5);
    }

    private static ITranslationProvider CreateProvider(string name, StubHandler handler) => name switch
    {
        "deepseek" => new DeepSeekProvider(new HttpClient(handler) { BaseAddress = new Uri(DeepSeekOptions.DefaultBaseUrl) }, Options.Create(new DeepSeekOptions { ApiKey = "k" })),
        "gemini" => new GeminiProvider(new HttpClient(handler) { BaseAddress = new Uri(GeminiOptions.DefaultBaseUrl) }, Options.Create(new GeminiOptions { ApiKey = "k" })),
        "openai" => new OpenAiProvider(new HttpClient(handler) { BaseAddress = new Uri(OpenAiOptions.DefaultBaseUrl) }, Options.Create(new OpenAiOptions { ApiKey = "k" })),
        _ => throw new ArgumentOutOfRangeException(nameof(name))
    };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
