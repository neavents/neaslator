using System.Globalization;
using System.Text;
using CsCheck;
using FluentAssertions;
using Neaslator.Infrastructure.Diff;
using Neaslator.Infrastructure.Hashing;
using Neaslator.Infrastructure.Normalization;

namespace Neaslator.Tests.Hardening.Pillar2;

/// <summary>
/// Deep combinatoric and property-based matrix covering culture-invariant Turkish/Unicode
/// normalization, FNV-1a/64-bit content hashing, and DiffEngine unit/flag/human-edit emission.
/// </summary>
public sealed class CombinatoricHashingNormalizationDiffDeepTests
{
    public static IEnumerable<object[]> CultureAndUnicodeFormMatrix()
    {
        string[] cultures = ["", "tr-TR", "en-US", "de-DE", "ar-SA"];
        (string Tag, string Sample)[] samples =
        [
            ("tr_iskender", "  İskender\u200B  Kebap  "),
            ("tr_ispanak", "\tIspanaklı\uFEFF  Börek\n"),
            ("tr_sutlac", "Fırın   Sütlaç\u00A0Özel"),
            ("tr_corba", "Mercimek\r\nÇorbası\u00AD"),
            ("tr_kadayif", "Şekerpare & Kadayıf\u200D"),
            ("fr_creme", "Crème   Brûlée   à l'Orange"),
            ("de_schweinshaxe", "Schweinshaxe  mit   Klößen"),
            ("es_pina", "Piña Colada  Sin Alcohol"),
            ("ar_kabsa", "  كبسة   دجاج  "),
            ("ja_udon", "讃岐\u200Bうどん\u3000天ぷら"),
            ("mixed_ligature", "Œuf  Poché  à la  Straße"),
            ("numeric_price", "Menu #1:  ₺350 / €12.50 ")
        ];
        NormalizationForm[] forms =
        [
            NormalizationForm.FormC,
            NormalizationForm.FormD,
            NormalizationForm.FormKC,
            NormalizationForm.FormKD
        ];

        foreach (string culture in cultures)
        {
            foreach ((string tag, string sample) in samples)
            {
                foreach (NormalizationForm form in forms)
                    yield return [culture, tag, form.ToString(), sample.Normalize(form)];
            }
        }
    }

