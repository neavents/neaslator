using Neaslator.Domain.Enums;

namespace Neaslator.Infrastructure.Cache;

public sealed record BatchCacheLookupKey(long SourceHash, string NormalizedSourceText);

public interface IBatchTranslationCache
{
    Task<IReadOnlyDictionary<(long SourceHash, string TargetLanguageCode), CacheLookupResult>> LookupBatchAsync(
        IReadOnlyList<BatchCacheLookupKey> items,
        string sourceLanguageCode,
        IReadOnlyList<string> targetLanguageCodes,
        CancellationToken cancellationToken);
}

public static class TranslationCacheExtensions
{
    public static async Task<IReadOnlyDictionary<(long SourceHash, string TargetLanguageCode), CacheLookupResult>> LookupBatchOrFallbackAsync(
        this ITranslationCache cache,
        IReadOnlyList<BatchCacheLookupKey> items,
        string sourceLanguageCode,
        IReadOnlyList<string> targetLanguageCodes,
        CancellationToken cancellationToken)
    {
        if (cache is IBatchTranslationCache batchCache)
            return await batchCache.LookupBatchAsync(items, sourceLanguageCode, targetLanguageCodes, cancellationToken);

        Dictionary<(long, string), CacheLookupResult> map = new();
        foreach (BatchCacheLookupKey item in items.DistinctBy(i => i.SourceHash))
        {
            IReadOnlyList<CacheLookupResult> results = await cache.LookupAsync(
                item.SourceHash, item.NormalizedSourceText, sourceLanguageCode, targetLanguageCodes, cancellationToken);
            if (results is null) continue;
            foreach (CacheLookupResult r in results)
                map[(item.SourceHash, TranslationCacheKeys.NormalizeLanguage(r.TargetLanguageCode))] = r;
        }
        return map;
    }
}

public interface ITranslationCache
{
    Task<IReadOnlyList<CacheLookupResult>> LookupAsync(
        long sourceHash,
        string normalizedSourceText,
        string sourceLanguageCode,
        IReadOnlyList<string> targetLanguageCodes,
        CancellationToken cancellationToken);

    Task StoreAsync(
        long sourceHash,
        string normalizedSourceText,
        string sourceLanguageCode,
        string targetLanguageCode,
        string translatedText,
        TranslationProviderTier providerTier,
        string providerName,
        float confidenceScore,
        CancellationToken cancellationToken);

    Task InvalidateAsync(long sourceHash, string targetLanguageCode);

    Task InvalidateAsync(string sourceLanguageCode, long sourceHash, string targetLanguageCode) =>
        InvalidateAsync(sourceHash, targetLanguageCode);
}
