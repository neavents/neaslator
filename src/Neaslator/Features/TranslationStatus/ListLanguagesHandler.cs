using Microsoft.EntityFrameworkCore;
using Neaslator.Persistence;

namespace Neaslator.Features.TranslationStatus;

public sealed class ListLanguagesHandler(ReadReplica replica)
{
    public async Task<IResult> HandleAsync(CancellationToken ct)
    {
        await using NeaslatorDbContext db = replica.Open();
        return await QueryAsync(db, ct);
    }

    internal static async Task<IResult> QueryAsync(NeaslatorDbContext db, CancellationToken ct)
    {
        var languages = await db.SupportedLanguages
            .Where(l => l.IsActive)
            .OrderBy(l => l.SortOrder)
            .Select(l => new { l.Code, l.EnglishName, l.NativeName, l.SortOrder })
            .AsNoTracking()
            .ToListAsync(ct);

        return Results.Ok(languages);
    }
}