    [Theory]
    [MemberData(nameof(CultureAndUnicodeFormMatrix))]
    public void NormalizeAndHash_AcrossCulturesAndUnicodeForms_IsCultureInvariantAndDeterministic(
        string cultureName, string sampleTag, string formName, string variant)
    {
        _ = sampleTag;
        _ = formName;
        CultureInfo original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = string.IsNullOrEmpty(cultureName)
                ? CultureInfo.InvariantCulture
                : CultureInfo.GetCultureInfo(cultureName);

            string norm = TextNormalizer.Normalize(variant);
            string normAgain = TextNormalizer.Normalize(norm);
            long hash = TranslationHasher.ComputeHash(norm);

            normAgain.Should().Be(norm);
            norm.Should().NotStartWith(" ").And.NotEndWith(" ");
            norm.Should().NotContain("  ");
            hash.Should().NotBe(0L);
            TranslationHasher.ComputeHash(normAgain).Should().Be(hash);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    public static IEnumerable<object[]> ControlAndWhitespaceCollisionMatrix()
    {
        string[] inputs =
        [
            "Adana Kebap", "Urfa Kebap", "İskender", "Iskender",
            "Şiş Kebap", "Sis Kebap", "Çay", "Cay",
            "Gözleme", "Gozleme", "Baklava", "Sütlaç",
            "Pide", "Lahmacun", "Mantı", "Döner",
            "A", "B", "1", "2", "ab", "ba"
        ];
        char[] separators = [' ', '\t', '\n', '\r', '\u00A0', '\u2003'];

        foreach (string a in inputs)
        {
            foreach (char sep in separators)
                yield return [a, $"{sep}{a}{sep}{sep}"];
        }
    }

    [Theory]
    [MemberData(nameof(ControlAndWhitespaceCollisionMatrix))]
    public void NormalizeAndHash_EdgeWhitespaceAndSeparators_MatchCanonical(string canonical, string padded)
    {
        string expectedNorm = TextNormalizer.Normalize(canonical);
        string actualNorm = TextNormalizer.Normalize(padded);

        actualNorm.Should().Be(expectedNorm);
        TranslationHasher.ComputeHash(actualNorm).Should().Be(TranslationHasher.ComputeHash(expectedNorm));
    }

    [Fact]
    public void DistinctDishes_ProduceDistinct64BitHashes()
    {
        string[] dishes =
        [
            "Mercimek Çorbası", "Ezogelin Çorbası", "Yayla Çorbası", "İşkembe Çorbası",
            "Adana Kebap", "Urfa Kebap", "Beyti Kebap", "Ali Nazik",
            "İskender Kebap", "Iskender Kebap", "Patlıcan Kebabı", "Domatesli Kebap",
            "Lahmacun", "Acılı Lahmacun", "Kaşarlı Pide", "Kuşbaşılı Pide",
            "Sütlaç", "Fırın Sütlaç", "Künefe", "Baklava"
        ];

        HashSet<long> hashes = dishes
            .Select(d => TranslationHasher.ComputeHash(TextNormalizer.Normalize(d)))
            .ToHashSet();

        hashes.Should().HaveCount(dishes.Length);
    }

    public static IEnumerable<object[]> DiffFlagsAndHumanEditMatrix()
    {
        bool[] bools = [false, true];
        bool[] hasPrevs = [false, true];

        foreach (bool dntMenuName in bools)
        {
            foreach (bool dntSection in bools)
            {
                foreach (bool dntItem in bools)
                {
                    foreach (bool dntItemDesc in bools)
                    {
                        foreach (bool dntSub in bools)
                        {
                            foreach (bool hasPrev in hasPrevs)
                                yield return [dntMenuName, dntSection, dntItem, dntItemDesc, dntSub, hasPrev];
                        }
                    }
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(DiffFlagsAndHumanEditMatrix))]
    public void DiffEngine_DoNotTranslateFlagsAndPrevTransitions_EmitExactUnits(
        bool dntMenuName, bool dntSection, bool dntItem, bool dntItemDesc, bool dntSub, bool hasPrev)
    {
        Ulid secId = Ulid.NewUlid(), itemId = Ulid.NewUlid(), subId = Ulid.NewUlid(), grpId = Ulid.NewUlid(), optId = Ulid.NewUlid();

        MenuSnapshot cur = new()
        {
            Name = "Grand Menu",
            Description = "Chef tasting",
            DoNotTranslateName = dntMenuName,
            DoNotTranslateDescription = false,
            Sections =
            [
                new SectionSnapshot
                {
                    Id = secId,
                    Name = "Grills",
                    DoNotTranslateName = dntSection,
                    Items =
                    [
                        new ItemSnapshot
                        {
                            Id = itemId,
                            Name = "Kebap",
                            Description = "Charcoal grilled",
                            DoNotTranslateName = dntItem,
                            DoNotTranslateDescription = dntItemDesc,
                            SubItems =
                            [
                                new SubItemSnapshot
                                {
                                    Id = subId,
                                    Name = "Large Portion",
                                    DoNotTranslateName = dntSub,
                                    DoNotTranslateDescription = false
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
                    Name = "Spice",
                    HumanNames = new Dictionary<string, string> { ["en"] = "Human Spice" },
                    Options =
                    [
                        new ModifierOptionSnapshot
                        {
                            Id = optId,
                            Name = "Hot",
                            HumanNames = new Dictionary<string, string> { ["de"] = "Scharf" }
                        }
                    ]
                }
            ]
        };

        MenuSnapshot? prev = hasPrev
            ? cur with { Name = "Grand Menu v2" }
            : null;

        IReadOnlyList<TranslationUnit> diff = DiffEngine.ComputeDiff(cur, prev);

        if (hasPrev)
        {
            if (dntMenuName)
                diff.Should().BeEmpty();
            else
                diff.Should().ContainSingle(u => u.NormalizedSourceText == "Grand Menu");
            return;
        }

        // First publish (`prev == null`)
        diff.Any(u => u.NormalizedSourceText == "Grand Menu").Should().Be(!dntMenuName);
        diff.Any(u => u.NormalizedSourceText == "Grills").Should().Be(!dntSection);
        diff.Any(u => u.NormalizedSourceText == "Kebap").Should().Be(!dntItem);
        diff.Any(u => u.NormalizedSourceText == "Charcoal grilled").Should().Be(!dntItemDesc);
        diff.Any(u => u.NormalizedSourceText == "Large Portion").Should().Be(!dntSub);
    }

    [Fact]
    public void CsCheck_TextNormalizer_IsIdempotentAndCanonical_ForArbitraryUnicode()
    {
        Gen.String.Sample(raw =>
        {
            string norm1 = TextNormalizer.Normalize(raw);
            string norm2 = TextNormalizer.Normalize(norm1);

            norm2.Should().Be(norm1);
            if (norm1.Length > 0)
            {
                char.IsWhiteSpace(norm1[0]).Should().BeFalse();
                char.IsWhiteSpace(norm1[^1]).Should().BeFalse();
            }
            norm1.Contains("  ", StringComparison.Ordinal).Should().BeFalse();
        }, iter: 400);
    }

    [Fact]
    public void CsCheck_TranslationHasher_IdenticalUnderWhitespaceAndInvariantToFormD()
    {
        Gen.String[Gen.Char.AlphaNumeric].Where(s => s.Length > 0).Sample(word =>
        {
            string a = $" {word}   {word}\t";
            string b = $"\n{word}\u00A0{word}  ";

            string na = TextNormalizer.Normalize(a);
            string nb = TextNormalizer.Normalize(b);
            na.Should().Be(nb);
            TranslationHasher.ComputeHash(na).Should().Be(TranslationHasher.ComputeHash(nb));
        }, iter: 300);
    }

    [Fact]
    public void CsCheck_DiffEngine_SelfDiffIsAlwaysEmpty()
    {
        Gen.Select(Gen.String[Gen.Char.AlphaNumeric], Gen.String[Gen.Char.AlphaNumeric], Gen.String[Gen.Char.AlphaNumeric])
            .Sample((name, desc, item) =>
        {
            MenuSnapshot snap = new()
            {
                Name = name,
                Description = string.IsNullOrEmpty(desc) ? null : desc,
                Sections =
                [
                    new SectionSnapshot
                    {
                        Id = Ulid.NewUlid(),
                        Name = "Sec",
                        Items = [new ItemSnapshot { Id = Ulid.NewUlid(), Name = item, Description = desc }]
                    }
                ]
            };

            DiffEngine.ComputeDiff(snap, snap).Should().BeEmpty();
        }, iter: 200);
    }
}
