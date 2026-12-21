using Neaslator.Domain.Enums;
using Neaslator.Infrastructure.Hashing;
using Neaslator.Infrastructure.Normalization;

namespace Neaslator.Infrastructure.Diff;

public static class DiffEngine
{
    public static IReadOnlyList<TranslationUnit> ComputeDiff(
        MenuSnapshot currentSnapshot,
        MenuSnapshot? previousSnapshot)
    {
        List<TranslationUnit> units = [];

        // The menu's own title and description, before any section.
        //
        // These were absent from the snapshot entirely, so they were never diffed, never sent to a
        // provider, and had nothing to assemble into the completed event. A menu translated into
        // twenty-nine languages kept its source title in all of them while its sections were
        // correctly translated — and coverage reported complete, truthfully, because the title had
        // never been one of the units it counted.
        //
        // Handled outside the two branches below because the rule is the same either way: emit when
        // the text differs from the previous snapshot, or when there is no previous snapshot. A
        // first snapshot taken before MenuSnapshot carried these fields deserialises with an empty
        // Name, so the first run after this change sees "" -> "Mezeler" and translates it, which is
        // exactly the backfill every existing menu needs.
        AddMenuUnits(units, currentSnapshot, previousSnapshot);
        AddModifierUnits(units, currentSnapshot, previousSnapshot);

        if (previousSnapshot is null)
        {
            foreach (SectionSnapshot section in currentSnapshot.Sections)
            {
                AddSectionUnits(units, section);
                foreach (ItemSnapshot item in section.Items)
                {
                    AddItemUnits(units, item, section.Id);
                    foreach (PortionOptionSnapshot portion in item.Portions)
                        AddPortionUnit(units, portion, section.Id);
                    foreach (SubItemSnapshot subItem in item.SubItems)
                        AddSubItemUnits(units, subItem, section.Id);
                }
            }
            return units;
        }

        Dictionary<Ulid, SectionSnapshot> previousSections =
            IndexById(previousSnapshot.Sections, s => s.Id);

        foreach (SectionSnapshot currentSection in currentSnapshot.Sections)
        {
            if (!previousSections.TryGetValue(currentSection.Id, out SectionSnapshot? prevSection))
            {
                AddSectionUnits(units, currentSection);
                foreach (ItemSnapshot item in currentSection.Items)
                {
                    AddItemUnits(units, item, currentSection.Id);
                    foreach (PortionOptionSnapshot portion in item.Portions)
                        AddPortionUnit(units, portion, currentSection.Id);
                    foreach (SubItemSnapshot subItem in item.SubItems)
                        AddSubItemUnits(units, subItem, currentSection.Id);
                }
                continue;
            }

            if (!currentSection.DoNotTranslateName)
            {
                string currentSectionNorm = TextNormalizer.Normalize(currentSection.Name);
                string prevSectionNorm = TextNormalizer.Normalize(prevSection.Name);
                if (prevSection.DoNotTranslateName || !currentSectionNorm.Equals(prevSectionNorm, StringComparison.Ordinal))
                    AddSectionUnit(units, currentSection);
            }

            if (!currentSection.DoNotTranslateDescription && !string.IsNullOrWhiteSpace(currentSection.Description))
            {
                string curSecDesc = TextNormalizer.Normalize(currentSection.Description.AsSpan());
                string prevSecDesc = TextNormalizer.Normalize((prevSection.Description ?? "").AsSpan());
                if (prevSection.DoNotTranslateDescription || !curSecDesc.Equals(prevSecDesc, StringComparison.Ordinal))
                    AddSectionDescriptionUnit(units, currentSection);
            }

            Dictionary<Ulid, ItemSnapshot> previousItems =
                IndexById(prevSection.Items, i => i.Id);

            foreach (ItemSnapshot currentItem in currentSection.Items)
            {
                if (!previousItems.TryGetValue(currentItem.Id, out ItemSnapshot? prevItem))
                {
                    AddItemUnits(units, currentItem, currentSection.Id);
                    foreach (PortionOptionSnapshot portion in currentItem.Portions)
                        AddPortionUnit(units, portion, currentSection.Id);
                    foreach (SubItemSnapshot subItem in currentItem.SubItems)
                        AddSubItemUnits(units, subItem, currentSection.Id);
                    continue;
                }

                if (!currentItem.DoNotTranslateName)
                {
                    string curName = TextNormalizer.Normalize(currentItem.Name);
                    string prevName = TextNormalizer.Normalize(prevItem.Name);
                    if (prevItem.DoNotTranslateName || !curName.Equals(prevName, StringComparison.Ordinal))
                        AddNameUnit(units, currentItem, currentSection.Id);
                }

                if (!currentItem.DoNotTranslateDescription)
                {
                    string curDesc = TextNormalizer.Normalize((currentItem.Description ?? "").AsSpan());
                    string prevDesc = TextNormalizer.Normalize((prevItem.Description ?? "").AsSpan());
                    if ((prevItem.DoNotTranslateDescription || !curDesc.Equals(prevDesc, StringComparison.Ordinal)) &&
                        !string.IsNullOrEmpty(currentItem.Description))
                        AddDescriptionUnit(units, currentItem, currentSection.Id);
                }

                Dictionary<Ulid, PortionOptionSnapshot> previousPortions =
                    IndexById(prevItem.Portions, p => p.Id);

                foreach (PortionOptionSnapshot currentPortion in currentItem.Portions)
                {
                    if (currentPortion.DoNotTranslate)
                        continue;

                    if (!previousPortions.TryGetValue(currentPortion.Id, out PortionOptionSnapshot? prevPortion))
                    {
                        AddPortionUnit(units, currentPortion, currentSection.Id);
                        continue;
                    }

                    string curPortion = TextNormalizer.Normalize(currentPortion.Label);
                    string prevPortionNorm = TextNormalizer.Normalize(prevPortion.Label);
                    if (prevPortion.DoNotTranslate || !curPortion.Equals(prevPortionNorm, StringComparison.Ordinal))
                        AddPortionUnit(units, currentPortion, currentSection.Id);
                }

                Dictionary<Ulid, SubItemSnapshot> previousSubItems =
                    IndexById(prevItem.SubItems, si => si.Id);

                foreach (SubItemSnapshot currentSubItem in currentItem.SubItems)
                {
                    if (!previousSubItems.TryGetValue(currentSubItem.Id, out SubItemSnapshot? prevSubItem))
                    {
                        AddSubItemUnits(units, currentSubItem, currentSection.Id);
                        continue;
                    }

                    if (!currentSubItem.DoNotTranslateName)
                    {
                        string curSubName = TextNormalizer.Normalize(currentSubItem.Name);
                        string prevSubName = TextNormalizer.Normalize(prevSubItem.Name);
                        if (prevSubItem.DoNotTranslateName || !curSubName.Equals(prevSubName, StringComparison.Ordinal))
                            AddSubItemNameUnit(units, currentSubItem, currentSection.Id);
                    }

                    if (!currentSubItem.DoNotTranslateDescription)
                    {
                        string curSubDesc = TextNormalizer.Normalize((currentSubItem.Description ?? "").AsSpan());
                        string prevSubDesc = TextNormalizer.Normalize((prevSubItem.Description ?? "").AsSpan());
                        if ((prevSubItem.DoNotTranslateDescription || !curSubDesc.Equals(prevSubDesc, StringComparison.Ordinal)) &&
                            !string.IsNullOrEmpty(currentSubItem.Description))
                            AddSubItemDescriptionUnit(units, currentSubItem, currentSection.Id);
                    }
                }
            }
        }

        return units;
    }

