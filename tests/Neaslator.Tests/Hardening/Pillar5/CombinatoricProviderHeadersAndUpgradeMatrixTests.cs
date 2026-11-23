using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Neaslator.Domain.Entities;
using Neaslator.Domain.Enums;
using Neaslator.Features.QualityUpgrade;
using Neaslator.Infrastructure.Cache;
using Neaslator.Infrastructure.Providers;
using Neaslator.Persistence;
using NSubstitute;
using StackExchange.Redis;

namespace Neaslator.Tests.Hardening.Pillar5;

/// <summary>
/// Deep combinatoric matrix covering outbound wire headers/payload contracts for
/// DeepSeek, Gemini, and OpenAI, plus QualityUpgradeJob tier-upgrade/anti-downgrade
/// guards and QualityUpgradeTracker state transitions.
/// </summary>
public sealed class CombinatoricProviderHeadersAndUpgradeMatrixTests
{
    public static IEnumerable<object[]> ProviderWireContractMatrix()
    {
        string[] providers = ["deepseek", "gemini", "openai"];
        bool[] withDescriptions = [false, true];
        int[] itemCounts = [1, 4];
        string[] targetLangs = ["en", "de", "fr", "ja"];

        foreach (string p in providers)
        {
            foreach (bool hasDesc in withDescriptions)
            {
                foreach (int count in itemCounts)
                {
                    foreach (string lang in targetLangs)
                        yield return [p, hasDesc, count, lang];
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(ProviderWireContractMatrix))]
    public async Task OutboundProviders_WireHeadersAndRequestBodies_MatchProviderProtocol(
        string providerName, bool withDescription, int itemCount, string targetLang)
    {
        string? capturedPath = null;
        string? capturedAuth = null;
        string? capturedGeminiKey = null;
        string? capturedBody = null;

        List<TranslationBatchItem> batchItems = Enumerable.Range(0, itemCount)
            .Select(i => new TranslationBatchItem
            {
                SourceHash = 5000L + i,
                Name = $"Kebap-{i}",
                Description = withDescription ? $"Izgara-{i}" : null
            })
            .ToList();

        CapturingHandler handler = new(async req =>
        {
            capturedPath = req.RequestUri?.AbsolutePath;
            capturedAuth = req.Headers.Authorization?.ToString();
            capturedGeminiKey = req.Headers.TryGetValues("x-goog-api-key", out IEnumerable<string>? keys) ? keys.FirstOrDefault() : null;
            capturedBody = req.Content is not null ? await req.Content.ReadAsStringAsync() : null;

            string innerJson = JsonSerializer.Serialize(new
            {
                translations = batchItems.Select(b => new
                {
                    hash = b.SourceHash,
                    translated_name = $"[{targetLang}] {b.Name}",
                    translated_description = withDescription ? $"[{targetLang}] {b.Description}" : null
                })
            });

            string wireBody = providerName == "gemini"
                ? JsonSerializer.Serialize(new
                {
                    candidates = new[] { new { content = new { parts = new[] { new { text = innerJson } } } } },
                    usageMetadata = new { promptTokenCount = 80, candidatesTokenCount = 24, cachedContentTokenCount = 12 }
                })
                : JsonSerializer.Serialize(new
                {
                    choices = new[] { new { message = new { content = innerJson } } },
                    usage = new
                    {
                        prompt_tokens = 80,
                        completion_tokens = 24,
                        prompt_cache_hit_tokens = 12,
                        prompt_tokens_details = new { cached_tokens = 12 }
                    }
                });

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(wireBody, Encoding.UTF8, "application/json")
            };
        });

        ITranslationProvider sut = providerName switch
        {
            "deepseek" => new DeepSeekProvider(
                ConfigureBearer(new HttpClient(handler) { BaseAddress = new Uri(DeepSeekOptions.DefaultBaseUrl) }, "ds-secret"),
                Options.Create(new DeepSeekOptions { ApiKey = "ds-secret" })),
            "gemini" => new GeminiProvider(
                new HttpClient(handler) { BaseAddress = new Uri(GeminiOptions.DefaultBaseUrl) },
                Options.Create(new GeminiOptions { ApiKey = "gm-secret" })),
            _ => new OpenAiProvider(
                ConfigureBearer(new HttpClient(handler) { BaseAddress = new Uri(OpenAiOptions.DefaultBaseUrl) }, "oa-secret"),
                Options.Create(new OpenAiOptions { ApiKey = "oa-secret" }))
        };

        TranslationBatchResult result = await sut.TranslateBatchAsync(new TranslationBatchRequest
        {
            SourceLanguageCode = "tr",
            TargetLanguageCode = targetLang,
            VenueType = "Restaurant",
            CuisineType = "Turkish",
            SectionName = "Mains",
            Items = batchItems
        }, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Translations.Should().HaveCount(itemCount);
        result.TokenUsage.CachedTokens.Should().Be(12);
        capturedBody.Should().NotBeNullOrWhiteSpace();
        using JsonDocument doc = JsonDocument.Parse(capturedBody!);

        if (providerName == "gemini")
        {
            capturedPath.Should().Contain(":generateContent");
            capturedAuth.Should().BeNull();
            capturedGeminiKey.Should().Be("gm-secret");
            doc.RootElement.TryGetProperty("system_instruction", out _).Should().BeTrue();
            doc.RootElement.GetProperty("generationConfig").GetProperty("responseMimeType").GetString()
                .Should().Be("application/json");
        }
        else
        {
            capturedPath.Should().EndWith("/chat/completions");
            capturedAuth.Should().StartWith("Bearer ");
            capturedGeminiKey.Should().BeNull();
            doc.RootElement.GetProperty("response_format").GetProperty("type").GetString()
                .Should().Be("json_object");
        }
    }

    public static IEnumerable<object[]> QualityUpgradeTierMatrix()
    {
        TranslationProviderTier[] storedTiers = [TranslationProviderTier.Primary, TranslationProviderTier.Secondary, TranslationProviderTier.Degraded];
        TranslationProviderTier[] routerTiers = [TranslationProviderTier.Primary, TranslationProviderTier.Secondary, TranslationProviderTier.Degraded];
        bool[] successFlags = [true, false];

        foreach (TranslationProviderTier stored in storedTiers)
        {
            foreach (TranslationProviderTier returned in routerTiers)
            {
                foreach (bool ok in successFlags)
                {
                    bool shouldCallCacheStore = stored > TranslationProviderTier.Primary && ok && returned < stored;
                    yield return [stored, returned, ok, shouldCallCacheStore];
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(QualityUpgradeTierMatrix))]
    public async Task QualityUpgradeJob_TierComparisonMatrix_PreventsDowngradesAndSameTierOverwrites(
        TranslationProviderTier storedTier, TranslationProviderTier returnedTier, bool routerSucceeded, bool expectedStoreCalled)
    {
        FakeTimeProvider clock = new(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));
        string dbName = $"qu-{Guid.NewGuid():N}";

        ServiceCollection services = new();
        services.AddDbContext<NeaslatorDbContext>(o => o.UseInMemoryDatabase(dbName));

        ITranslationCache cache = Substitute.For<ITranslationCache>();
        services.AddSingleton(cache);

        ITranslationRouter router = Substitute.For<ITranslationRouter>();
        router.TranslateAsync(Arg.Any<TranslationBatchRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                TranslationBatchRequest r = ci.ArgAt<TranslationBatchRequest>(0);
                return routerSucceeded
                    ? new TranslationBatchResult
                    {
                        IsSuccess = true,
                        Translations = r.Items.Select(i => new TranslatedUnit { SourceHash = i.SourceHash, TranslatedName = "Upgraded" }).ToList(),
                        TokenUsage = new(10, 5, 0),
                        ProviderName = returnedTier.ToString().ToLowerInvariant(),
                        ProviderTier = returnedTier
                    }
                    : new TranslationBatchResult
                    {
                        IsSuccess = false, Translations = [], TokenUsage = new(0, 0, 0), ErrorMessage = "fail"
                    };
            });
        services.AddSingleton(router);

        IDatabase redisDb = Substitute.For<IDatabase>();
        redisDb.StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<When>()).Returns(true);
        redisDb.ScriptEvaluateAsync(Arg.Any<string>(), Arg.Any<RedisKey[]>(), Arg.Any<RedisValue[]>(), Arg.Any<CommandFlags>()).Returns(RedisResult.Create(1));
        IConnectionMultiplexer garnet = Substitute.For<IConnectionMultiplexer>();
        garnet.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(redisDb);
        services.AddSingleton(new DistributedTranslationLock(garnet, clock));

        await using ServiceProvider sp = services.BuildServiceProvider();
        using (IServiceScope seed = sp.CreateScope())
        {
            NeaslatorDbContext db = seed.ServiceProvider.GetRequiredService<NeaslatorDbContext>();
            db.TranslationMemory.Add(new TranslationMemoryEntry
            {
                SourceHash = 9001L,
                NormalizedSourceText = "Çorba",
                SourceLanguageCode = "tr",
                TargetLanguageCode = "en",
                TranslatedText = "Initial",
                ProviderTier = storedTier,
                ProviderName = "seed",
                ConfidenceScore = 0.8f,
                CreatedAt = clock.GetUtcNow(),
                UpdatedAt = clock.GetUtcNow()
            });
            await db.SaveChangesAsync();
        }

        QualityUpgradeTracker tracker = new(clock);
        QualityUpgradeJob job = new(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<QualityUpgradeJob>.Instance, clock, tracker);
        await job.UpgradeDegradedEntries(CancellationToken.None);

        if (expectedStoreCalled)
        {
            await cache.Received(1).StoreAsync(
                9001L, "Çorba", "tr", "en", "Upgraded", returnedTier, Arg.Any<string>(), Arg.Any<float>(), Arg.Any<CancellationToken>());
        }
        else
        {
            await cache.DidNotReceive().StoreAsync(
                Arg.Any<long>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<TranslationProviderTier>(), Arg.Any<string>(), Arg.Any<float>(), Arg.Any<CancellationToken>());
        }

        QualityUpgradeStatus snap = tracker.Snapshot();
        snap.IsRunning.Should().BeFalse();
        snap.LastCompletedAt.Should().NotBeNull();
    }

    private static HttpClient ConfigureBearer(HttpClient client, string token)
    {
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private sealed class CapturingHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => responder(request);
    }
}
