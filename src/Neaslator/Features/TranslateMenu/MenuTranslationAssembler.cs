using Neavents.Messaging.Contracts.Translation;
using Neaslator.Infrastructure.Cache;
using Neaslator.Infrastructure.Diff;
using Neaslator.Infrastructure.Hashing;
using Neaslator.Infrastructure.Normalization;

namespace Neaslator.Features.TranslateMenu;

internal static class MenuTranslationAssembler
{
    public static List<BatchCacheLookupKey> CollectTranslatableLookupKeys(MenuSnapshot snapshot)
    {
        HashSet<long> seen = [];
        List<BatchCacheLookupKey> keys = [];

        void Add(string? raw, bool skip)
        {
            if (skip || string.IsNullOrWhiteSpace(raw)) return;
            string norm = TextNormalizer.Normalize(raw.AsSpan());
            if (norm.Length == 0) return;
            long hash = TranslationHasher.ComputeHash(norm);
            if (seen.Add(hash)) keys.Add(new BatchCacheLookupKey(hash, norm));
        }

        Add(snapshot.Name, snapshot.DoNotTranslateName);
        Add(snapshot.Description, snapshot.DoNotTranslateDescription);

        foreach (SectionSnapshot section in snapshot.Sections)
        {
            Add(section.Name, section.DoNotTranslateName);
            Add(section.Description, section.DoNotTranslateDescription);
            foreach (ItemSnapshot item in section.Items)
            {
                Add(item.Name, item.DoNotTranslateName);
                Add(item.Description, item.DoNotTranslateDescription);
                foreach (PortionOptionSnapshot portion in item.Portions)
                    Add(portion.Label, portion.DoNotTranslate);
                foreach (SubItemSnapshot sub in item.SubItems)
                {
                    Add(sub.Name, sub.DoNotTranslateName);
                    Add(sub.Description, sub.DoNotTranslateDescription);
                }
            }
        }

        foreach (ModifierGroupSnapshot group in snapshot.ModifierGroups)
        {
            Add(group.Name, group.DoNotTranslateName);
            foreach (ModifierOptionSnapshot option in group.Options)
                Add(option.Name, option.DoNotTranslateName);
        }

        return keys;
    }

