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

    public bool Permits(string languageCode)
        => Allowed is null || Allowed.Contains(languageCode, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Filters active target languages by both the configured allow-list and the plan's numeric ceiling.
    /// </summary>
    public List<string> FilterTargetLanguages(IEnumerable<string> activeTargetCodes)
    {
        if (MaxLanguages is <= 0)
            return [];

        IEnumerable<string> permitted = activeTargetCodes.Where(Permits);
        if (MaxLanguages is { } cap)
            permitted = permitted.Take(cap);

        return permitted.ToList();
    }
}

public interface ITranslationLanguagePolicySource
{
    Task<TranslationLanguagePolicy> GetAsync(Ulid ownerId, CancellationToken cancellationToken);

    Task ForgetOrganisationAsync(Ulid orgId, CancellationToken cancellationToken);
}
