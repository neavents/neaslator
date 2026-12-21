using Microsoft.EntityFrameworkCore;
using Neaslator.Persistence;

namespace Neaslator.Features.TranslationMemoryStats;

public sealed class MemoryStatsHandler(ReadReplica replica)
{
    public async Task<IResult> HandleAsync(GatewayCaller caller, CancellationToken ct)
    {
        await using NeaslatorDbContext db = replica.Open();
        return await QueryAsync(caller, db, ct);
    }

    internal static async Task<IResult> QueryAsync(GatewayCaller caller, NeaslatorDbContext db, CancellationToken ct)
    {
        if (!caller.SeesEveryTenant)
            return Forbidden();

        long totalEntries = await db.TranslationMemory.LongCountAsync(ct);
        long totalHits = await db.TranslationMemory.SumAsync(e => e.HitCount, ct);

        var entriesByProviderTier = await db.TranslationMemory
            .GroupBy(e => e.ProviderTier)
            .Select(g => new { tier = g.Key.ToString(), count = g.LongCount() })
            .OrderBy(x => x.tier)
            .ToListAsync(ct);

        var entriesBySourceLanguage = await db.TranslationMemory
            .GroupBy(e => e.SourceLanguageCode)
            .Select(g => new { language = g.Key, count = g.LongCount() })
            .OrderByDescending(x => x.count)
            .ToListAsync(ct);

        return Results.Ok(new
        {
            totalEntries,
            totalHits,
            entriesByProviderTier,
            entriesBySourceLanguage
        });
    }

    private static IResult Forbidden() => Results.Problem(
        statusCode: StatusCodes.Status403Forbidden,
        title: "FORBIDDEN",
        detail: "Translation memory statistics span every tenant and are for platform administrators.");
}
