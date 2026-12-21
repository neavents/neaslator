using Microsoft.EntityFrameworkCore;
using Neaslator.Persistence;

namespace Neaslator.Features.TranslationStatus;

public sealed class TranslationStatusHandler(NeaslatorDbContext db)
{
    public Task<IResult> HandleAsync(string menuId, GatewayCaller caller, CancellationToken ct) =>
        QueryAsync(menuId, caller, db, ct);

    internal static async Task<IResult> QueryAsync(
        string menuId, GatewayCaller caller, NeaslatorDbContext db, CancellationToken ct)
    {
        if (!Ulid.TryParse(menuId, out Ulid parsedMenuId))
            return Results.BadRequest(new { error = "Invalid menu ID format" });

        var snapshot = await db.MenuPublishSnapshots
            .Where(s => s.MenuId == parsedMenuId)
            .Select(s => new
            {
                s.MenuId,
                s.OwnerId,
                s.TenantId,
                s.PublishedAt
            })
            .AsNoTracking()
            .FirstOrDefaultAsync(ct);

        if (snapshot is null || !caller.MaySee(snapshot.TenantId))
            return Results.NotFound(new { error = "No translation history for this menu" });

        return Results.Ok(new { snapshot.MenuId, snapshot.OwnerId, snapshot.PublishedAt, HasSnapshot = true });
    }
}
