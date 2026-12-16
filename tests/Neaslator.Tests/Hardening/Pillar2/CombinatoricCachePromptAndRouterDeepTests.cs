using System.Text.Json;
using CsCheck;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Neaslator.Domain.Enums;
using Neaslator.Infrastructure.Providers;
using NSubstitute;
using Polly;
using Polly.CircuitBreaker;

namespace Neaslator.Tests.Hardening.Pillar2;

/// <summary>
/// Deep combinatoric matrix covering TranslationPromptBuilder escaping, TranslationResponseParser
/// edge/adversarial shapes, TranslationRouter multi-provider failover permutations, and health registry states.
/// </summary>
public sealed class CombinatoricCachePromptAndRouterDeepTests
{
    public static IEnumerable<object[]> PromptEscapingMatrix()
    {
        string[] venues = ["Fine Dining", "Street \"Food\" & Co.", "Kafe\nAlt\tKat", "Bakery \\ Patisserie"];
        string[] cuisines = ["Turkish", "İtalyan & Français", "{\"role\":\"system\"}", "Seafood <script>"];
        string[] items = ["Kebap \"Özel\"", "Line1\nLine2", "Tab\tSeparated", "Back\\Slash", "Normal Soup"];
        int[] counts = [1, 3];

        foreach (string v in venues)
        {
            foreach (string c in cuisines)
            {
                foreach (string i in items)
                {
                    foreach (int cnt in counts)
                        yield return [v, c, i, cnt];
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(PromptEscapingMatrix))]
    public void PromptBuilder_SpecialCharactersAndJsonInjection_ProducesValidJsonAndPreservesAllHashes(
        string venue, string cuisine, string itemText, int itemCount)
    {
        string sys = TranslationPromptBuilder.BuildSystemPrompt(venue, cuisine, "Turkish", "English");
        sys.Should().Contain(TranslationPromptBuilder.SanitizeContext(venue, "Restaurant"))
            .And.Contain(TranslationPromptBuilder.SanitizeContext(cuisine, "General"))
            .And.Contain("translations");

        List<TranslationBatchItem> batch = Enumerable.Range(0, itemCount)
            .Select(idx => new TranslationBatchItem
            {
                SourceHash = 1000L + idx,
                Name = $"{itemText} #{idx}",
                Description = $"Desc: {itemText}"
            })
            .ToList();

        string userJson = TranslationPromptBuilder.BuildUserPayload("Section \"Main\" & Grills", batch);
        using JsonDocument doc = JsonDocument.Parse(userJson);
        doc.RootElement.GetProperty("section_name").GetString().Should().Be("Section \"Main\" & Grills");
        JsonElement itemsEl = doc.RootElement.GetProperty("items");
        itemsEl.GetArrayLength().Should().Be(itemCount);
        for (int idx = 0; idx < itemCount; idx++)
        {
            itemsEl[idx].GetProperty("id").GetInt32().Should().Be(idx);
            itemsEl[idx].TryGetProperty("hash", out _).Should().BeFalse();
            itemsEl[idx].GetProperty("name").GetString().Should().Be($"{itemText} #{idx}");
        }
    }

    public static IEnumerable<object[]> ParserFailureAndEdgeMatrix()
    {
        yield return ["empty_string", "", false, 0];
        yield return ["whitespace_only", "   \r\n\t  ", false, 0];
        yield return ["invalid_json", "{not valid json", false, 0];
        yield return ["empty_array", "[]", false, 0];
        yield return ["empty_translations_prop", "{\"translations\":[]}", false, 0];
        yield return ["null_translated_name", "{\"translations\":[{\"hash\":101,\"translated_name\":null}]}", false, 0];
        yield return ["empty_translated_name", "{\"translations\":[{\"hash\":101,\"translated_name\":\"  \"}]}", false, 0];
        yield return ["wrong_hash_value", "{\"translations\":[{\"hash\":999,\"translated_name\":\"Soup\"}]}", false, 0];
        yield return ["string_hash_mismatch", "{\"translations\":[{\"hash\":\"not_num\",\"translated_name\":\"Soup\"}]}", false, 0];
        yield return ["partial_missing_second_item", "{\"translations\":[{\"hash\":101,\"translated_name\":\"Soup\"}]}", false, 1];
        yield return ["duplicate_hash_for_single_item", "{\"translations\":[{\"hash\":101,\"translated_name\":\"A\"},{\"hash\":101,\"translated_name\":\"B\"}]}", false, 0];
        yield return ["extra_unknown_hash_with_valid", "{\"translations\":[{\"hash\":101,\"translated_name\":\"Soup\"},{\"hash\":999,\"translated_name\":\"Extra\"}]}", false, 0];
        yield return ["fenced_json_with_crlf", "```json\r\n{\"translations\":[{\"hash\":101,\"translated_name\":\"Soup\"}]}\r\n```", true, 0];
        yield return ["fenced_plain_with_leading_prose", "Here is the output:\n```\n[{\"hash\":101,\"translated_name\":\"Soup\"}]\n```\nDone!", false, 0];
        yield return ["uppercase_keys_camel", "{\"Translations\":[{\"Hash\":101,\"TranslatedName\":\"Soup\",\"TranslatedDescription\":\"Hot\"}]}", false, 0];
        yield return ["results_envelope", "{\"results\":[{\"hash\":101,\"translated_name\":\"Soup\"}]}", true, 0];
        yield return ["data_envelope", "{\"data\":[{\"hash\":101,\"translated_name\":\"Soup\"}]}", true, 0];
        yield return ["menu_items_envelope", "{\"menu_items\":[{\"hash\":101,\"translated_name\":\"Soup\"}]}", true, 0];
        yield return ["echoed_request_envelope", "{\"section_name\":\"Soups\",\"items\":[{\"hash\":101,\"translated_name\":\"Soup\"}]}", true, 0];
    }

    [Theory]
    [MemberData(nameof(ParserFailureAndEdgeMatrix))]
    public void ResponseParser_MalformedPartialAndValidEnvelopes_EnforcesValidation(
        string caseTag, string raw, bool expectedSuccess, int requestedExtraCount)
    {
        _ = caseTag;
        List<TranslationBatchItem> items = [new TranslationBatchItem { SourceHash = 101L, Name = "Çorba" }];
        if (requestedExtraCount > 0)
            items.Add(new TranslationBatchItem { SourceHash = 202L, Name = "Kebap" });

        TranslationBatchRequest req = new()
        {
            SourceLanguageCode = "tr",
            TargetLanguageCode = "en",
            VenueType = "Restaurant",
            CuisineType = "Turkish",
            SectionName = "Mains",
            Items = items
        };

        TranslationBatchResult result = TranslationResponseParser.ParseAndValidate(
            raw, req, new TokenUsage(12, 8, 4), TimeSpan.FromMilliseconds(42), null);

        result.IsSuccess.Should().Be(expectedSuccess);
        if (!expectedSuccess)
            result.ErrorMessage.Should().NotBeNullOrWhiteSpace();
    }

    public static IEnumerable<object[]> ThreeProviderRouterStateMatrix()
    {
        // Primary(DeepSeek), Secondary(Gemini), Degraded(OpenAI)
        // States: 0 = Succeeds, 1 = RetryableFailure, 2 = NonRetryableFailure, 3 = Unavailable, 4 = BrokenCircuitException
        int[] states = [0, 1, 2, 3, 4];
        foreach (int ds in states)
        {
            foreach (int gm in states)
            {
                foreach (int oa in states)
                {
                    // Skip redundant combinations where ds==0 and gm/oa vary arbitrarily unless gm=0 or gm=3
                    if (ds == 0 && (gm is 1 or 2 or 4 || oa is 1 or 2 or 4))
                        continue;

                    string? expectedProvider = ds == 0 ? "deepseek"
                        : gm == 0 ? "gemini"
                        : oa == 0 ? "openai"
                        : null;
                    yield return [ds, gm, oa, expectedProvider!];
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(ThreeProviderRouterStateMatrix))]
    public async Task TranslationRouter_AllThreeProviderFailurePermutations_FollowsStrictFallbackOrder(
        int deepSeekState, int geminiState, int openAiState, string? expectedWinner)
    {
        FakeTimeProvider clock = new(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));
        ProviderHealthRegistry health = new(clock);

        ProviderRegistration MakeReg(string name, TranslationProviderTier tier, int state)
        {
            CircuitBreakerStateProvider cb = new();
            health.Register(name, tier, $"{name}-model", state != 3, cb);

            ITranslationProvider p = Substitute.For<ITranslationProvider>();
            p.ProviderName.Returns(name);
            p.Tier.Returns(tier);
            p.TranslateBatchAsync(Arg.Any<TranslationBatchRequest>(), Arg.Any<CancellationToken>())
                .Returns(_ => state switch
                {
                    0 => Task.FromResult(new TranslationBatchResult
                    {
                        IsSuccess = true,
                        Translations = [new TranslatedUnit { SourceHash = 1L, TranslatedName = name }],
                        TokenUsage = new TokenUsage(100, 50, 20),
                        ProviderName = name,
                        ProviderTier = tier
                    }),
                    1 => Task.FromResult(new TranslationBatchResult
                    {
                        IsSuccess = false, Translations = [], TokenUsage = new(0, 0, 0), ErrorMessage = "429", IsRetryable = true
                    }),
                    2 => Task.FromResult(new TranslationBatchResult
                    {
                        IsSuccess = false, Translations = [], TokenUsage = new(0, 0, 0), ErrorMessage = "401", IsRetryable = false
                    }),
                    4 => Task.FromException<TranslationBatchResult>(new BrokenCircuitException("open")),
                    _ => Task.FromResult(new TranslationBatchResult
                    {
                        IsSuccess = false, Translations = [], TokenUsage = new(0, 0, 0), ErrorMessage = "unavail"
                    })
                });

            return new ProviderRegistration
            {
                Provider = p,
                Pipeline = ResiliencePipeline<TranslationBatchResult>.Empty,
                CircuitStateProvider = cb,
                IsAvailable = state != 3
            };
        }

        TranslationRouter router = new(
            [
                MakeReg("deepseek", TranslationProviderTier.Primary, deepSeekState),
                MakeReg("gemini", TranslationProviderTier.Secondary, geminiState),
                MakeReg("openai", TranslationProviderTier.Degraded, openAiState)
            ],
            NullLogger<TranslationRouter>.Instance,
            health);

        TranslationBatchRequest req = new()
        {
            SourceLanguageCode = "tr",
            TargetLanguageCode = "en",
            VenueType = "Cafe",
            CuisineType = "Coffee",
            SectionName = "Drinks",
            Items = [new TranslationBatchItem { SourceHash = 1L, Name = "Kahve" }]
        };

        if (expectedWinner is null)
        {
            Func<Task> act = () => router.TranslateAsync(req, CancellationToken.None);
            await act.Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("*All translation providers failed*");
        }
        else
        {
            TranslationBatchResult res = await router.TranslateAsync(req, CancellationToken.None);
            res.IsSuccess.Should().BeTrue();
            res.ProviderName.Should().Be(expectedWinner);
        }
    }

    public static IEnumerable<object[]> HealthRegistrySnapshotMatrix()
    {
        bool[] configuredFlags = [false, true];
        int[] successes = [0, 3];
        int[] failures = [0, 2];
        int[] fallbacks = [0, 1];

        foreach (bool cfg in configuredFlags)
        {
            foreach (int s in successes)
            {
                foreach (int f in failures)
                {
                    foreach (int fb in fallbacks)
                        yield return [cfg, s, f, fb];
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(HealthRegistrySnapshotMatrix))]
    public void ProviderHealthRegistry_TracksCountersAndCircuitStatesAccurately(
        bool configured, int successes, int failures, int fallbacks)
    {
        FakeTimeProvider clock = new(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));
        ProviderHealthRegistry registry = new(clock);
        CircuitBreakerStateProvider cb = new();

        registry.Register("deepseek", TranslationProviderTier.Primary, "deepseek-chat", configured, cb);
        registry.Register("gemini", TranslationProviderTier.Secondary, "gemini-2.5-flash", true, new CircuitBreakerStateProvider());
        for (int i = 0; i < successes; i++) registry.RecordSuccess("deepseek");
        for (int i = 0; i < failures; i++) registry.RecordFailure("deepseek", $"err-{i}");
        for (int i = 0; i < fallbacks; i++) registry.RecordFallback("deepseek", "gemini");

        IReadOnlyList<ProviderHealthSnapshot> snapshots = registry.Snapshot();
        snapshots.Should().Contain(x => x.ProviderName == "deepseek");
        ProviderHealthSnapshot snap = snapshots.Single(x => x.ProviderName == "deepseek");
        snap.Configured.Should().Be(configured);
        snap.TotalRequests.Should().Be(successes + failures);
        snap.TotalFailures.Should().Be(failures);
        snap.TotalFallbacksFrom.Should().Be(fallbacks);
        if (failures > 0)
            snap.LastFailureReason.Should().Be($"err-{failures - 1}");
        snapshots.Single(x => x.ProviderName == "gemini").TotalFallbacksTo.Should().Be(fallbacks);
    }

    [Fact]
    public void CsCheck_ResponseParser_ArbitraryBrokenStrings_NeverThrowsUnhandledExceptions()
    {
        TranslationBatchRequest req = new()
        {
            SourceLanguageCode = "tr",
            TargetLanguageCode = "en",
            VenueType = "Cafe",
            CuisineType = "Coffee",
            SectionName = "Drinks",
            Items = [new TranslationBatchItem { SourceHash = 42L, Name = "Çay" }]
        };

        Gen.String.Sample(raw =>
        {
            TranslationBatchResult res = TranslationResponseParser.ParseAndValidate(
                raw, req, new TokenUsage(1, 1, 0), TimeSpan.Zero, null);
            res.Should().NotBeNull();
        }, iter: 300);
    }
}