    public static List<TranslatedMenuLanguage> AssembleTranslatedMenus(
        MenuSnapshot snapshot,
        IReadOnlyList<string> targetLanguages,
        IReadOnlyDictionary<(long SourceHash, string TargetLanguageCode), CacheLookupResult> batchMap,
        IReadOnlyDictionary<(long SourceHash, string TargetLanguageCode), string>? upgradedOverrides = null)
    {
        string? Resolve(string? rawText, bool doNotTranslate, string targetLang)
        {
            if (doNotTranslate || string.IsNullOrWhiteSpace(rawText))
                return null;
            string norm = TextNormalizer.Normalize(rawText.AsSpan());
            if (norm.Length == 0) return null;
            long hash = TranslationHasher.ComputeHash(norm);
            if (upgradedOverrides is not null && upgradedOverrides.TryGetValue((hash, targetLang), out string? upgraded))
                return upgraded;
            return batchMap.TryGetValue((hash, targetLang), out CacheLookupResult? found)
                ? found.Translation?.TranslatedText
                : null;
        }

        List<TranslatedMenuLanguage> translatedMenus = new(targetLanguages.Count);

        foreach (string targetLang in targetLanguages)
        {
            string? translatedMenuName = Resolve(snapshot.Name, snapshot.DoNotTranslateName, targetLang);
            string? translatedMenuDescription = Resolve(snapshot.Description, snapshot.DoNotTranslateDescription, targetLang);

            List<TranslatedSectionData> translatedSections = [];
            foreach (SectionSnapshot section in snapshot.Sections)
            {
                string translatedSectionName = Resolve(section.Name, section.DoNotTranslateName, targetLang) ?? section.Name;
                string? translatedSectionDescription = !string.IsNullOrEmpty(section.Description)
                    ? (section.DoNotTranslateDescription
                        ? section.Description
                        : Resolve(section.Description, false, targetLang) ?? section.Description)
                    : null;

                List<TranslatedItemData> translatedItems = [];
                foreach (ItemSnapshot item in section.Items)
                {
                    string translatedName = Resolve(item.Name, item.DoNotTranslateName, targetLang) ?? item.Name;
                    string? translatedDescription = !string.IsNullOrEmpty(item.Description)
                        ? (item.DoNotTranslateDescription
                            ? item.Description
                            : Resolve(item.Description, false, targetLang) ?? item.Description)
                        : null;

                    IReadOnlyList<TranslatedPortionOptionData>? translatedPortions = item.Portions.Count == 0
                        ? null
                        : item.Portions.Select(p => new TranslatedPortionOptionData
                        {
                            PortionOptionId = p.Id,
                            TranslatedLabel = HumanNameIn(p.HumanNames, targetLang)
                                ?? Resolve(p.Label, p.DoNotTranslate, targetLang)
                        }).ToList();

                    translatedItems.Add(new TranslatedItemData
                    {
                        ItemId = item.Id,
                        TranslatedName = translatedName,
                        TranslatedDescription = translatedDescription,
                        PortionOptions = translatedPortions,
                    });

                    foreach (SubItemSnapshot subItem in item.SubItems)
                    {
                        string translatedSubName = Resolve(subItem.Name, subItem.DoNotTranslateName, targetLang) ?? subItem.Name;
                        string? translatedSubDescription = !string.IsNullOrEmpty(subItem.Description)
                            ? (subItem.DoNotTranslateDescription
                                ? subItem.Description
                                : Resolve(subItem.Description, false, targetLang) ?? subItem.Description)
                            : null;

                        translatedItems.Add(new TranslatedItemData
                        {
                            ItemId = subItem.Id,
                            TranslatedName = translatedSubName,
                            TranslatedDescription = translatedSubDescription,
                            IsSubItem = true,
                        });
                    }
                }

                translatedSections.Add(new TranslatedSectionData
                {
                    SectionId = section.Id,
                    TranslatedName = translatedSectionName,
                    TranslatedDescription = translatedSectionDescription,
                    Items = translatedItems,
                });
            }

            List<TranslatedModifierGroupData> modifierGroups = new(snapshot.ModifierGroups.Count);
            foreach (ModifierGroupSnapshot group in snapshot.ModifierGroups)
            {
                List<TranslatedModifierOptionData> options = new(group.Options.Count);
                foreach (ModifierOptionSnapshot option in group.Options)
                {
                    options.Add(new TranslatedModifierOptionData
                    {
                        OptionId = option.Id,
                        TranslatedName = HumanNameIn(option.HumanNames, targetLang)
                            ?? Resolve(option.Name, option.DoNotTranslateName, targetLang),
                    });
                }

                modifierGroups.Add(new TranslatedModifierGroupData
                {
                    GroupId = group.Id,
                    TranslatedName = HumanNameIn(group.HumanNames, targetLang)
                        ?? Resolve(group.Name, group.DoNotTranslateName, targetLang),
                    Options = options,
                });
            }

            translatedMenus.Add(new TranslatedMenuLanguage
            {
                LanguageCode = targetLang,
                TranslatedName = translatedMenuName,
                TranslatedDescription = translatedMenuDescription,
                Sections = translatedSections,
                ModifierGroups = modifierGroups,
            });
        }

        return translatedMenus;
    }

    private static string? HumanNameIn(IReadOnlyDictionary<string, string>? names, string languageCode)
    {
        if (names is null) return null;
        if (names.TryGetValue(languageCode, out string? exact)) return exact;
        return names.FirstOrDefault(n => string.Equals(n.Key, languageCode, StringComparison.OrdinalIgnoreCase)).Value;
    }
}
