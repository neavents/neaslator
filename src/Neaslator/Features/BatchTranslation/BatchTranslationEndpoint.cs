using System.Diagnostics;
using Neaslator.Domain.Enums;
using Neaslator.Infrastructure.Cache;
using Neaslator.Infrastructure.Diff;
using Neaslator.Infrastructure.Hashing;
using Neaslator.Infrastructure.Normalization;
using Neaslator.Infrastructure.Providers;

namespace Neaslator.Features.BatchTranslation;

/// <summary>
/// Internal service-to-service batch translation endpoint (e.g., platform tags and diner UI strings).
/// Resolves L1/L2 TM in one pipelined query, deduplicates cache misses, and translates all remaining
/// strings for a language in one adaptive LLM request instead of thousands of 1-string /on-demand calls.
/// </summary>
public static class BatchTranslationEndpoint
{
    public const int MaxItemsPerRequest = 250;
    public const int MaxLanguageCodeLength = 10;
    public const int MaxTextLength = 4_000;

    public static void Map(RouteGroupBuilder group)
    {
        group.MapPost("/translate/v1/batch", (
            HttpContext httpContext,
            BatchTranslationRequest request,
            ITranslationCache cache,
            ITranslationRouter router,
            CancellationToken ct) =>
            HandleAsync(request, GatewayCaller.From(httpContext.Request), cache, router, ct));
    }

