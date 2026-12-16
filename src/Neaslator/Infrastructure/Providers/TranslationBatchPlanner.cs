using Neaslator.Domain.Enums;
using Neaslator.Infrastructure.Diff;

namespace Neaslator.Infrastructure.Providers;

/// <summary>
/// Pure, deterministic adaptive batch planner.
/// Deduplicates units by SourceHash, estimates output tokens with script-specific expansion
/// multipliers, and packs a whole menu into a single request whenever it fits safely inside the
/// provider's output token budget — splitting only for genuinely large menus.
/// </summary>
public static class TranslationBatchPlanner
{
    public const int DefaultSafeOutputTokenBudget = 4_500;
    public const int JsonEnvelopeTokensPerItem = 14;
    public const int MaxUnitsPerSingleRequest = 200;

    private static readonly HashSet<string> HighExpansionScripts = new(StringComparer.OrdinalIgnoreCase)
    {
        "ar", "he", "hi", "th", "zh", "zh-hans", "zh-hant", "ja", "ko"
    };

    private static readonly HashSet<string> MediumExpansionScripts = new(StringComparer.OrdinalIgnoreCase)
    {
        "ru", "uk", "bg", "el"
    };

    public static double ScriptExpansionFactor(string targetLanguageCode)
    {
        string code = string.IsNullOrWhiteSpace(targetLanguageCode)
            ? string.Empty
            : targetLanguageCode.Trim().ToLowerInvariant();
        if (HighExpansionScripts.Contains(code)) return 3.2;
        if (MediumExpansionScripts.Contains(code)) return 2.2;
        return 1.3;
    }

    public static int EstimateOutputTokens(string normalizedSourceText, string targetLanguageCode)
    {
        double factor = ScriptExpansionFactor(targetLanguageCode);
        int textTokens = (int)Math.Ceiling((normalizedSourceText.Length * factor) / 3.5);
        return Math.Max(1, textTokens) + JsonEnvelopeTokensPerItem;
    }

    public static IReadOnlyList<TranslationUnit> Deduplicate(IReadOnlyList<TranslationUnit> units)
    {
        if (units.Count <= 1) return units;
        HashSet<long> seen = new(units.Count);
        List<TranslationUnit> unique = new(units.Count);
        foreach (TranslationUnit unit in units)
        {
            if (seen.Add(unit.SourceHash))
                unique.Add(unit);
        }
        return unique;
    }

    /// <summary>
    /// Deduplicates by SourceHash and packs units into the minimum number of requests that stay
    /// within <paramref name="safeOutputTokenBudget"/> and <paramref name="maxUnitsPerBatch"/>.
    /// Typical restaurant menus fit in 1 single whole-menu request.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<TranslationUnit>> PlanSingleLanguageBatches(
        IReadOnlyList<TranslationUnit> units,
        string targetLanguageCode,
        int safeOutputTokenBudget = DefaultSafeOutputTokenBudget,
        int maxUnitsPerBatch = MaxUnitsPerSingleRequest)
    {
        IReadOnlyList<TranslationUnit> unique = Deduplicate(units);
        if (unique.Count == 0)
            return [];

        int tokenBudget = Math.Max(256, safeOutputTokenBudget);
        int unitCap = Math.Max(1, maxUnitsPerBatch);

        List<IReadOnlyList<TranslationUnit>> batches = [];
        List<TranslationUnit> current = [];
        int currentTokens = 0;

        foreach (TranslationUnit unit in unique)
        {
            int est = EstimateOutputTokens(unit.NormalizedSourceText, targetLanguageCode);
            bool wouldExceedTokens = current.Count > 0 && currentTokens + est > tokenBudget;
            bool wouldExceedCount = current.Count >= unitCap;

            if (wouldExceedTokens || wouldExceedCount)
            {
                batches.Add(current);
                current = [];
                currentTokens = 0;
            }

            current.Add(unit);
            currentTokens += est;
        }

        if (current.Count > 0)
            batches.Add(current);

        return batches;
    }

    public static string KindLabel(TranslationUnitType unitType) => unitType switch
    {
        TranslationUnitType.MenuName => "menu_name",
        TranslationUnitType.MenuDescription => "menu_description",
        TranslationUnitType.SectionName => "section_name",
        TranslationUnitType.ItemName => "item_name",
        TranslationUnitType.ItemDescription => "item_description",
        TranslationUnitType.ModifierGroupName => "modifier_group",
        TranslationUnitType.ModifierOptionName => "modifier_option",
        TranslationUnitType.SectionDescription => "section_description",
        TranslationUnitType.PortionName => "portion_label",
        _ => "menu_text"
    };
}
