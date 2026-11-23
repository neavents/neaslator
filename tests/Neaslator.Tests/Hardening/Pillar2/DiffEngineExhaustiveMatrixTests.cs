using CsCheck;
using FluentAssertions;
using Neaslator.Domain.Enums;
using Neaslator.Infrastructure.Diff;

namespace Neaslator.Tests.Hardening.Pillar2;

/// <summary>
/// Exhaustive matrix and CsCheck property-based tests for <see cref="DiffEngine"/> across
/// menu titles/descriptions, sections, items, sub-items, modifier groups/options, opt-out flags,
/// reordering invariance, and whitespace/invisible-only edits.
/// </summary>
public sealed class DiffEngineExhaustiveMatrixTests
{
    [Theory]
    [InlineData(false, false, 2)]
    [InlineData(true, false, 1)]
    [InlineData(false, true, 1)]
    [InlineData(true, true, 0)]
    public void ComputeDiff_MenuTitleAndDescriptionOptOutFlags_Respected(bool dntName, bool dntDesc, int expectedUnits)
    {
        MenuSnapshot snap = new()
        {
            Name = "Yaz Menüsü",
            Description = "Taze mezeler",
            DoNotTranslateName = dntName,
            DoNotTranslateDescription = dntDesc,
            Sections = []
        };

        IReadOnlyList<TranslationUnit> units = DiffEngine.ComputeDiff(snap, null);
        units.Should().HaveCount(expectedUnits);
        if (!dntName) units.Should().Contain(u => u.UnitType == TranslationUnitType.MenuName);
        if (!dntDesc) units.Should().Contain(u => u.UnitType == TranslationUnitType.MenuDescription);
    }

    [Theory]
    [InlineData(false, false, false, false, 4)]
    [InlineData(true, false, false, false, 3)]
    [InlineData(false, true, false, false, 3)]
    [InlineData(false, false, true, false, 3)]
    [InlineData(false, false, false, true, 3)]
    [InlineData(true, true, true, true, 0)]
    public void ComputeDiff_SubItemAndItemOptOutMatrix_EmitsExactUnits(
        bool itemDntName, bool itemDntDesc, bool subDntName, bool subDntDesc, int expectedCount)
    {
        Ulid secId = Ulid.NewUlid();
        Ulid itemId = Ulid.NewUlid();
        Ulid subId = Ulid.NewUlid();

        MenuSnapshot snap = new()
        {
            Sections =
            [
                new SectionSnapshot
                {
                    Id = secId,
                    Name = "Kebaplar",
                    DoNotTranslateName = true,
                    Items =
                    [
                        new ItemSnapshot
                        {
                            Id = itemId,
                            Name = "Adana",
                            Description = "Acılı kıyma",
                            DoNotTranslateName = itemDntName,
                            DoNotTranslateDescription = itemDntDesc,
                            SubItems =
                            [
                                new SubItemSnapshot
                                {
                                    Id = subId,
                                    Name = "1.5 Porsiyon",
                                    Description = "Bol salata ile",
                                    DoNotTranslateName = subDntName,
                                    DoNotTranslateDescription = subDntDesc
                                }
                            ]
                        }
                    ]
                }
            ]
        };

        IReadOnlyList<TranslationUnit> units = DiffEngine.ComputeDiff(snap, null);
        units.Should().HaveCount(expectedCount);
    }

    [Theory]
    [InlineData("Soup", "  Soup  ", 0)]
    [InlineData("Soup", "Soup\u200B", 0)]
    [InlineData("İskender", "I\u0307skender", 0)]
    [InlineData("Soup", "Tomato Soup", 1)]
    public void ComputeDiff_PreviousSnapshotWhitespaceOrInvisibleEdits_EmitZeroUnits(
        string prevName, string curName, int expectedUnits)
    {
        Ulid secId = Ulid.NewUlid();
        Ulid itemId = Ulid.NewUlid();

        MenuSnapshot prev = new()
        {
            Sections = [new SectionSnapshot { Id = secId, Name = "Starters", Items = [new ItemSnapshot { Id = itemId, Name = prevName }] }]
        };
        MenuSnapshot cur = new()
        {
            Sections = [new SectionSnapshot { Id = secId, Name = "Starters", Items = [new ItemSnapshot { Id = itemId, Name = curName }] }]
        };

        DiffEngine.ComputeDiff(cur, prev).Should().HaveCount(expectedUnits);
    }

