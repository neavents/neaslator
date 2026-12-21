using MassTransit;
using Microsoft.EntityFrameworkCore;
using Neaslator.Features.TranslateMenu;
using Neaslator.Persistence;

namespace Neaslator.Features.RetryFailedTranslations;

public sealed class RetryTranslationHandler(
    NeaslatorDbContext db,
    IPublishEndpoint publisher,
    TimeProvider clock)
{
    public Task<IResult> HandleAsync(
        string menuId,
        RetryTranslationRequest request,
        GatewayCaller caller,
        CancellationToken ct) =>
        ExecuteAsync(menuId, request, caller, db, publisher, ct, clock);

    internal static async Task<IResult> ExecuteAsync(
        string menuId,
        RetryTranslationRequest request,
        GatewayCaller caller,
        NeaslatorDbContext db,
        IPublishEndpoint publisher,
        CancellationToken ct,
        TimeProvider? clock = null)
    {
        if (!Ulid.TryParse(menuId, out Ulid parsedMenuId))
            return Results.BadRequest(new { error = "Invalid menu ID format" });

        if (string.IsNullOrWhiteSpace(request.SourceLanguageCode)
            || InputGuard.ContainsDisallowedControlChars(request.SourceLanguageCode))
            return Results.BadRequest(new { error = "SourceLanguageCode is required" });

        if (string.IsNullOrWhiteSpace(request.VenueType)
            || InputGuard.ContainsDisallowedControlChars(request.VenueType))
            return Results.BadRequest(new { error = "VenueType is required" });

        if (string.IsNullOrWhiteSpace(request.CuisineType)
            || InputGuard.ContainsDisallowedControlChars(request.CuisineType))
            return Results.BadRequest(new { error = "CuisineType is required" });

        var snapshot = await db.MenuPublishSnapshots
            .Where(s => s.MenuId == parsedMenuId)
            .AsNoTracking()
            .FirstOrDefaultAsync(ct);

        if (snapshot is null || !caller.MaySee(snapshot.TenantId))
            return Results.NotFound(new { error = "No translation history for this menu" });

        if (!caller.MayWriteMenu(snapshot.TenantId, snapshot.OwnerId))
            return Results.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "FORBIDDEN",
                detail: "Missing permission or venue scope to retry menu translations.");

        await publisher.Publish(new StartTranslationCommand
        {
            MenuId = parsedMenuId,
            OwnerId = snapshot.OwnerId,
            TenantId = snapshot.TenantId,
            SourceLanguageCode = request.SourceLanguageCode,
            TargetLanguageCode = string.IsNullOrWhiteSpace(request.TargetLanguageCode) ? null : request.TargetLanguageCode.Trim(),
            VenueType = request.VenueType,
            CuisineType = request.CuisineType,
            IgnorePreviousSnapshot = true,
            TriggeredAt = (clock ?? TimeProvider.System).GetUtcNow()
        }, ct);

        await db.SaveChangesAsync(ct);

        return Results.Accepted(value: new { menuId = parsedMenuId, status = "retry_scheduled" });
    }
}
