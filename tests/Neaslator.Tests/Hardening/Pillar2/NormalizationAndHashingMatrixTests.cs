using System.Text;
using CsCheck;
using FluentAssertions;
using Neaslator.Infrastructure.Hashing;
using Neaslator.Infrastructure.Normalization;

namespace Neaslator.Tests.Hardening.Pillar2;

/// <summary>
/// Deep coverage of <see cref="TextNormalizer"/> and <see cref="TranslationHasher"/>:
/// all 22 stripped invisible characters, Turkish/French/German/Arabic/CJK NFC/NFD equivalence,
/// stackalloc vs ArrayPool buffer thresholds, and CsCheck property invariants.
/// </summary>
public sealed class NormalizationAndHashingMatrixTests
{
    public static IEnumerable<object[]> InvisibleCharacters()
    {
        char[] chars =
        [
            '\u200B', '\u200C', '\u200D', '\uFEFF', '\u200E', '\u200F',
            '\u2028', '\u2029', '\u00AD', '\u034F', '\u061C', '\u2060',
            '\u2061', '\u2062', '\u2063', '\u2064', '\u206A', '\u206B',
            '\u206C', '\u206D', '\u206E', '\u206F'
        ];
        foreach (char c in chars)
            yield return [$"U+{(int)c:X4}", c];
    }

    [Theory]
    [MemberData(nameof(InvisibleCharacters))]
    public void Normalize_StripsEveryDefinedInvisibleCharacter_AndProducesIdenticalHash(string _, char invisible)
    {
        string clean = "Adana Kebap";
        string dirty = $"Adana{invisible} {invisible}Kebap{invisible}";

        string normalized = TextNormalizer.Normalize(dirty);
        normalized.Should().Be(clean);
        TranslationHasher.ComputeHash(normalized).Should().Be(TranslationHasher.ComputeHash(clean));
    }

    [Theory]
    [MemberData(nameof(InvisibleCharacters))]
    public void Normalize_OnlyInvisibleChars_ReturnsEmptyAndHashZero(string _, char invisible)
    {
        string onlyInvisible = new(invisible, 5);
        string normalized = TextNormalizer.Normalize(onlyInvisible);
        normalized.Should().BeEmpty();
        TranslationHasher.ComputeHash(normalized).Should().Be(0L);
    }

    [Theory]
    [InlineData("   Soup   ", "Soup")]
    [InlineData("\tSoup\t", "Soup")]
    [InlineData("\r\nSoup\r\n", "Soup")]
    [InlineData("Tomato\t\t  \n  Soup", "Tomato Soup")]
    [InlineData("Tomato\u00A0Soup", "Tomato Soup")]
    [InlineData("Tomato\u2003Soup", "Tomato Soup")]
    [InlineData("Tomato\u3000Soup", "Tomato Soup")]
    [InlineData("   ", "")]
    [InlineData("", "")]
    public void Normalize_CollapsesAllUnicodeWhitespace(string input, string expected)
    {
        TextNormalizer.Normalize(input).Should().Be(expected);
    }

    [Theory]
    [InlineData("\u0130stanbul", "I\u0307stanbul")] // Turkish dotted capital İ NFC vs NFD
    [InlineData("Şiş Kebap", "S\u0327is\u0327 Kebap")]
    [InlineData("Yoğurtlu Çorba", "Yog\u0306urtlu C\u0327orba")]
    [InlineData("Öğle Menüsü", "O\u0308g\u0306le Menu\u0308su\u0308")]
    [InlineData("Crème Brûlée", "Cre\u0300me Bru\u0302le\u0301e")]
    [InlineData("Café au Lait", "Cafe\u0301 au Lait")]
    [InlineData("Käsespätzle", "Ka\u0308sespa\u0308tzle")]
    [InlineData("がぎぐげご", "か\u3099き\u3099く\u3099け\u3099こ\u3099")]
    public void Normalize_NfcAndNfdProduceIdenticalStringAndHash(string nfc, string nfd)
    {
        string normNfc = TextNormalizer.Normalize(nfc);
        string normNfd = TextNormalizer.Normalize(nfd);

        normNfc.Should().Be(normNfd);
        TranslationHasher.ComputeHash(normNfc).Should().Be(TranslationHasher.ComputeHash(normNfd));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(511)]
    [InlineData(512)]
    [InlineData(513)]
    [InlineData(1024)]
    [InlineData(4000)]
    [InlineData(10000)]
    public void Normalize_AndComputeHash_HandleStackallocAndArrayPoolBoundaries(int length)
    {
        string input = $"  {new string('ğ', length)}  {new string('ş', length)}  ";
        string normalized = TextNormalizer.Normalize(input);

        normalized.Length.Should().Be((length * 2) + 1);
        normalized.Should().NotStartWith(" ").And.NotEndWith(" ");
        long hash = TranslationHasher.ComputeHash(normalized);
        hash.Should().NotBe(0L);
        TranslationHasher.ComputeHash(normalized).Should().Be(hash);
    }

    [Theory]
    [InlineData("tr:İskender", "tr:iskender")]
    [InlineData("I", "ı")]
    [InlineData("İ", "i")]
    [InlineData("Soup", "soup")]
    [InlineData("Pizza Margherita", "Pizza  Margherita!")]
    [InlineData("100g", "100 g")]
    public void ComputeHash_CaseAndPunctuationSensitive_ProducesDistinctHashes(string left, string right)
    {
        long h1 = TranslationHasher.ComputeHash(TextNormalizer.Normalize(left));
        long h2 = TranslationHasher.ComputeHash(TextNormalizer.Normalize(right));
        h1.Should().NotBe(h2);
    }

    [Fact]
    public void CsCheck_Normalize_IsIdempotent_Trimmed_And_HasNoDoubleSpacesOrInvisibles()
    {
        char[] invisibleSet =
        [
            '\u200B', '\u200C', '\u200D', '\uFEFF', '\u200E', '\u200F',
            '\u2028', '\u2029', '\u00AD', '\u034F', '\u061C', '\u2060',
            '\u2061', '\u2062', '\u2063', '\u2064', '\u206A', '\u206B',
            '\u206C', '\u206D', '\u206E', '\u206F'
        ];

        Gen.String.Sample(s =>
        {
            string norm1 = TextNormalizer.Normalize(s);
            string norm2 = TextNormalizer.Normalize(norm1);

            norm2.Should().Be(norm1);
            if (norm1.Length > 0)
            {
                norm1[0].Should().NotBe(' ');
                norm1[^1].Should().NotBe(' ');
                norm1.Should().NotContain("  ");
            }
            foreach (char inv in invisibleSet)
                norm1.Should().NotContain(inv.ToString());

            long h1 = TranslationHasher.ComputeHash(norm1);
            long h2 = TranslationHasher.ComputeHash(norm1.Normalize(NormalizationForm.FormC));
            h1.Should().Be(h2);
        }, iter: 500);
    }
}