    /// <summary>Emits units for the menu's own title and description when they have changed.</summary>
    /// <remarks>
    /// Both ids are <see cref="Ulid.Empty"/>. The menu is not inside a section and is not an item,
    /// and the assembly step keys off <see cref="TranslationUnitType"/> rather than the ids, so
    /// inventing a synthetic id would be a value nothing reads and something a future reader would
    /// have to disprove.
    /// </remarks>
    private static void AddMenuUnits(
        List<TranslationUnit> units,
        MenuSnapshot current,
        MenuSnapshot? previous)
    {
        if (!current.DoNotTranslateName && !string.IsNullOrWhiteSpace(current.Name))
        {
            string normalized = TextNormalizer.Normalize(current.Name);
            string previousNormalized = TextNormalizer.Normalize(previous?.Name ?? "");

            if (previous?.DoNotTranslateName == true || !normalized.Equals(previousNormalized, StringComparison.Ordinal))
            {
                units.Add(new TranslationUnit
                {
                    SourceHash = TranslationHasher.ComputeHash(normalized),
                    NormalizedSourceText = normalized,
                    UnitType = TranslationUnitType.MenuName,
                    ParentSectionId = Ulid.Empty,
                    ItemId = Ulid.Empty
                });
            }
        }

        if (!current.DoNotTranslateDescription && !string.IsNullOrWhiteSpace(current.Description))
        {
            string normalized = TextNormalizer.Normalize(current.Description.AsSpan());
            string previousNormalized = TextNormalizer.Normalize((previous?.Description ?? "").AsSpan());

            if (previous?.DoNotTranslateDescription == true || !normalized.Equals(previousNormalized, StringComparison.Ordinal))
            {
                units.Add(new TranslationUnit
                {
                    SourceHash = TranslationHasher.ComputeHash(normalized),
                    NormalizedSourceText = normalized,
                    UnitType = TranslationUnitType.MenuDescription,
                    ParentSectionId = Ulid.Empty,
                    ItemId = Ulid.Empty
                });
            }
        }
    }

