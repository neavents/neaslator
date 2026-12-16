using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Neaslator.Domain.Enums;
using Neaslator.Features.ProviderHealth;
using Neaslator.Infrastructure.Providers;
using Neaslator.Observability;
using NSubstitute;
using Polly;
using Polly.CircuitBreaker;

namespace Neaslator.Tests.Providers;

public sealed class DualLlmFailoverTests
{
    private static TranslationBatchRequest SampleRequest(long hash = 101L) => new()
    {
        SourceLanguageCode = "en",
        TargetLanguageCode = "tr",
        VenueType = "Restaurant",
        CuisineType = "Turkish",
        SectionName = "Mains",
        Items = [new TranslationBatchItem { SourceHash = hash, Name = "Lamb Kebab", Description = "Charcoal grilled" }]
    };

    private static string ValidPayloadJson(long hash = 101L, string name = "Kuzu Kebap") =>
        JsonSerializer.Serialize(new
        {
            translations = new[] { new { hash, translated_name = name, translated_description = "Izgara" } }
        });

    [Fact]
    public async Task GeminiProvider_SendsOfficialWireFormat_AndParsesUsageMetadata()
    {
        RecordingHandler handler = new(_ =>
        {
            string body = JsonSerializer.Serialize(new
            {
                candidates = new[]
                {
                    new { content = new { parts = new[] { new { text = ValidPayloadJson() } } } }
                },
                usageMetadata = new
                {
                    promptTokenCount = 140,
                    candidatesTokenCount = 45,
                    cachedContentTokenCount = 20
                }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
            };
        });

        using HttpClient http = new(handler) { BaseAddress = new Uri(GeminiOptions.DefaultBaseUrl) };
        GeminiProvider provider = new(http, Options.Create(new GeminiOptions
        {
            ApiKey = "gem-secret-key",
            Model = "gemini-2.5-flash"
        }));

        using TelemetryCollector telemetry = new();
        TranslationBatchResult result = await provider.TranslateBatchAsync(SampleRequest(), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Translations.Should().ContainSingle(t => t.SourceHash == 101L && t.TranslatedName == "Kuzu Kebap");
        result.TokenUsage.Should().Be(new TokenUsage(140, 45, 20));
        provider.ProviderName.Should().Be("gemini");
        provider.Tier.Should().Be(TranslationProviderTier.Primary);
        provider.SupportsPrefixCaching.Should().BeFalse();
        provider.MaxBatchSize.Should().Be(200);
        provider.MaxConcurrentRequests.Should().Be(30);

        Activity act = telemetry.Activities.First(a => a.OperationName == "GeminiProvider.TranslateBatch" && Equals(a.GetTagItem("neaslator.provider.model"), "gemini-2.5-flash"));
        act.GetTagItem("neaslator.provider.name").Should().Be("gemini");
        act.GetTagItem("neaslator.provider.model").Should().Be("gemini-2.5-flash");
        act.GetTagItem("neaslator.provider.batch_size").Should().Be(1);
        act.GetTagItem("neaslator.provider.http_status").Should().Be(200);
        act.GetTagItem("neaslator.provider.input_tokens").Should().Be(140);
        act.GetTagItem("neaslator.provider.output_tokens").Should().Be(45);
        act.GetTagItem("neaslator.provider.cached_tokens").Should().Be(20);
        act.GetTagItem("neaslator.provider.translated_count").Should().Be(1);
        act.Events.Select(e => e.Name).Should().Contain("translation_successful");

        handler.Requests.Should().ContainSingle();
        RecordedHttpRequest sent = handler.Requests[0];
        sent.RequestUri.Should().Be("https://generativelanguage.googleapis.com/v1beta/models/gemini-2.5-flash:generateContent");
        sent.Headers.Should().ContainKey("x-goog-api-key").WhoseValue.Should().Be("gem-secret-key");

        using JsonDocument doc = JsonDocument.Parse(sent.Body);
        doc.RootElement.GetProperty("system_instruction").GetProperty("parts")[0].GetProperty("text").GetString().Should().Contain("Turkish");
        doc.RootElement.GetProperty("contents")[0].GetProperty("role").GetString().Should().Be("user");
        doc.RootElement.GetProperty("contents")[0].GetProperty("parts")[0].GetProperty("text").GetString().Should().Contain("Lamb Kebab");
        doc.RootElement.GetProperty("generationConfig").GetProperty("responseMimeType").GetString().Should().Be("application/json");
        act.GetTagItem("neaslator.provider.name").Should().Be("gemini");
        act.GetTagItem("neaslator.provider.model").Should().Be("gemini-2.5-flash");
        act.GetTagItem("neaslator.provider.batch_size").Should().Be(1);
        act.GetTagItem("neaslator.provider.source_language").Should().Be("en");
        act.GetTagItem("neaslator.provider.target_language").Should().Be("tr");
        ((int)act.GetTagItem("neaslator.provider.response_length")!).Should().BeGreaterThan(0);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    [InlineData(HttpStatusCode.InternalServerError, true)]
    [InlineData(HttpStatusCode.Unauthorized, false)]
    [InlineData(HttpStatusCode.Forbidden, false)]
    [InlineData(HttpStatusCode.BadRequest, false)]
    public async Task GeminiProvider_HttpStatusCodes_ClassifyRetryability(HttpStatusCode status, bool expectedRetryable)
    {
        RecordingHandler handler = new(_ => new HttpResponseMessage(status)
        {
            Content = new StringContent("{\"error\":\"upstream\"}")
        });
        using HttpClient http = new(handler) { BaseAddress = new Uri(GeminiOptions.DefaultBaseUrl) };
        GeminiProvider provider = new(http, Options.Create(new GeminiOptions { ApiKey = "key" }));

        TranslationBatchResult result = await provider.TranslateBatchAsync(SampleRequest(), CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.IsRetryable.Should().Be(expectedRetryable);
        result.ErrorMessage.Should().Contain(((int)status).ToString());
    }

    [Fact]
    public async Task OpenAiProvider_SendsOfficialWireFormat_AndParsesCachedTokens()
    {
        RecordingHandler handler = new(_ =>
        {
            string body = JsonSerializer.Serialize(new
            {
                choices = new[]
                {
                    new { message = new { role = "assistant", content = ValidPayloadJson() } }
                },
                usage = new
                {
                    prompt_tokens = 200,
                    completion_tokens = 60,
                    prompt_tokens_details = new { cached_tokens = 50 }
                }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
            };
        });

        using HttpClient http = new(handler) { BaseAddress = new Uri(OpenAiOptions.DefaultBaseUrl) };
        OpenAiProvider provider = new(http, Options.Create(new OpenAiOptions
        {
            ApiKey = "sk-openai-secret",
            Model = "gpt-4o-mini"
        }));

        using TelemetryCollector telemetry = new();
        TranslationBatchResult result = await provider.TranslateBatchAsync(SampleRequest(), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Translations.Should().ContainSingle(t => t.TranslatedName == "Kuzu Kebap");
        result.TokenUsage.Should().Be(new TokenUsage(200, 60, 50));
        provider.ProviderName.Should().Be("openai");
        provider.Tier.Should().Be(TranslationProviderTier.Secondary);
        provider.SupportsPrefixCaching.Should().BeTrue();
        provider.MaxBatchSize.Should().Be(120);
        provider.MaxConcurrentRequests.Should().Be(30);

        Activity act = telemetry.Activities.First(a => a.OperationName == "OpenAiProvider.TranslateBatch" && Equals(a.GetTagItem("neaslator.provider.model"), "gpt-4o-mini"));
        act.GetTagItem("neaslator.provider.name").Should().Be("openai");
        act.GetTagItem("neaslator.provider.model").Should().Be("gpt-4o-mini");
        act.GetTagItem("neaslator.provider.batch_size").Should().Be(1);
        act.GetTagItem("neaslator.provider.source_language").Should().Be("en");
        act.GetTagItem("neaslator.provider.target_language").Should().Be("tr");
        act.GetTagItem("neaslator.provider.http_status").Should().Be(200);
        act.GetTagItem("neaslator.provider.input_tokens").Should().Be(200);
        act.GetTagItem("neaslator.provider.cached_tokens").Should().Be(50);
        act.Events.Select(e => e.Name).Should().Contain("translation_successful");

        RecordedHttpRequest sent = handler.Requests.Single();
        sent.RequestUri.Should().Be("https://api.openai.com/v1/chat/completions");
        sent.Headers.Should().ContainKey("Authorization").WhoseValue.Should().Be("Bearer sk-openai-secret");

        using JsonDocument doc = JsonDocument.Parse(sent.Body);
        doc.RootElement.GetProperty("model").GetString().Should().Be("gpt-4o-mini");
        doc.RootElement.GetProperty("response_format").GetProperty("type").GetString().Should().Be("json_object");
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    [InlineData(HttpStatusCode.BadGateway, true)]
    [InlineData(HttpStatusCode.Unauthorized, false)]
    [InlineData(HttpStatusCode.BadRequest, false)]
    public async Task OpenAiProvider_HttpStatusCodes_ClassifyRetryability(HttpStatusCode status, bool expectedRetryable)
    {
        RecordingHandler handler = new(_ => new HttpResponseMessage(status)
        {
            Content = new StringContent("{\"error\":\"fail\"}")
        });
        using HttpClient http = new(handler) { BaseAddress = new Uri(OpenAiOptions.DefaultBaseUrl) };
        OpenAiProvider provider = new(http, Options.Create(new OpenAiOptions { ApiKey = "sk-test" }));

        TranslationBatchResult result = await provider.TranslateBatchAsync(SampleRequest(), CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.IsRetryable.Should().Be(expectedRetryable);
    }

    [Fact]
    public async Task HealthChecks_AndOptionsIsConfigured_VerifyEndpointAuthAndTelemetry()
    {
        new GeminiOptions().IsConfigured.Should().BeFalse();
        new GeminiOptions { ApiKey = "k" }.IsConfigured.Should().BeTrue();
        new GeminiOptions { BaseUrl = "http://localhost:9999/" }.IsConfigured.Should().BeTrue();

        new OpenAiOptions().IsConfigured.Should().BeFalse();
        new OpenAiOptions { ApiKey = "k" }.IsConfigured.Should().BeTrue();
        new OpenAiOptions { BaseUrl = "http://localhost:9999/" }.IsConfigured.Should().BeTrue();

        using TelemetryCollector telemetry = new();

        RecordingHandler geminiOk = new(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using HttpClient geminiHttp = new(geminiOk) { BaseAddress = new Uri(GeminiOptions.DefaultBaseUrl) };
        GeminiProvider gemini = new(geminiHttp, Options.Create(new GeminiOptions { ApiKey = "g-key" }));
        (await gemini.IsHealthyAsync(CancellationToken.None)).Should().BeTrue();
        geminiOk.Requests.Single().Headers["x-goog-api-key"].Should().Be("g-key");

        RecordingHandler openAiOk = new(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using HttpClient openAiOkHttp = new(openAiOk) { BaseAddress = new Uri(OpenAiOptions.DefaultBaseUrl) };
        OpenAiProvider openAiOkProv = new(openAiOkHttp, Options.Create(new OpenAiOptions { ApiKey = "o-key" }));
        (await openAiOkProv.IsHealthyAsync(CancellationToken.None)).Should().BeTrue();
        openAiOk.Requests.Single().Headers["Authorization"].Should().Be("Bearer o-key");

        RecordingHandler openAiFail = new(_ => throw new HttpRequestException("offline"));
        using HttpClient openAiHttp = new(openAiFail) { BaseAddress = new Uri(OpenAiOptions.DefaultBaseUrl) };
        OpenAiProvider openAi = new(openAiHttp, Options.Create(new OpenAiOptions { ApiKey = "o-key" }));
        (await openAi.IsHealthyAsync(CancellationToken.None)).Should().BeFalse();

        RecordingHandler geminiEx = new(_ => throw new HttpRequestException("dns fail"));
        using HttpClient geminiExHttp = new(geminiEx) { BaseAddress = new Uri(GeminiOptions.DefaultBaseUrl) };
        GeminiProvider geminiFail = new(geminiExHttp, Options.Create(new GeminiOptions { ApiKey = "g-key" }));
        (await geminiFail.IsHealthyAsync(CancellationToken.None)).Should().BeFalse();

        Activity gOkAct = telemetry.Activities.First(a => a.OperationName == "GeminiProvider.HealthCheck" && Equals(a.GetTagItem("neaslator.provider.healthy"), true));
        gOkAct.GetTagItem("neaslator.provider.name").Should().Be("gemini");
        gOkAct.GetTagItem("neaslator.provider.health_status").Should().Be(200);

        Activity oOkAct = telemetry.Activities.First(a => a.OperationName == "OpenAiProvider.HealthCheck" && Equals(a.GetTagItem("neaslator.provider.healthy"), true));
        oOkAct.GetTagItem("neaslator.provider.name").Should().Be("openai");
        oOkAct.GetTagItem("neaslator.provider.health_status").Should().Be(200);

        Activity oFailAct = telemetry.Activities.First(a => a.OperationName == "OpenAiProvider.HealthCheck" && Equals(a.GetTagItem("neaslator.provider.healthy"), false));
        oFailAct.Status.Should().Be(ActivityStatusCode.Error);

        Activity gFailAct = telemetry.Activities.First(a => a.OperationName == "GeminiProvider.HealthCheck" && Equals(a.GetTagItem("neaslator.provider.healthy"), false));
        gFailAct.Status.Should().Be(ActivityStatusCode.Error);
    }

    [Fact]
    public async Task Providers_HandleNetworkExceptionAndMalformedEnvelopeJson_WithoutThrowing()
    {
        using TelemetryCollector telemetry = new();
        RecordingHandler netErr = new(_ => throw new HttpRequestException("connection reset"));
        RecordingHandler badJson = new(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{not-json", System.Text.Encoding.UTF8, "application/json")
        });

        GeminiProvider gmNet = new(new HttpClient(netErr) { BaseAddress = new Uri(GeminiOptions.DefaultBaseUrl) },
            Options.Create(new GeminiOptions { ApiKey = "k" }));
        TranslationBatchResult gmNetRes = await gmNet.TranslateBatchAsync(SampleRequest(), CancellationToken.None);
        gmNetRes.IsSuccess.Should().BeFalse();
        gmNetRes.IsRetryable.Should().BeTrue();

        GeminiProvider gmJson = new(new HttpClient(badJson) { BaseAddress = new Uri(GeminiOptions.DefaultBaseUrl) },
            Options.Create(new GeminiOptions { ApiKey = "k" }));
        TranslationBatchResult gmJsonRes = await gmJson.TranslateBatchAsync(SampleRequest(), CancellationToken.None);
        gmJsonRes.IsSuccess.Should().BeFalse();
        gmJsonRes.IsRetryable.Should().BeTrue();

        OpenAiProvider oaNet = new(new HttpClient(netErr) { BaseAddress = new Uri(OpenAiOptions.DefaultBaseUrl) },
            Options.Create(new OpenAiOptions { ApiKey = "k" }));
        TranslationBatchResult oaNetRes = await oaNet.TranslateBatchAsync(SampleRequest(), CancellationToken.None);
        oaNetRes.IsSuccess.Should().BeFalse();
        oaNetRes.IsRetryable.Should().BeTrue();

        OpenAiProvider oaJson = new(new HttpClient(badJson) { BaseAddress = new Uri(OpenAiOptions.DefaultBaseUrl) },
            Options.Create(new OpenAiOptions { ApiKey = "k" }));
        TranslationBatchResult oaJsonRes = await oaJson.TranslateBatchAsync(SampleRequest(), CancellationToken.None);
        oaJsonRes.IsSuccess.Should().BeFalse();
        oaJsonRes.IsRetryable.Should().BeTrue();

        DeepSeekProvider dsNet = new(new HttpClient(netErr) { BaseAddress = new Uri(DeepSeekOptions.DefaultBaseUrl) },
            Options.Create(new DeepSeekOptions { ApiKey = "k" }));
        TranslationBatchResult dsNetRes = await dsNet.TranslateBatchAsync(SampleRequest(), CancellationToken.None);
        dsNetRes.IsSuccess.Should().BeFalse();
        dsNetRes.IsRetryable.Should().BeTrue();

        DeepSeekProvider dsJson = new(new HttpClient(badJson) { BaseAddress = new Uri(DeepSeekOptions.DefaultBaseUrl) },
            Options.Create(new DeepSeekOptions { ApiKey = "k" }));
        TranslationBatchResult dsJsonRes = await dsJson.TranslateBatchAsync(SampleRequest(), CancellationToken.None);
        dsJsonRes.IsSuccess.Should().BeFalse();
        dsJsonRes.IsRetryable.Should().BeTrue();

        telemetry.Activities.Where(a => a.OperationName is "GeminiProvider.TranslateBatch" or "OpenAiProvider.TranslateBatch")
            .Should().AllSatisfy(a =>
            {
                a.Status.Should().Be(ActivityStatusCode.Error);
                a.GetTagItem("neaslator.provider.latency_ms").Should().NotBeNull();
            });
        telemetry.Activities.Where(a => a.Events.Any(e => e.Name == "exception")).Should().HaveCountGreaterThanOrEqualTo(2);
    }

    [Fact]
    public async Task ResiliencePipeline_WithRetryAndTimeout_RetriesTransientFailureAndFailsOverOnTimeout()
    {
        FakeClock clock = new(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));
        int attempts = 0;
        RecordingHandler retryThenOk = new(_ =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

            string ok = JsonSerializer.Serialize(new
            {
                choices = new[] { new { message = new { content = ValidPayloadJson(101L, "Recovered") } } },
                usage = new { prompt_tokens = 10, completion_tokens = 5 }
            });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ok, System.Text.Encoding.UTF8, "application/json") };
        });

        DeepSeekProvider ds = new(new HttpClient(retryThenOk) { BaseAddress = new Uri(DeepSeekOptions.DefaultBaseUrl) },
            Options.Create(new DeepSeekOptions { ApiKey = "k" }));
        CircuitBreakerStateProvider cb = new();
        ResiliencePipeline<TranslationBatchResult> pipeline = ProviderResilienceFactory.CreatePipeline(
            "deepseek", clock, cb, NullLogger.Instance,
            new ProviderResilienceOptions { MaxRetryAttempts = 1, RetryDelay = TimeSpan.FromMilliseconds(1) });

        TranslationRouter router = new([new ProviderRegistration { Provider = ds, Pipeline = pipeline, CircuitStateProvider = cb }],
            NullLogger<TranslationRouter>.Instance);

        TranslationBatchResult res = await router.TranslateAsync(SampleRequest(), CancellationToken.None);
        res.IsSuccess.Should().BeTrue();
        attempts.Should().Be(2);

        // Non-retryable 401 failure is NOT retried even when MaxRetryAttempts > 0
        int nonRetryCalls = 0;
        RecordingHandler nonRetryHandler = new(_ =>
        {
            Interlocked.Increment(ref nonRetryCalls);
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        });
        DeepSeekProvider dsNonRetry = new(new HttpClient(nonRetryHandler) { BaseAddress = new Uri(DeepSeekOptions.DefaultBaseUrl) },
            Options.Create(new DeepSeekOptions { ApiKey = "k" }));
        CircuitBreakerStateProvider cb2 = new();
        ResiliencePipeline<TranslationBatchResult> defaultPipeline = ProviderResilienceFactory.CreatePipeline(
            "deepseek", clock, cb2, NullLogger.Instance, options: null);
        TranslationBatchResult failRes = await defaultPipeline.ExecuteAsync(
            t => new ValueTask<TranslationBatchResult>(dsNonRetry.TranslateBatchAsync(SampleRequest(), t)),
            CancellationToken.None);
        failRes.IsSuccess.Should().BeFalse();
        nonRetryCalls.Should().Be(1);
    }

    [Fact]
    public async Task TranslationRouter_TimeoutRejectedException_FailsOverToNextProvider()
    {
        ITranslationProvider timedOut = NSubstitute.Substitute.For<ITranslationProvider>();
        timedOut.ProviderName.Returns("deepseek");
        timedOut.Tier.Returns(TranslationProviderTier.Primary);
        timedOut.TranslateBatchAsync(Arg.Any<TranslationBatchRequest>(), Arg.Any<CancellationToken>())
            .Returns<TranslationBatchResult>(_ => throw new Polly.Timeout.TimeoutRejectedException());

        ITranslationProvider fallback = NSubstitute.Substitute.For<ITranslationProvider>();
        fallback.ProviderName.Returns("gemini");
        fallback.Tier.Returns(TranslationProviderTier.Secondary);
        fallback.TranslateBatchAsync(Arg.Any<TranslationBatchRequest>(), Arg.Any<CancellationToken>())
            .Returns(new TranslationBatchResult
            {
                IsSuccess = true,
                Translations = [new TranslatedUnit { SourceHash = 101L, TranslatedName = "Gemini OK" }],
                TokenUsage = new TokenUsage(5, 5, 0)
            });

        FakeClock clock = new(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));
        ProviderHealthRegistry registry = new(clock);
        registry.Register("deepseek", TranslationProviderTier.Primary, "ds", true);
        registry.Register("gemini", TranslationProviderTier.Secondary, "gm", true);

        TranslationRouter router = new(
            [
                new ProviderRegistration { Provider = timedOut, Pipeline = ResiliencePipeline<TranslationBatchResult>.Empty },
                new ProviderRegistration { Provider = fallback, Pipeline = ResiliencePipeline<TranslationBatchResult>.Empty }
            ],
            NullLogger<TranslationRouter>.Instance,
            registry);

        TranslationBatchResult res = await router.TranslateAsync(SampleRequest(), CancellationToken.None);
        res.ProviderName.Should().Be("gemini");
        registry.Snapshot().Single(s => s.ProviderName == "deepseek").LastFailureReason.Should().Be("timeout");
    }

    [Fact]
    public async Task FailoverChain_DeepSeekTripsCircuit_RoutesToGemini_ThenOpenAi_AndRecoversOnHalfOpen()
    {
        FakeClock clock = new(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));
        ProviderHealthRegistry registry = new(clock);

        int deepSeekCalls = 0;
        bool deepSeekHealthy = false;
        RecordingHandler dsHandler = new(_ =>
        {
            Interlocked.Increment(ref deepSeekCalls);
            if (!deepSeekHealthy)
                return new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("bad key") };

            string ok = JsonSerializer.Serialize(new
            {
                choices = new[] { new { message = new { content = ValidPayloadJson(101L, "DeepSeek Ceviri") } } },
                usage = new { prompt_tokens = 10, completion_tokens = 5 }
            });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ok, System.Text.Encoding.UTF8, "application/json") };
        });

        bool geminiHealthy = true;
        RecordingHandler gmHandler = new(_ =>
        {
            if (!geminiHealthy)
                return new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("quota") };

            string ok = JsonSerializer.Serialize(new
            {
                candidates = new[] { new { content = new { parts = new[] { new { text = ValidPayloadJson(101L, "Gemini Ceviri") } } } } },
                usageMetadata = new { promptTokenCount = 12, candidatesTokenCount = 6 }
            });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ok, System.Text.Encoding.UTF8, "application/json") };
        });

        RecordingHandler oaHandler = new(_ =>
        {
            string ok = JsonSerializer.Serialize(new
            {
                choices = new[] { new { message = new { content = ValidPayloadJson(101L, "OpenAI Ceviri") } } },
                usage = new { prompt_tokens = 15, completion_tokens = 7 }
            });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ok, System.Text.Encoding.UTF8, "application/json") };
        });

        DeepSeekProvider ds = new(new HttpClient(dsHandler) { BaseAddress = new Uri(DeepSeekOptions.DefaultBaseUrl) },
            Options.Create(new DeepSeekOptions { ApiKey = "ds-key", Tier = TranslationProviderTier.Primary }));
        GeminiProvider gm = new(new HttpClient(gmHandler) { BaseAddress = new Uri(GeminiOptions.DefaultBaseUrl) },
            Options.Create(new GeminiOptions { ApiKey = "gm-key", Tier = TranslationProviderTier.Secondary }));
        OpenAiProvider oa = new(new HttpClient(oaHandler) { BaseAddress = new Uri(OpenAiOptions.DefaultBaseUrl) },
            Options.Create(new OpenAiOptions { ApiKey = "oa-key", Tier = TranslationProviderTier.Degraded }));

        ProviderResilienceOptions resilienceOpts = new()
        {
            MaxRetryAttempts = 0,
            CircuitMinimumThroughput = 3,
            CircuitFailureRatio = 1.0,
            CircuitSamplingDuration = TimeSpan.FromSeconds(60),
            CircuitBreakDuration = TimeSpan.FromSeconds(30)
        };

        CircuitBreakerStateProvider dsCb = new();
        CircuitBreakerStateProvider gmCb = new();
        CircuitBreakerStateProvider oaCb = new();

        registry.Register("deepseek", ds.Tier, "deepseek-chat", true, dsCb);
        registry.Register("gemini", gm.Tier, "gemini-2.5-flash", true, gmCb);
        registry.Register("openai", oa.Tier, "gpt-4o-mini", true, oaCb);

        List<ProviderRegistration> registrations =
        [
            new()
            {
                Provider = ds,
                Pipeline = ProviderResilienceFactory.CreatePipeline("deepseek", clock, dsCb, NullLogger.Instance, resilienceOpts),
                CircuitStateProvider = dsCb
            },
            new()
            {
                Provider = gm,
                Pipeline = ProviderResilienceFactory.CreatePipeline("gemini", clock, gmCb, NullLogger.Instance, resilienceOpts),
                CircuitStateProvider = gmCb
            },
            new()
            {
                Provider = oa,
                Pipeline = ProviderResilienceFactory.CreatePipeline("openai", clock, oaCb, NullLogger.Instance, resilienceOpts),
                CircuitStateProvider = oaCb
            }
        ];

        TranslationRouter router = new(registrations, NullLogger<TranslationRouter>.Instance, registry);

        using TelemetryCollector telemetry = new();

        // Calls 1..3: DeepSeek fails (401 -> non-retryable, fails over to Gemini) and trips DeepSeek circuit on call 3.
        for (int i = 0; i < 3; i++)
        {
            TranslationBatchResult r = await router.TranslateAsync(SampleRequest(), CancellationToken.None);
            r.ProviderName.Should().Be("gemini");
            r.ProviderTier.Should().Be(TranslationProviderTier.Secondary);
            r.Translations[0].TranslatedName.Should().Be("Gemini Ceviri");
        }

        dsCb.CircuitState.Should().Be(CircuitState.Open);
        deepSeekCalls.Should().Be(3);

        // Call 4: DeepSeek circuit is OPEN -> zero HTTP calls to DeepSeek; goes straight to Gemini!
        TranslationBatchResult r4 = await router.TranslateAsync(SampleRequest(), CancellationToken.None);
        r4.ProviderName.Should().Be("gemini");
        deepSeekCalls.Should().Be(3, "open circuit must short-circuit without calling DeepSeek");

        // Now Gemini starts failing too -> fails over all the way to OpenAI!
        geminiHealthy = false;
        TranslationBatchResult r5 = await router.TranslateAsync(SampleRequest(), CancellationToken.None);
        r5.ProviderName.Should().Be("openai");
        r5.ProviderTier.Should().Be(TranslationProviderTier.Degraded);
        r5.Translations[0].TranslatedName.Should().Be("OpenAI Ceviri");

        // Advance FakeClock past 30s BreakDuration and restore DeepSeek -> half-open probe succeeds and closes circuit!
        deepSeekHealthy = true;
        clock.Advance(TimeSpan.FromSeconds(31));
        TranslationBatchResult r6 = await router.TranslateAsync(SampleRequest(), CancellationToken.None);
        r6.ProviderName.Should().Be("deepseek");
        r6.ProviderTier.Should().Be(TranslationProviderTier.Primary);
        r6.Translations[0].TranslatedName.Should().Be("DeepSeek Ceviri");
        dsCb.CircuitState.Should().Be(CircuitState.Closed);

        // Verify telemetry snapshot and ProviderHealthEndpoint output.
        IReadOnlyList<ProviderHealthSnapshot> snap = registry.Snapshot();
        snap.Should().HaveCount(3);
        ProviderHealthSnapshot dsSnap = snap.Single(s => s.ProviderName == "deepseek");
        dsSnap.TotalRequests.Should().Be(4);
        dsSnap.TotalFailures.Should().Be(3);
        dsSnap.ConsecutiveFailures.Should().Be(0);
        dsSnap.LastFailureAt.Should().NotBeNull();
        dsSnap.LastSuccessAt.Should().Be(clock.GetUtcNow());

        // Consecutive failures increment accurately (1, 2) before resetting
        registry.RecordFailure("openai", "test-1");
        registry.Snapshot().Single(s => s.ProviderName == "openai").ConsecutiveFailures.Should().Be(1);
        registry.RecordFailure("openai", "test-2");
        registry.Snapshot().Single(s => s.ProviderName == "openai").ConsecutiveFailures.Should().Be(2);

        ProviderHealthSnapshot gmSnap = snap.Single(s => s.ProviderName == "gemini");
        gmSnap.TotalFallbacksTo.Should().Be(4);
        gmSnap.TotalFallbacksFrom.Should().Be(1);

        ProviderHealthSnapshot oaSnap = snap.Single(s => s.ProviderName == "openai");
        oaSnap.TotalFallbacksTo.Should().Be(1);
        oaSnap.TotalRequests.Should().Be(1);
        registry.Snapshot().Single(s => s.ProviderName == "openai").TotalRequests.Should().Be(3);

        telemetry.MetricCounts.GetValueOrDefault("neaslator.provider.requests_total").Should().BeGreaterThanOrEqualTo(6);
        telemetry.MetricCounts.GetValueOrDefault("neaslator.provider.fallbacks_total").Should().BeGreaterThanOrEqualTo(5);
        telemetry.MetricCounts.GetValueOrDefault("neaslator.provider.circuit_state_changes_total").Should().BeGreaterThanOrEqualTo(3);

        // Unknown provider operations and re-registration behave cleanly.
        registry.RecordSuccess("unknown");
        registry.RecordFailure("unknown", "err");
        registry.RecordFallback("unknown", "other");
        CircuitBreakerStateProvider isolatedCb = new();
        CircuitBreakerManualControl manualControl = new();
        _ = new Polly.ResiliencePipelineBuilder<TranslationBatchResult>()
            .AddCircuitBreaker(new CircuitBreakerStrategyOptions<TranslationBatchResult>
            {
                StateProvider = isolatedCb,
                ManualControl = manualControl,
                ShouldHandle = new Polly.PredicateBuilder<TranslationBatchResult>().HandleResult(static r => !r.IsSuccess)
            })
            .Build();
        await manualControl.IsolateAsync();
        registry.Register("deepseek", TranslationProviderTier.Primary, "deepseek-chat-v2", true);
        registry.Snapshot().Single(s => s.ProviderName == "deepseek").Model.Should().Be("deepseek-chat-v2");
        registry.Snapshot().Single(s => s.ProviderName == "deepseek").CircuitState.Should().Be("Closed");
        registry.Register("deepseek", TranslationProviderTier.Primary, "deepseek-chat-v2", true, isolatedCb);
        registry.Snapshot().Single(s => s.ProviderName == "deepseek").CircuitState.Should().Be("Isolated");
        registry.Register("deepseek", TranslationProviderTier.Primary, "deepseek-chat-v2", true, dsCb);

        IResult healthResult = await ProviderHealthEndpoint.HandleAllAsync(registrations, registry, CancellationToken.None);
        DefaultHttpContext ctx = new() { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        using MemoryStream ms = new();
        ctx.Response.Body = ms;
        await healthResult.ExecuteAsync(ctx);
        ms.Position = 0;
        using JsonDocument healthDoc = JsonDocument.Parse(ms);
        healthDoc.RootElement.GetProperty("provider").GetString().Should().Be("deepseek");
        healthDoc.RootElement.GetProperty("tier").GetString().Should().Be("Primary");
        healthDoc.RootElement.GetProperty("isHealthy").GetBoolean().Should().BeTrue();
        healthDoc.RootElement.GetProperty("supportsPrefixCaching").GetBoolean().Should().BeTrue();
        healthDoc.RootElement.GetProperty("maxBatchSize").GetInt32().Should().Be(120);
        healthDoc.RootElement.GetProperty("maxConcurrentRequests").GetInt32().Should().Be(50);
        JsonElement providersArr = healthDoc.RootElement.GetProperty("providers");
        providersArr.GetArrayLength().Should().Be(3);
        providersArr[0].GetProperty("name").GetString().Should().Be("deepseek");
        providersArr[0].GetProperty("model").GetString().Should().Be("deepseek-chat-v2");
        providersArr[0].GetProperty("isHealthy").GetBoolean().Should().BeTrue();
        providersArr[0].GetProperty("totalRequests").GetInt64().Should().Be(4);
        providersArr[0].GetProperty("totalFailures").GetInt64().Should().Be(3);
        providersArr[0].GetProperty("consecutiveFailures").GetInt32().Should().Be(0);
        providersArr[0].GetProperty("circuitState").GetString().Should().Be("Closed");
        providersArr[1].GetProperty("isHealthy").GetBoolean().Should().BeFalse();
        providersArr[1].GetProperty("totalFallbacksFrom").GetInt64().Should().Be(1);
        providersArr[2].GetProperty("totalFallbacksTo").GetInt64().Should().Be(1);

        // Empty registrations and unavailable primary -> false
        IResult emptyHealth = await ProviderHealthEndpoint.HandleAllAsync([], registry, CancellationToken.None);
        DefaultHttpContext emptyCtx = new() { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        using MemoryStream ems = new();
        emptyCtx.Response.Body = ems;
        await emptyHealth.ExecuteAsync(emptyCtx);
        ems.Position = 0;
        using JsonDocument emptyDoc = JsonDocument.Parse(ems);
        emptyDoc.RootElement.GetProperty("provider").GetString().Should().Be("none");
        emptyDoc.RootElement.GetProperty("tier").GetString().Should().Be("Primary");
        emptyDoc.RootElement.GetProperty("isHealthy").GetBoolean().Should().BeFalse();
        emptyDoc.RootElement.GetProperty("supportsPrefixCaching").GetBoolean().Should().BeFalse();
        emptyDoc.RootElement.GetProperty("maxBatchSize").GetInt32().Should().Be(0);
        emptyDoc.RootElement.GetProperty("maxConcurrentRequests").GetInt32().Should().Be(0);

        ProviderRegistration unavailPrimary = new()
        {
            Provider = ds,
            Pipeline = ResiliencePipeline<TranslationBatchResult>.Empty,
            IsAvailable = false
        };
        IResult unavailHealth = await ProviderHealthEndpoint.HandleAllAsync([unavailPrimary], registry, CancellationToken.None);
        DefaultHttpContext uCtx = new() { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        using MemoryStream ums = new();
        uCtx.Response.Body = ums;
        await unavailHealth.ExecuteAsync(uCtx);
        ums.Position = 0;
        using JsonDocument uDoc = JsonDocument.Parse(ums);
        uDoc.RootElement.GetProperty("isHealthy").GetBoolean().Should().BeFalse();
        uDoc.RootElement.GetProperty("providers")[0].GetProperty("isHealthy").GetBoolean().Should().BeFalse();
        uDoc.RootElement.GetProperty("providers")[0].GetProperty("circuitState").GetString().Should().Be("Closed");

        // Primary unhealthy + Secondary healthy -> top-level isHealthy == true, primary item false, secondary item true, null snapshot/stateProvider handled
        ITranslationProvider unhealthyP = Substitute.For<ITranslationProvider>();
        unhealthyP.ProviderName.Returns("p-down");
        unhealthyP.Tier.Returns(TranslationProviderTier.Primary);
        unhealthyP.IsHealthyAsync(Arg.Any<CancellationToken>()).Returns(false);

        ITranslationProvider healthyS = Substitute.For<ITranslationProvider>();
        healthyS.ProviderName.Returns("s-up");
        healthyS.Tier.Returns(TranslationProviderTier.Secondary);
        healthyS.IsHealthyAsync(Arg.Any<CancellationToken>()).Returns(true);

        ProviderHealthRegistry emptyReg = new(clock);
        IResult mixHealth = await ProviderHealthEndpoint.HandleAllAsync(
            [
                new ProviderRegistration { Provider = unhealthyP, Pipeline = ResiliencePipeline<TranslationBatchResult>.Empty, CircuitStateProvider = isolatedCb },
                new ProviderRegistration { Provider = healthyS, Pipeline = ResiliencePipeline<TranslationBatchResult>.Empty }
            ],
            emptyReg,
            CancellationToken.None);
        DefaultHttpContext mCtx = new() { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        using MemoryStream mms = new();
        mCtx.Response.Body = mms;
        await mixHealth.ExecuteAsync(mCtx);
        mms.Position = 0;
        using JsonDocument mDoc = JsonDocument.Parse(mms);
        mDoc.RootElement.GetProperty("isHealthy").GetBoolean().Should().BeTrue();
        mDoc.RootElement.GetProperty("providers")[0].GetProperty("model").GetString().Should().Be(string.Empty);
        mDoc.RootElement.GetProperty("providers")[0].GetProperty("isHealthy").GetBoolean().Should().BeFalse();
        mDoc.RootElement.GetProperty("providers")[0].GetProperty("consecutiveFailures").GetInt32().Should().Be(0);
        mDoc.RootElement.GetProperty("providers")[0].GetProperty("totalFailures").GetInt64().Should().Be(0);
        mDoc.RootElement.GetProperty("providers")[0].GetProperty("totalFallbacksFrom").GetInt64().Should().Be(0);
        mDoc.RootElement.GetProperty("providers")[0].GetProperty("circuitState").GetString().Should().Be("Isolated");
        mDoc.RootElement.GetProperty("providers")[1].GetProperty("isHealthy").GetBoolean().Should().BeTrue();
        mDoc.RootElement.GetProperty("providers")[1].GetProperty("circuitState").GetString().Should().Be("Closed");
    }

    [Fact]
    public async Task GeminiAndOpenAi_EmptyChoicesOrRequestTimeout_AndCallerCancellation_HandledCleanly()
    {
        RecordingHandler emptyGemini = new(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"candidates\":[]}", System.Text.Encoding.UTF8, "application/json")
        });
        GeminiProvider gmEmpty = new(new HttpClient(emptyGemini) { BaseAddress = new Uri(GeminiOptions.DefaultBaseUrl) },
            Options.Create(new GeminiOptions { ApiKey = "k" }));
        TranslationBatchResult gmRes = await gmEmpty.TranslateBatchAsync(SampleRequest(), CancellationToken.None);
        gmRes.IsSuccess.Should().BeFalse();
        gmRes.ErrorMessage.Should().Contain("Empty response");

        RecordingHandler timeoutOpenAi = new(_ => new HttpResponseMessage(HttpStatusCode.RequestTimeout));
        OpenAiProvider oaTimeout = new(new HttpClient(timeoutOpenAi) { BaseAddress = new Uri(OpenAiOptions.DefaultBaseUrl) },
            Options.Create(new OpenAiOptions { ApiKey = "k" }));
        TranslationBatchResult oaRes = await oaTimeout.TranslateBatchAsync(SampleRequest(), CancellationToken.None);
        oaRes.IsSuccess.Should().BeFalse();
        oaRes.IsRetryable.Should().BeTrue();

        // Caller cancellation must propagate OperationCanceledException without tripping circuit breaker.
        FakeClock clock = new(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));
        CircuitBreakerStateProvider cb = new();
        ResiliencePipeline<TranslationBatchResult> pipeline = ProviderResilienceFactory.CreatePipeline(
            "gemini", clock, cb, NullLogger.Instance, new ProviderResilienceOptions { CircuitMinimumThroughput = 2 });
        using CancellationTokenSource cts = new();
        cts.Cancel();
        Func<Task> cancelled = () => pipeline.ExecuteAsync(
            static (_, _) => ValueTask.FromException<TranslationBatchResult>(new OperationCanceledException()),
            string.Empty,
            cts.Token).AsTask();
        await cancelled.Should().ThrowAsync<OperationCanceledException>();
        cb.CircuitState.Should().Be(CircuitState.Closed);
    }

    private sealed record RecordedHttpRequest(string RequestUri, Dictionary<string, string> Headers, string Body);

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<RecordedHttpRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content is not null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : string.Empty;
            Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase);
            foreach (var h in request.Headers)
                headers[h.Key] = string.Join(",", h.Value);
            Requests.Add(new RecordedHttpRequest(request.RequestUri?.ToString() ?? string.Empty, headers, body));
            return responder(request);
        }
    }

    private sealed class FakeClock(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class TelemetryCollector : IDisposable
    {
        private readonly Activity _scope;
        private readonly ActivityListener _activityListener;
        private readonly MeterListener _meterListener;

        public System.Collections.Concurrent.ConcurrentBag<Activity> Activities { get; } = [];
        public System.Collections.Concurrent.ConcurrentDictionary<string, long> MetricCounts { get; } = new(StringComparer.Ordinal);

        public TelemetryCollector()
        {
            _scope = new Activity("test-scope").Start();
            _activityListener = new ActivityListener
            {
                ShouldListenTo = s => s.Name.StartsWith("Neaslator", StringComparison.Ordinal),
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = a => { if (a.TraceId == _scope.TraceId) Activities.Add(a); }
            };
            ActivitySource.AddActivityListener(_activityListener);

            _meterListener = new MeterListener
            {
                InstrumentPublished = (instrument, listener) =>
                {
                    if (instrument.Meter.Name == "Neaslator")
                        listener.EnableMeasurementEvents(instrument);
                }
            };
            _meterListener.SetMeasurementEventCallback<long>((inst, val, _, _) =>
            {
                MetricCounts.AddOrUpdate(inst.Name, val, (_, cur) => cur + val);
            });
            _meterListener.Start();
        }

        public void Dispose()
        {
            _activityListener.Dispose();
            _meterListener.Dispose();
            _scope.Dispose();
        }
    }
}
