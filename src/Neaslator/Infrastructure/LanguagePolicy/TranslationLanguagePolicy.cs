namespace Neaslator.Infrastructure.LanguagePolicy;

/// <summary>
/// The languages one venue's menus may be translated into; null <see cref="Allowed"/> means every active language,
/// and non-null <see cref="MaxLanguages"/> enforces an upper ceiling derived from the organisation's plan.
/// </summary>
public sealed record TranslationLanguagePolicy(
    IReadOnlyCollection<string>? Allowed,
    int? MaxLanguages = null)
{
    public static readonly TranslationLanguagePolicy Unrestricted = new((IReadOnlyCollection<string>?)null, null);

    public static readonly TranslationLanguagePolicy DenyAll = new(Array.Empty<string>(), MaxLanguages: 0);

    public bool Permits(string languageCode)
        => (MaxLanguages is null || MaxLanguages > 0)
           && (Allowed is null || Allowed.Contains(languageCode, StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// Filters active target languages by both the configured allow-list and the plan's numeric ceiling.
    /// </summary>
    public List<string> FilterTargetLanguages(IEnumerable<string> activeTargetCodes)
        => FilterTargetLanguages(activeTargetCodes, requestedTargetCode: null);

    /// <summary>
    /// Applies the allow-list and numeric cap to the full ordered active language list BEFORE
    /// intersecting with an optional single requested language, preventing single-language cap bypasses.
    /// </summary>
    public List<string> FilterTargetLanguages(IEnumerable<string> activeTargetCodes, string? requestedTargetCode)
    {
        if (MaxLanguages is <= 0)
            return [];

        IEnumerable<string> permitted = activeTargetCodes
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(Permits);

        if (MaxLanguages is { } cap)
            permitted = permitted.Take(cap);

        if (!string.IsNullOrWhiteSpace(requestedTargetCode))
        {
            permitted = permitted.Where(c => string.Equals(c, requestedTargetCode, StringComparison.OrdinalIgnoreCase));
        }

        return permitted.ToList();
    }
}

public interface ITranslationLanguagePolicySource
{
    Task<TranslationLanguagePolicy> GetAsync(Ulid ownerId, CancellationToken cancellationToken);

    Task ForgetOrganisationAsync(Ulid orgId, CancellationToken cancellationToken);
}