    /// <summary>Emits a unit for every modifier group or option name that is new or changed since the previous snapshot.</summary>
    /// <remarks>
    /// Keyed by id, so renaming "Süt" to "Krema" is one unit and reordering is none. A previous snapshot stored before
    /// modifiers were read has no groups, which makes every name new: the backfill existing menus need.
    /// </remarks>
    private static void AddModifierUnits(List<TranslationUnit> units, MenuSnapshot current, MenuSnapshot? previous)
    {
        Dictionary<Ulid, ModifierGroupSnapshot> previousGroups = IndexById(previous?.ModifierGroups ?? [], g => g.Id);

        foreach (ModifierGroupSnapshot group in current.ModifierGroups)
        {
            previousGroups.TryGetValue(group.Id, out ModifierGroupSnapshot? previousGroup);
            if (!group.DoNotTranslateName)
            {
                AddModifierUnitIfChanged(
                    units,
                    group.Name,
                    previousGroup?.Name,
                    previousGroup?.DoNotTranslateName == true,
                    TranslationUnitType.ModifierGroupName,
                    group.Id);
            }

            Dictionary<Ulid, ModifierOptionSnapshot> previousOptions = IndexById(previousGroup?.Options ?? [], o => o.Id);
            foreach (ModifierOptionSnapshot option in group.Options)
            {
                previousOptions.TryGetValue(option.Id, out ModifierOptionSnapshot? previousOption);
                if (!option.DoNotTranslateName)
                {
                    AddModifierUnitIfChanged(
                        units,
                        option.Name,
                        previousOption?.Name,
                        previousOption?.DoNotTranslateName == true,
                        TranslationUnitType.ModifierOptionName,
                        option.Id);
                }
            }
        }
    }

    private static void AddModifierUnitIfChanged(
        List<TranslationUnit> units,
        string name,
        string? previousName,
        bool wasPreviouslySkipped,
        TranslationUnitType type,
        Ulid id)
    {
        string normalized = TextNormalizer.Normalize(name);
        if (normalized.Length == 0)
            return;

        if (!wasPreviouslySkipped
            && normalized.Equals(TextNormalizer.Normalize(previousName ?? ""), StringComparison.Ordinal))
            return;

        units.Add(new TranslationUnit
        {
            SourceHash = TranslationHasher.ComputeHash(normalized),
            NormalizedSourceText = normalized,
            UnitType = type,
            ParentSectionId = Ulid.Empty,
            ItemId = id
        });
    }

    private static Dictionary<Ulid, T> IndexById<T>(IEnumerable<T> items, Func<T, Ulid> keySelector)
    {
        Dictionary<Ulid, T> map = [];
        foreach (T item in items)
            map[keySelector(item)] = item;
        return map;
    }

    private static void AddSectionUnits(List<TranslationUnit> units, SectionSnapshot section)
    {
        if (!section.DoNotTranslateName)
            AddSectionUnit(units, section);
        if (!section.DoNotTranslateDescription && !string.IsNullOrWhiteSpace(section.Description))
            AddSectionDescriptionUnit(units, section);
    }

    private static void AddSectionUnit(List<TranslationUnit> units, SectionSnapshot section)
    {
        string normalized = TextNormalizer.Normalize(section.Name);
        if (normalized.Length == 0)
            return;
        units.Add(new TranslationUnit
        {
            SourceHash = TranslationHasher.ComputeHash(normalized),
            NormalizedSourceText = normalized,
            UnitType = TranslationUnitType.SectionName,
            ParentSectionId = section.Id,
            ItemId = Ulid.Empty
        });
    }

