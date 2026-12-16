using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Neaslator.Domain.Enums;
using Neaslator.Infrastructure.Providers;

namespace Neaslator.Tests.Hardening.Pillar5;

/// <summary>
/// Outbound HTTP wire-protocol torture tests for <see cref="DeepSeekProvider"/>,
/// <see cref="GeminiProvider"/>, and <see cref="OpenAiProvider"/> across every failure status,
/// malformed JSON, empty choices/candidates, token usage extraction, auth headers, and health checks.
/// </summary>
public sealed class ProviderWireTortureTests
{
    private static TranslationBatchRequest Batch(string src = "tr", string tgt = "en", long hash = 505L) => new()
    {
        SourceLanguageCode = src,
        TargetLanguageCode = tgt,
        VenueType = "Bistro",
        CuisineType = "Mediterranean",
        SectionName = "Meze",
        Items = [new TranslationBatchItem { SourceHash = hash, Name = "Humus", Description = "Tahinli" }]
    };

    private static string ValidInnerJson(long hash = 505L, string name = "Hummus", string? desc = "With tahini") =>
        JsonSerializer.Serialize(new
        {
            translations = new[] { new { hash, translated_name = name, translated_description = desc } }
        });

    public static IEnumerable<object[]> ProviderStatusMatrix()
    {
        (HttpStatusCode Status, bool Retryable)[] statuses =
        [
            (HttpStatusCode.BadRequest, false),
            (HttpStatusCode.Unauthorized, false),
            (HttpStatusCode.Forbidden, false),
            (HttpStatusCode.NotFound, false),
            (HttpStatusCode.Conflict, false),
            (HttpStatusCode.UnprocessableEntity, false),
            (HttpStatusCode.RequestTimeout, true),
            (HttpStatusCode.TooManyRequests, true),
            (HttpStatusCode.InternalServerError, true),
            (HttpStatusCode.BadGateway, true),
            (HttpStatusCode.ServiceUnavailable, true),
            (HttpStatusCode.GatewayTimeout, true),
        ];

        foreach (string provider in new[] { "deepseek", "gemini", "openai" })
        {
            foreach ((HttpStatusCode status, bool retryable) in statuses)
                yield return [provider, status, retryable];
        }
    }

    [Theory]
    [MemberData(nameof(ProviderStatusMatrix))]
    public async Task AllProviders_HttpFailureStatuses_ClassifyRetryabilityUniformly(
        string providerName, HttpStatusCode status, bool expectedRetryable)
    {
        RecordingHandler handler = new(_ => new HttpResponseMessage(status)
        {
            Content = new StringContent($"{{\"error\":\"{(int)status}\"}}", Encoding.UTF8, "application/json")
        });

        ITranslationProvider provider = CreateProvider(providerName, handler, "test-key");
        TranslationBatchResult res = await provider.TranslateBatchAsync(Batch(), CancellationToken.None);

        res.IsSuccess.Should().BeFalse();
        res.IsRetryable.Should().Be(expectedRetryable);
        res.ErrorMessage.Should().Contain(((int)status).ToString());
        res.Translations.Should().BeEmpty();
    }

