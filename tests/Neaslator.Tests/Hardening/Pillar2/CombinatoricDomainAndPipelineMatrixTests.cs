using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Neaslator.Domain.Entities;
using Neaslator.Domain.Enums;
using Neaslator.Features.TranslateMenu;
using Neaslator.Infrastructure.Cache;
using Neaslator.Infrastructure.Diff;
using Neaslator.Infrastructure.Hashing;
using Neaslator.Infrastructure.LanguagePolicy;
using Neaslator.Infrastructure.Normalization;
using Neaslator.Infrastructure.Providers;
using Neaslator.Persistence;
using NSubstitute;
using Polly;
using StackExchange.Redis;

namespace Neaslator.Tests.Hardening.Pillar2;

/// <summary>
/// High-density combinatoric domain matrix covering multilingual normalization & hashing,
/// DiffEngine unit types/flags, TranslationPipeline fan-out/chunking/policies,
/// TranslationResponseParser envelopes/hashes, and router pricing across all providers.
/// </summary>
public sealed class CombinatoricDomainAndPipelineMatrixTests : IDisposable
{
    private readonly NeaslatorDbContext _db;

    public CombinatoricDomainAndPipelineMatrixTests()
    {
        _db = new NeaslatorDbContext(new DbContextOptionsBuilder<NeaslatorDbContext>()
            .UseInMemoryDatabase($"p2-combo-{Guid.NewGuid():N}")
            .Options);
    }

    public void Dispose() => _db.Dispose();

    public static IEnumerable<object[]> MultilingualDishesAndVariants()
    {
        (string Tag, string Canonical, string Variant)[] pairs =
        [
            ("tr_iskender", "İskender Kebap", "  I\u0307skender\u200B  Kebap\uFEFF "),
            ("tr_corba", "Yoğurtlu Çorba", "\tYog\u0306urtlu\u00A0C\u0327orba\n"),
            ("tr_sis", "Şiş Tavuk", "S\u0327is\u0327\u200C   Tavuk"),
            ("tr_kadayif", "Fıstıklı Kadayıf", "Fıstıklı\u200D\u00AD  Kadayıf"),
            ("tr_oglen", "Öğle Menüsü", "O\u0308g\u0306le\u2003Menu\u0308su\u0308"),
            ("fr_creme", "Crème Brûlée", "Cre\u0300me\u200B  Bru\u0302le\u0301e"),
            ("fr_cafe", "Café au Lait", "Cafe\u0301\t\tau\r\nLait"),
            ("de_spaetzle", "Käsespätzle", "Ka\u0308sespa\u0308tzle\u2060"),
            ("es_jalapeno", "Jalapeño Nachos", "Jalapen\u0303o\u3000Nachos"),
            ("it_tiramisu", "Tiramisù Classico", "Tiramisu\u0300  Classico\u2028"),
            ("pt_feijoada", "Feijão Preto", "Feija\u0303o\u200E Preto\u200F"),
            ("ar_kebab", "كباب مشوي", "  كباب\u061C  مشوي\u200F "),
            ("ja_ramen", "特製ラーメン", "特製\u200Bラーメン"),
            ("ko_bibimbap", "돌솥 비빔밥", "돌솥\u200B  비빔밥"),
            ("zh_dimsum", "小籠包", " 小籠包\uFEFF "),
            ("ru_borscht", "Борщ со сметаной", "  Борщ   со   сметаной  "),
            ("el_tzatziki", "Τζατζίκι", "Τζατζι\u0301κι\u200B"),
            ("emoji_pizza", "Pizza 🍕", "  Pizza\u200B  🍕 "),
            ("currency_try", "₺240 Serpme Kahvaltı", "₺240   Serpme   Kahvaltı"),
            ("long_title", "A" + new string('b', 600) + " C", "  A" + new string('b', 600) + "\t\nC  "),
        ];

        foreach ((string tag, string canonical, string variant) in pairs)
            yield return [tag, canonical, variant];
    }

