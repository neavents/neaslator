namespace Neaslator.Infrastructure.Cache;

/// <summary>
/// Single source of truth for Garnet L1 cache and distributed lock keys.
/// Including sourceLanguageCode eliminates cross-language false-friend poisoning
/// (e.g., Turkish "Pasta" = cake colliding with Italian "Pasta").
/// </summary>
public static class TranslationCacheKeys
{
    public static string NormalizeLanguage(string languageCode) =>
        string.IsNullOrWhiteSpace(languageCode)
            ? string.Empty
            : languageCode.Trim().ToLowerInvariant();

    public static string Entry(string sourceLanguageCode, long sourceHash, string targetLanguageCode) =>
        $"neaslator:t:{NormalizeLanguage(sourceLanguageCode)}:{sourceHash}:{NormalizeLanguage(targetLanguageCode)}";

    public static string Lock(string sourceLanguageCode, long sourceHash, string targetLanguageCode) =>
        $"neaslator:lock:{NormalizeLanguage(sourceLanguageCode)}:{sourceHash}:{NormalizeLanguage(targetLanguageCode)}";
}