    private static void AddSectionDescriptionUnit(List<TranslationUnit> units, SectionSnapshot section)
    {
        string normalized = TextNormalizer.Normalize((section.Description ?? "").AsSpan());
        if (normalized.Length == 0)
            return;
        units.Add(new TranslationUnit
        {
            SourceHash = TranslationHasher.ComputeHash(normalized),
            NormalizedSourceText = normalized,
            UnitType = TranslationUnitType.SectionDescription,
            ParentSectionId = section.Id,
            ItemId = Ulid.Empty
        });
    }

    private static void AddPortionUnit(List<TranslationUnit> units, PortionOptionSnapshot portion, Ulid sectionId)
    {
        if (portion.DoNotTranslate)
            return;
        string normalized = TextNormalizer.Normalize(portion.Label);
        if (normalized.Length == 0)
            return;
        units.Add(new TranslationUnit
        {
            SourceHash = TranslationHasher.ComputeHash(normalized),
            NormalizedSourceText = normalized,
            UnitType = TranslationUnitType.PortionName,
            ParentSectionId = sectionId,
            ItemId = portion.Id
        });
    }

    private static void AddItemUnits(List<TranslationUnit> units, ItemSnapshot item, Ulid sectionId)
    {
        if (!item.DoNotTranslateName)
            AddNameUnit(units, item, sectionId);
        if (!item.DoNotTranslateDescription && !string.IsNullOrEmpty(item.Description))
            AddDescriptionUnit(units, item, sectionId);
    }

    private static void AddNameUnit(List<TranslationUnit> units, ItemSnapshot item, Ulid sectionId)
    {
        string normalized = TextNormalizer.Normalize(item.Name);
        if (normalized.Length == 0)
            return;
        units.Add(new TranslationUnit
        {
            SourceHash = TranslationHasher.ComputeHash(normalized),
            NormalizedSourceText = normalized,
            UnitType = TranslationUnitType.ItemName,
            ParentSectionId = sectionId,
            ItemId = item.Id
        });
    }

    private static void AddDescriptionUnit(List<TranslationUnit> units, ItemSnapshot item, Ulid sectionId)
    {
        string normalized = TextNormalizer.Normalize((item.Description ?? "").AsSpan());
        if (normalized.Length == 0)
            return;
        units.Add(new TranslationUnit
        {
            SourceHash = TranslationHasher.ComputeHash(normalized),
            NormalizedSourceText = normalized,
            UnitType = TranslationUnitType.ItemDescription,
            ParentSectionId = sectionId,
            ItemId = item.Id
        });
    }

    private static void AddSubItemUnits(List<TranslationUnit> units, SubItemSnapshot subItem, Ulid sectionId)
    {
        if (!subItem.DoNotTranslateName)
            AddSubItemNameUnit(units, subItem, sectionId);
        if (!subItem.DoNotTranslateDescription && !string.IsNullOrEmpty(subItem.Description))
            AddSubItemDescriptionUnit(units, subItem, sectionId);
    }

    private static void AddSubItemNameUnit(List<TranslationUnit> units, SubItemSnapshot subItem, Ulid sectionId)
    {
        string normalized = TextNormalizer.Normalize(subItem.Name);
        if (normalized.Length == 0)
            return;
        units.Add(new TranslationUnit
        {
            SourceHash = TranslationHasher.ComputeHash(normalized),
            NormalizedSourceText = normalized,
            UnitType = TranslationUnitType.ItemName,
            ParentSectionId = sectionId,
            ItemId = subItem.Id
        });
    }

    private static void AddSubItemDescriptionUnit(List<TranslationUnit> units, SubItemSnapshot subItem, Ulid sectionId)
    {
        string normalized = TextNormalizer.Normalize((subItem.Description ?? "").AsSpan());
        if (normalized.Length == 0)
            return;
        units.Add(new TranslationUnit
        {
            SourceHash = TranslationHasher.ComputeHash(normalized),
            NormalizedSourceText = normalized,
            UnitType = TranslationUnitType.ItemDescription,
            ParentSectionId = sectionId,
            ItemId = subItem.Id
        });
    }
}