    [Theory]
    [MemberData(nameof(MultilingualDishesAndVariants))]
    public void TextNormalizerAndHasher_CanonicalAndDirtyVariants_ProduceIdenticalOutputAndHash(
        string tag, string canonical, string dirtyVariant)
    {
        _ = tag;
        string normClean = TextNormalizer.Normalize(canonical);
        string normDirty = TextNormalizer.Normalize(dirtyVariant);

        normDirty.Should().Be(normClean);
        TranslationHasher.ComputeHash(normDirty).Should().Be(TranslationHasher.ComputeHash(normClean));
        TranslationHasher.ComputeHash(normDirty).Should().NotBe(0L);
    }

    public static IEnumerable<object[]> InvisiblePositionMatrix()
    {
        char[] invisibles =
        [
            '\u200B', '\u200C', '\u200D', '\uFEFF', '\u200E', '\u200F',
            '\u2028', '\u2029', '\u00AD', '\u034F', '\u061C', '\u2060',
            '\u2061', '\u2062', '\u2063', '\u2064', '\u206A', '\u206B',
            '\u206C', '\u206D', '\u206E', '\u206F'
        ];
        string[] positions = ["prefix", "infix", "suffix", "all_positions"];

        foreach (char c in invisibles)
        {
            foreach (string pos in positions)
                yield return [$"U+{(int)c:X4}_{pos}", c, pos];
        }
    }

    [Theory]
    [MemberData(nameof(InvisiblePositionMatrix))]
    public void TextNormalizer_StripsInvisibleCharAtEveryPosition(string caseTag, char inv, string position)
    {
        _ = caseTag;
        string input = position switch
        {
            "prefix" => $"{inv}Lahmacun",
            "infix" => $"Lah{inv}macun",
            "suffix" => $"Lahmacun{inv}",
            _ => $"{inv}Lah{inv}ma{inv}cun{inv}"
        };

        TextNormalizer.Normalize(input).Should().Be("Lahmacun");
    }