    [Theory]
    [InlineData("deepseek")]
    [InlineData("gemini")]
    [InlineData("openai")]
    public async Task AllProviders_NetworkExceptionAndMalformedJson_ReturnRetryableFailureWithoutThrowing(string providerName)
    {
        RecordingHandler netErr = new(_ => throw new HttpRequestException("connection reset by peer"));
        ITranslationProvider netProvider = CreateProvider(providerName, netErr, "key");
        TranslationBatchResult netRes = await netProvider.TranslateBatchAsync(Batch(), CancellationToken.None);
        netRes.IsSuccess.Should().BeFalse();
        netRes.IsRetryable.Should().BeTrue();
        netRes.ErrorMessage.Should().Contain("HTTP request failed");

        RecordingHandler badJson = new(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<html>gateway error</html>", Encoding.UTF8, "text/html")
        });
        ITranslationProvider jsonProvider = CreateProvider(providerName, badJson, "key");
        TranslationBatchResult jsonRes = await jsonProvider.TranslateBatchAsync(Batch(), CancellationToken.None);
        jsonRes.IsSuccess.Should().BeFalse();
        jsonRes.IsRetryable.Should().BeTrue();
        jsonRes.ErrorMessage.Should().Contain("JSON parse failed");
    }

    [Theory]
    [InlineData("deepseek", "{\"choices\":[]}")]
    [InlineData("deepseek", "{}")]
    [InlineData("gemini", "{\"candidates\":[]}")]
    [InlineData("gemini", "{\"candidates\":[{\"content\":{\"parts\":[]}}]}")]
    [InlineData("gemini", "{}")]
    [InlineData("openai", "{\"choices\":[]}")]
    [InlineData("openai", "{}")]
    public async Task AllProviders_EmptyEnvelopeChoicesOrCandidates_ReturnEmptyResponseFailure(string providerName, string responseBody)
    {
        RecordingHandler handler = new(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
        });

        ITranslationProvider provider = CreateProvider(providerName, handler, "key");
        TranslationBatchResult res = await provider.TranslateBatchAsync(Batch(), CancellationToken.None);

        res.IsSuccess.Should().BeFalse();
        res.IsRetryable.Should().BeTrue();
        res.ErrorMessage.Should().Contain("Empty response");
    }

    [Theory]
    [InlineData("deepseek", HttpStatusCode.OK, true)]
    [InlineData("deepseek", HttpStatusCode.Unauthorized, false)]
    [InlineData("deepseek", HttpStatusCode.ServiceUnavailable, false)]
    [InlineData("gemini", HttpStatusCode.OK, true)]
    [InlineData("gemini", HttpStatusCode.Forbidden, false)]
    [InlineData("gemini", HttpStatusCode.TooManyRequests, false)]
    [InlineData("openai", HttpStatusCode.OK, true)]
    [InlineData("openai", HttpStatusCode.Unauthorized, false)]
    [InlineData("openai", HttpStatusCode.BadGateway, false)]
    public async Task AllProviders_IsHealthyAsync_ProbesModelsEndpointAndHandlesStatuses(
        string providerName, HttpStatusCode status, bool expectedHealthy)
    {
        RecordingHandler handler = new(_ => new HttpResponseMessage(status));
        ITranslationProvider provider = CreateProvider(providerName, handler, "probe-key");

        (await provider.IsHealthyAsync(CancellationToken.None)).Should().Be(expectedHealthy);
        handler.Requests.Should().ContainSingle();
        handler.Requests[0].Method.Should().Be(HttpMethod.Get);
        if (providerName == "gemini")
        {
            handler.Requests[0].Uri.Should().Contain("models/gemini-3.1-flash-lite");
            handler.Requests[0].Headers["x-goog-api-key"].Should().Be("probe-key");
        }
        else if (providerName == "openai")
        {
            handler.Requests[0].Uri.Should().EndWith("/models");
            handler.Requests[0].Headers["Authorization"].Should().Be("Bearer probe-key");
        }
        else
        {
            handler.Requests[0].Uri.Should().EndWith("/models");
        }
    }

    [Fact]
    public async Task GeminiProvider_ConcatenatesMultiPartCandidates_AndHandlesMissingUsageMetadata()
    {
        string full = ValidInnerJson(505L, "Hummus Plate", "Smooth chickpeas");
        string part1 = full[..(full.Length / 2)];
        string part2 = full[(full.Length / 2)..];

        RecordingHandler handler = new(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                candidates = new[]
                {
                    new { content = new { parts = new[] { new { text = part1 }, new { text = part2 } } } }
                }
            }), Encoding.UTF8, "application/json")
        });

        using HttpClient http = new(handler) { BaseAddress = new Uri(GeminiOptions.DefaultBaseUrl) };
        GeminiProvider gemini = new(http, Options.Create(new GeminiOptions { ApiKey = "g-key", Model = "gemini-2.5-flash" }));

        TranslationBatchResult res = await gemini.TranslateBatchAsync(Batch(), CancellationToken.None);
        res.IsSuccess.Should().BeTrue();
        res.Translations.Should().ContainSingle(t => t.TranslatedName == "Hummus Plate" && t.TranslatedDescription == "Smooth chickpeas");
        res.TokenUsage.Should().Be(new TokenUsage(0, 0, 0));
    }

    [Fact]
    public async Task DeepSeekAndOpenAi_VerifyExactJsonRequestBodiesAndTokenUsage()
    {
        RecordingHandler dsHandler = new(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                choices = new[] { new { message = new { content = ValidInnerJson() } } },
                usage = new { prompt_tokens = 320, completion_tokens = 85, prompt_cache_hit_tokens = 200 }
            }), Encoding.UTF8, "application/json")
        });
        using HttpClient dsHttp = new(dsHandler) { BaseAddress = new Uri(DeepSeekOptions.DefaultBaseUrl) };
        DeepSeekProvider ds = new(dsHttp, Options.Create(new DeepSeekOptions { ApiKey = "ds-key", Model = "deepseek-chat" }));

        TranslationBatchResult dsRes = await ds.TranslateBatchAsync(Batch(), CancellationToken.None);
        dsRes.IsSuccess.Should().BeTrue();
        dsRes.TokenUsage.Should().Be(new TokenUsage(320, 85, 200));
        using JsonDocument dsReqDoc = JsonDocument.Parse(dsHandler.Requests.Single().Body);
        dsReqDoc.RootElement.GetProperty("model").GetString().Should().Be("deepseek-chat");
        dsReqDoc.RootElement.GetProperty("temperature").GetDouble().Should().BeApproximately(0.1, 1e-6);
        dsReqDoc.RootElement.GetProperty("max_tokens").GetInt32().Should().Be(8192);
        dsReqDoc.RootElement.GetProperty("response_format").GetProperty("type").GetString().Should().Be("json_object");
        dsReqDoc.RootElement.GetProperty("messages").GetArrayLength().Should().Be(2);

        RecordingHandler oaHandler = new(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                choices = new[] { new { message = new { content = ValidInnerJson() } } },
                usage = new { prompt_tokens = 150, completion_tokens = 40 }
            }), Encoding.UTF8, "application/json")
        });
        using HttpClient oaHttp = new(oaHandler) { BaseAddress = new Uri(OpenAiOptions.DefaultBaseUrl) };
        OpenAiProvider oa = new(oaHttp, Options.Create(new OpenAiOptions { ApiKey = "oa-key", Model = "gpt-4o-mini" }));

        TranslationBatchResult oaRes = await oa.TranslateBatchAsync(Batch(), CancellationToken.None);
        oaRes.IsSuccess.Should().BeTrue();
        oaRes.TokenUsage.Should().Be(new TokenUsage(150, 40, 0));
        oaHandler.Requests.Single().Headers["Authorization"].Should().Be("Bearer oa-key");
    }

    [Theory]
    [InlineData(null, GeminiOptions.DefaultBaseUrl, false)]
    [InlineData("   ", GeminiOptions.DefaultBaseUrl, false)]
    [InlineData("gem-key", GeminiOptions.DefaultBaseUrl, true)]
    [InlineData(null, "http://localhost:8080/v1beta", true)]
    public void GeminiAndOpenAiOptions_IsConfigured_HandlesTrailingSlashAndKeys(
        string? apiKey, string baseUrl, bool expectedConfigured)
    {
        new GeminiOptions { ApiKey = apiKey, BaseUrl = baseUrl }.IsConfigured.Should().Be(expectedConfigured);
        string oaUrl = baseUrl == GeminiOptions.DefaultBaseUrl ? OpenAiOptions.DefaultBaseUrl : baseUrl;
        new OpenAiOptions { ApiKey = apiKey, BaseUrl = oaUrl }.IsConfigured.Should().Be(expectedConfigured);
    }

    private static ITranslationProvider CreateProvider(string name, RecordingHandler handler, string apiKey) => name switch
    {
        "deepseek" => new DeepSeekProvider(
            new HttpClient(handler) { BaseAddress = new Uri(DeepSeekOptions.DefaultBaseUrl) },
            Options.Create(new DeepSeekOptions { ApiKey = apiKey })),
        "gemini" => new GeminiProvider(
            new HttpClient(handler) { BaseAddress = new Uri(GeminiOptions.DefaultBaseUrl) },
            Options.Create(new GeminiOptions { ApiKey = apiKey })),
        "openai" => new OpenAiProvider(
            new HttpClient(handler) { BaseAddress = new Uri(OpenAiOptions.DefaultBaseUrl) },
            Options.Create(new OpenAiOptions { ApiKey = apiKey })),
        _ => throw new ArgumentOutOfRangeException(nameof(name))
    };

    private sealed record RecordedRequest(HttpMethod Method, string Uri, Dictionary<string, string> Headers, string Body);

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<RecordedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content is not null ? await request.Content.ReadAsStringAsync(cancellationToken) : string.Empty;
            Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, IEnumerable<string>> h in request.Headers)
                headers[h.Key] = string.Join(",", h.Value);
            Requests.Add(new RecordedRequest(request.Method, request.RequestUri?.ToString() ?? string.Empty, headers, body));
            return responder(request);
        }
    }
}