    [Fact]
    public void ComputeDiff_ReorderingAllCollections_ProducesZeroUnits()
    {
        Ulid s1 = Ulid.NewUlid(), s2 = Ulid.NewUlid();
        Ulid i1 = Ulid.NewUlid(), i2 = Ulid.NewUlid();
        Ulid sub1 = Ulid.NewUlid(), sub2 = Ulid.NewUlid();
        Ulid mg1 = Ulid.NewUlid(), mg2 = Ulid.NewUlid();
        Ulid mo1 = Ulid.NewUlid(), mo2 = Ulid.NewUlid();

        ItemSnapshot item1 = new()
        {
            Id = i1, Name = "Dish 1", Description = "Desc 1",
            SubItems = [new SubItemSnapshot { Id = sub1, Name = "Small" }, new SubItemSnapshot { Id = sub2, Name = "Large" }]
        };
        ItemSnapshot item2 = new() { Id = i2, Name = "Dish 2", Description = "Desc 2" };
        SectionSnapshot sec1 = new() { Id = s1, Name = "Sec 1", Items = [item1, item2] };
        SectionSnapshot sec2 = new() { Id = s2, Name = "Sec 2", Items = [] };
        ModifierGroupSnapshot g1 = new() { Id = mg1, Name = "Milk", Options = [new ModifierOptionSnapshot { Id = mo1, Name = "Oat" }, new ModifierOptionSnapshot { Id = mo2, Name = "Soy" }] };
        ModifierGroupSnapshot g2 = new() { Id = mg2, Name = "Syrup", Options = [] };

        MenuSnapshot a = new() { Name = "Menu", Description = "Desc", Sections = [sec1, sec2], ModifierGroups = [g1, g2] };
        MenuSnapshot reordered = new()
        {
            Name = "Menu",
            Description = "Desc",
            Sections = [sec2, sec1 with { Items = [item2, item1 with { SubItems = [item1.SubItems[1], item1.SubItems[0]] }] }],
            ModifierGroups = [g2, g1 with { Options = [g1.Options[1], g1.Options[0]] }]
        };

        DiffEngine.ComputeDiff(reordered, a).Should().BeEmpty();
    }

    [Theory]
    [InlineData(null, "Fresh herbs", 1)]
    [InlineData("", "Fresh herbs", 1)]
    [InlineData("Fresh herbs", null, 0)]
    [InlineData("Fresh herbs", "", 0)]
    [InlineData("Fresh herbs", "Fresh herbs", 0)]
    [InlineData("Fresh herbs", "Roasted garlic", 1)]
    public void ComputeDiff_ItemAndSubItemDescriptionTransitions_BehaveConsistently(
        string? prevDesc, string? curDesc, int expectedDescUnits)
    {
        Ulid secId = Ulid.NewUlid();
        Ulid itemId = Ulid.NewUlid();
        Ulid subId = Ulid.NewUlid();

        MenuSnapshot prev = new()
        {
            Sections =
            [
                new SectionSnapshot
                {
                    Id = secId, Name = "Mains",
                    Items = [new ItemSnapshot { Id = itemId, Name = "Steak", Description = prevDesc, SubItems = [new SubItemSnapshot { Id = subId, Name = "Medium", Description = prevDesc }] }]
                }
            ]
        };
        MenuSnapshot cur = new()
        {
            Sections =
            [
                new SectionSnapshot
                {
                    Id = secId, Name = "Mains",
                    Items = [new ItemSnapshot { Id = itemId, Name = "Steak", Description = curDesc, SubItems = [new SubItemSnapshot { Id = subId, Name = "Medium", Description = curDesc }] }]
                }
            ]
        };

        IReadOnlyList<TranslationUnit> diff = DiffEngine.ComputeDiff(cur, prev);
        diff.Count(u => u.UnitType == TranslationUnitType.ItemDescription).Should().Be(expectedDescUnits * 2);
    }

    [Fact]
    public void ComputeDiff_CsCheck_SelfDiffIsAlwaysEmpty_AndNewNonBlankUnitIsAlwaysDetected()
    {
        Gen.String[1, 30].Where(s => !string.IsNullOrWhiteSpace(s)).List[1, 5]
            .Sample(names =>
            {
                Ulid secId = Ulid.NewUlid();
                List<ItemSnapshot> items = names.Select(n => new ItemSnapshot { Id = Ulid.NewUlid(), Name = n }).ToList();
                MenuSnapshot snap = new()
                {
                    Name = "Menu",
                    Sections = [new SectionSnapshot { Id = secId, Name = "Section", Items = items }]
                };

                DiffEngine.ComputeDiff(snap, snap).Should().BeEmpty();

                MenuSnapshot withExtra = snap with
                {
                    Sections =
                    [
                        snap.Sections[0] with
                        {
                            Items = [.. items, new ItemSnapshot { Id = Ulid.NewUlid(), Name = "New Dish 99" }]
                        }
                    ]
                };

                IReadOnlyList<TranslationUnit> diff = DiffEngine.ComputeDiff(withExtra, snap);
                diff.Should().ContainSingle(u => u.UnitType == TranslationUnitType.ItemName && u.NormalizedSourceText == "New Dish 99");
            }, iter: 200);
    }
}