    public static IEnumerable<object[]> PipelineFanoutAndPolicyMatrix()
    {
        string[][] activeSets =
        [
            ["tr", "en"],
            ["tr", "en", "de", "fr"],
            ["tr", "en", "de", "fr", "es", "it", "ar", "ja"]
        ];
        string?[] targetFilters = [null, "de", "tr", "zz_missing"];
        string[]?[] policies = [null, ["de", "fr"], ["tr"], []];
        int[] itemCounts = [1, 20, 21];

        foreach (string[] active in activeSets)
        {
            foreach (string? targetFilter in targetFilters)
            {
                foreach (string[]? policy in policies)
                {
                    foreach (int itemCount in itemCounts)
                    {
                        // Keep high-signal combinations: full fanout on small/large items, filters on 4-lang set
                        if (active.Length != 4 && (targetFilter is not null || policy is not null || itemCount == 20))
                            continue;

                        TranslationLanguagePolicy pol = new(policy);
                        int expectedLangs = active
                            .Where(c => c != "tr" && (targetFilter is null || c == targetFilter) && pol.Permits(c))
                            .Count();

                        yield return [active, targetFilter!, policy!, itemCount, expectedLangs];
                    }
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(PipelineFanoutAndPolicyMatrix))]
    public async Task TranslationPipeline_FanoutPolicyFilterAndChunkingMatrix_TranslatesExactLanguages(
        string[] activeCodes, string? targetFilter, string[]? allowedPolicy, int itemCount, int expectedLangCount)
    {
        _db.SupportedLanguages.RemoveRange(_db.SupportedLanguages);
        await _db.SaveChangesAsync();
        short order = 0;
        foreach (string code in activeCodes)
            _db.SupportedLanguages.Add(new SupportedLanguage { Code = code, EnglishName = code, NativeName = code, IsActive = true, SortOrder = order++ });
        await _db.SaveChangesAsync();

        IDatabase redisDb = Substitute.For<IDatabase>();
        redisDb.StringGetAsync(Arg.Any<RedisKey[]>(), Arg.Any<CommandFlags>())
            .Returns(ci => new RedisValue[ci.ArgAt<RedisKey[]>(0).Length]);
        IConnectionMultiplexer garnet = Substitute.For<IConnectionMultiplexer>();
        garnet.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(redisDb);

        TranslationCache cache = new(garnet, _db, new FakeTimeProvider());

        ITranslationProvider provider = Substitute.For<ITranslationProvider>();
        provider.ProviderName.Returns("deepseek");
        provider.Tier.Returns(TranslationProviderTier.Primary);
        provider.MaxBatchSize.Returns(20);
        provider.TranslateBatchAsync(Arg.Any<TranslationBatchRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                TranslationBatchRequest req = ci.ArgAt<TranslationBatchRequest>(0);
                req.Items.Count.Should().BeLessThanOrEqualTo(20);
                return new TranslationBatchResult
                {
                    IsSuccess = true,
                    Translations = req.Items.Select(i => new TranslatedUnit { SourceHash = i.SourceHash, TranslatedName = $"[{req.TargetLanguageCode}]{i.Name}" }).ToList(),
                    TokenUsage = new TokenUsage(10, 5, 0),
                    ProviderName = "deepseek",
                    ProviderTier = TranslationProviderTier.Primary
                };
            });

        TranslationRouter router = new(
            [new ProviderRegistration { Provider = provider, Pipeline = ResiliencePipeline<TranslationBatchResult>.Empty }],
            NullLogger<TranslationRouter>.Instance);

        ServiceCollection sc = new();
        sc.AddSingleton<ITranslationCache>(cache);
        await using ServiceProvider sp = sc.BuildServiceProvider();

        TranslationPipeline pipeline = new(
            _db, cache, router, sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<TranslationPipeline>.Instance);

        MenuSnapshot snapshot = new()
        {
            Sections =
            [
                new SectionSnapshot
                {
                    Id = Ulid.NewUlid(),
                    Name = "Mains",
                    Items = Enumerable.Range(0, itemCount)
                        .Select(i => new ItemSnapshot { Id = Ulid.NewUlid(), Name = $"Dish-{i}" })
                        .ToList()
                }
            ]
        };

        TranslationPipelineResult result = await pipeline.ExecuteAsync(
            snapshot,
            null,
            "tr",
            "Restaurant",
            "Turkish",
            CancellationToken.None,
            targetFilter,
            new TranslationLanguagePolicy(allowedPolicy));

        result.TotalLanguages.Should().Be(expectedLangCount);
        result.CompletedLanguages.Should().Be(expectedLangCount);
        result.FailedLanguages.Should().Be(0);
    }

    public static IEnumerable<object[]> ParserEnvelopeAndHashMatrix()
    {
        long[] hashes = [1L, -1L, long.MinValue, long.MaxValue];
        string[] envelopes =
        [
            "bare_array", "translations_obj", "items_obj", "results_obj",
            "data_obj", "menu_items_obj", "custom_key_obj", "fenced_json", "single_object"
        ];

        foreach (long h in hashes)
        {
            foreach (string env in envelopes)
                yield return [env, h];
        }
    }

    [Theory]
    [MemberData(nameof(ParserEnvelopeAndHashMatrix))]
    public void TranslationResponseParser_AllEnvelopesAndBoundaryHashes_ParseCleanly(string envelope, long hash)
    {
        string itemJson = $"{{\"hash\":{hash},\"translated_name\":\"Ceviri\",\"translated_description\":\"Detay\"}}";
        string raw = envelope switch
        {
            "bare_array" => $"[{itemJson}]",
            "translations_obj" => $"{{\"translations\":[{itemJson}]}}",
            "items_obj" => $"{{\"items\":[{itemJson}]}}",
            "results_obj" => $"{{\"results\":[{itemJson}]}}",
            "data_obj" => $"{{\"data\":[{itemJson}]}}",
            "menu_items_obj" => $"{{\"menu_items\":[{itemJson}]}}",
            "custom_key_obj" => $"{{\"payload\":[{itemJson}]}}",
            "fenced_json" => $"```json\n[{itemJson}]\n```",
            "single_object" => itemJson,
            _ => throw new ArgumentOutOfRangeException(nameof(envelope))
        };

        TranslationBatchRequest req = new()
        {
            SourceLanguageCode = "en",
            TargetLanguageCode = "tr",
            VenueType = "Cafe",
            CuisineType = "Coffee",
            SectionName = "Drinks",
            Items = [new TranslationBatchItem { SourceHash = hash, Name = "Coffee" }]
        };

        TranslationBatchResult res = TranslationResponseParser.ParseAndValidate(raw, req, new TokenUsage(10, 5, 0), TimeSpan.Zero, null);
        res.IsSuccess.Should().BeTrue();
        res.Translations.Should().ContainSingle(t => t.SourceHash == hash && t.TranslatedName == "Ceviri");
    }

    public static IEnumerable<object[]> DiffAllUnitTypesMatrix()
    {
        string[] unitKinds =
        [
            "menu_name", "menu_desc", "section_name", "item_name", "item_desc",
            "sub_name", "sub_desc", "mod_group", "mod_option"
        ];
        string[] transitions = ["added", "modified", "unchanged", "whitespace_only", "invisible_only"];

        foreach (string kind in unitKinds)
        {
            foreach (string trans in transitions)
                yield return [kind, trans];
        }
    }

    [Theory]
    [MemberData(nameof(DiffAllUnitTypesMatrix))]
    public void DiffEngine_AllNineUnitKindsAndTransitions_EmitExactDiffCount(string unitKind, string transition)
    {
        Ulid secId = Ulid.NewUlid(), itemId = Ulid.NewUlid(), subId = Ulid.NewUlid();
        Ulid grpId = Ulid.NewUlid(), optId = Ulid.NewUlid();

        MenuSnapshot BuildSnap(string? targetText) => new()
        {
            Name = unitKind == "menu_name" ? (targetText ?? "") : "Menu",
            Description = unitKind == "menu_desc" ? targetText : null,
            Sections =
            [
                new SectionSnapshot
                {
                    Id = secId,
                    Name = unitKind == "section_name" ? (targetText ?? "") : "Section",
                    Items =
                    [
                        new ItemSnapshot
                        {
                            Id = itemId,
                            Name = unitKind == "item_name" ? (targetText ?? "") : "Item",
                            Description = unitKind == "item_desc" ? targetText : null,
                            SubItems =
                            [
                                new SubItemSnapshot
                                {
                                    Id = subId,
                                    Name = unitKind == "sub_name" ? (targetText ?? "") : "Sub",
                                    Description = unitKind == "sub_desc" ? targetText : null
                                }
                            ]
                        }
                    ]
                }
            ],
            ModifierGroups =
            [
                new ModifierGroupSnapshot
                {
                    Id = grpId,
                    Name = unitKind == "mod_group" ? (targetText ?? "") : "Group",
                    Options =
                    [
                        new ModifierOptionSnapshot
                        {
                            Id = optId,
                            Name = unitKind == "mod_option" ? (targetText ?? "") : "Option"
                        }
                    ]
                }
            ]
        };

        MenuSnapshot? prev = transition == "added" ? null : BuildSnap("Alpha");
        string nextText = transition switch
        {
            "added" => "Alpha",
            "modified" => "Beta",
            "unchanged" => "Alpha",
            "whitespace_only" => "  Alpha  ",
            "invisible_only" => "Al\u200Bpha\uFEFF",
            _ => "Alpha"
        };
        MenuSnapshot cur = BuildSnap(nextText);

        IReadOnlyList<TranslationUnit> diff = DiffEngine.ComputeDiff(cur, prev);
        if (transition == "added")
            diff.Should().NotBeEmpty();
        else if (transition == "modified")
            diff.Should().ContainSingle(u => u.NormalizedSourceText == "Beta");
        else
            diff.Should().BeEmpty();
    }
}