    internal static async Task<IResult> HandleAsync(
        BatchTranslationRequest request,
        GatewayCaller caller,
        ITranslationCache cache,
        ITranslationRouter router,
        CancellationToken ct)
    {
        if (!caller.IsServiceCall && !caller.IsPlatformAdmin)
            return Results.StatusCode(StatusCodes.Status403Forbidden);

        if (request.Items is null || request.Items.Count == 0)
            return Results.BadRequest(new { error = "At least one item is required." });

        if (request.Items.Count > MaxItemsPerRequest)
            return Results.BadRequest(new { error = $"At most {MaxItemsPerRequest} items are allowed per batch." });

        if (string.IsNullOrWhiteSpace(request.SourceLanguageCode)
            || request.SourceLanguageCode.Trim().Length > MaxLanguageCodeLength
            || InputGuard.ContainsDisallowedControlChars(request.SourceLanguageCode))
            return Results.BadRequest(new { error = "Valid SourceLanguageCode is required." });

        if (string.IsNullOrWhiteSpace(request.TargetLanguageCode)
            || request.TargetLanguageCode.Trim().Length > MaxLanguageCodeLength
            || InputGuard.ContainsDisallowedControlChars(request.TargetLanguageCode))
            return Results.BadRequest(new { error = "Valid TargetLanguageCode is required." });

        if ((request.VenueType is not null && InputGuard.ContainsDisallowedControlChars(request.VenueType))
            || (request.CuisineType is not null && InputGuard.ContainsDisallowedControlChars(request.CuisineType)))
            return Results.BadRequest(new { error = "Context fields contain invalid control characters." });

        string sourceLang = TranslationCacheKeys.NormalizeLanguage(request.SourceLanguageCode);
        string targetLang = TranslationCacheKeys.NormalizeLanguage(request.TargetLanguageCode);
        long startTicks = Stopwatch.GetTimestamp();

        List<(string Id, string Normalized, long Hash, string? Kind)> normalizedItems = new(request.Items.Count);
        foreach (BatchTranslationInputItem item in request.Items)
        {
            if (string.IsNullOrWhiteSpace(item.Id) || string.IsNullOrWhiteSpace(item.Text))
                return Results.BadRequest(new { error = "Each batch item requires non-empty id and text." });
            if (item.Text.Length > MaxTextLength || InputGuard.ContainsDisallowedControlChars(item.Text, allowTabAndNewline: true))
                return Results.BadRequest(new { error = $"Item '{item.Id}' exceeds limits or contains invalid control chars." });

            string norm = TextNormalizer.Normalize(item.Text);
            if (norm.Length == 0)
                return Results.BadRequest(new { error = $"Item '{item.Id}' normalized to empty text." });

            normalizedItems.Add((item.Id, norm, TranslationHasher.ComputeHash(norm), item.Kind));
        }

        if (string.Equals(sourceLang, targetLang, StringComparison.Ordinal))
        {
            return Results.Ok(new BatchTranslationResponse(
                normalizedItems.Select(x => new BatchTranslationResultItem(x.Id, x.Normalized, "Identity")).ToList(),
                CacheHits: normalizedItems.Count,
                ProviderTranslated: 0,
                LatencyMs: 0));
        }

        List<BatchCacheLookupKey> lookupKeys = normalizedItems
            .DistinctBy(x => x.Hash)
            .Select(x => new BatchCacheLookupKey(x.Hash, x.Normalized))
            .ToList();

        IReadOnlyDictionary<(long SourceHash, string TargetLanguageCode), CacheLookupResult> cacheMap =
            await cache.LookupBatchOrFallbackAsync(lookupKeys, sourceLang, [targetLang], ct);

        Dictionary<long, (string Translated, string Source)> resolved = new();
        List<TranslationUnit> misses = [];
        HashSet<long> missedHashes = [];

        foreach (var item in normalizedItems)
        {
            if (cacheMap.TryGetValue((item.Hash, targetLang), out CacheLookupResult? found) && found.Translation is not null)
            {
                resolved.TryAdd(item.Hash, (found.Translation.TranslatedText, found.Source.ToString()));
            }
            else if (missedHashes.Add(item.Hash))
            {
                misses.Add(new TranslationUnit
                {
                    ParentSectionId = Ulid.Empty,
                    ItemId = Ulid.Empty,
                    UnitType = TranslationUnitType.ItemName,
                    NormalizedSourceText = item.Normalized,
                    SourceHash = item.Hash
                });
            }
        }

        int cacheHits = resolved.Count;
        int providerCount = 0;

        if (misses.Count > 0)
        {
            Dictionary<long, string?> kindByHash = normalizedItems
                .GroupBy(x => x.Hash)
                .ToDictionary(g => g.Key, g => g.First().Kind);

            IReadOnlyList<IReadOnlyList<TranslationUnit>> planned =
                TranslationBatchPlanner.PlanSingleLanguageBatches(misses, targetLang);

            foreach (IReadOnlyList<TranslationUnit> chunk in planned)
            {
                TranslationBatchRequest batchRequest = new()
                {
                    SourceLanguageCode = sourceLang,
                    TargetLanguageCode = targetLang,
                    VenueType = request.VenueType ?? "Platform catalog",
                    CuisineType = request.CuisineType ?? "Catalog",
                    SectionName = request.CuisineType ?? "Catalog",
                    Items = chunk.Select(u => new TranslationBatchItem
                    {
                        SourceHash = u.SourceHash,
                        Name = u.NormalizedSourceText,
                        Kind = kindByHash.TryGetValue(u.SourceHash, out string? k) ? k : "catalog_label"
                    }).ToList()
                };

                TranslationBatchResult result;
                try
                {
                    result = await router.TranslateAsync(batchRequest, ct);
                }
                catch (Exception ex)
                {
                    return Results.Problem(
                        title: "TRANSLATION_PROVIDER_UNAVAILABLE",
                        statusCode: StatusCodes.Status503ServiceUnavailable,
                        detail: ex.Message);
                }

                if (!result.IsSuccess)
                {
                    return Results.Problem(
                        title: result.ErrorCode ?? "TRANSLATION_PROVIDER_FAILED",
                        statusCode: StatusCodes.Status503ServiceUnavailable,
                        detail: result.ErrorMessage ?? "Translation provider failed.");
                }

                foreach (TranslatedUnit translated in result.Translations)
                {
                    TranslationUnit? sourceUnit = chunk.FirstOrDefault(u => u.SourceHash == translated.SourceHash);
                    if (sourceUnit is null) continue;
                    string clean = translated.TranslatedName.Replace("\0", string.Empty).Trim();
                    if (string.IsNullOrWhiteSpace(clean)) continue;

                    await cache.StoreAsync(
                        translated.SourceHash,
                        sourceUnit.NormalizedSourceText,
                        sourceLang,
                        targetLang,
                        clean,
                        result.ProviderTier,
                        result.ProviderName,
                        translated.ConfidenceScore,
                        ct);

                    resolved[translated.SourceHash] = (clean, "provider");
                    providerCount++;
                }
            }
        }

        List<BatchTranslationResultItem> output = normalizedItems
            .Where(x => resolved.ContainsKey(x.Hash))
            .Select(x =>
            {
                var r = resolved[x.Hash];
                return new BatchTranslationResultItem(x.Id, r.Translated, r.Source);
            })
            .ToList();

        int latencyMs = (int)Stopwatch.GetElapsedTime(startTicks).TotalMilliseconds;
        return Results.Ok(new BatchTranslationResponse(output, cacheHits, providerCount, latencyMs));
    }
}

public sealed record BatchTranslationRequest(
    IReadOnlyList<BatchTranslationInputItem> Items,
    string SourceLanguageCode,
    string TargetLanguageCode,
    string? VenueType = null,
    string? CuisineType = null);

public sealed record BatchTranslationInputItem(
    string Id,
    string Text,
    string? Kind = null);

public sealed record BatchTranslationResponse(
    IReadOnlyList<BatchTranslationResultItem> Items,
    int CacheHits,
    int ProviderTranslated,
    int LatencyMs);

public sealed record BatchTranslationResultItem(
    string Id,
    string TranslatedText,
    string Source);
