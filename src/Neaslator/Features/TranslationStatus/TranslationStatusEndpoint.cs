using Microsoft.AspNetCore.Mvc;
using Neaslator.Persistence;

namespace Neaslator.Features.TranslationStatus;

public static class TranslationStatusEndpoint
{
    public static void Map(RouteGroupBuilder group)
    {
        group.MapGet("/translate/v1/menu/{menuId}/status",
            (string menuId, HttpRequest request, [FromServices] TranslationStatusHandler handler, CancellationToken ct) =>
                handler.HandleAsync(menuId, GatewayCaller.From(request), ct));
    }

    internal static Task<IResult> HandleAsync(
        string menuId, GatewayCaller caller, NeaslatorDbContext db, CancellationToken ct) =>
        TranslationStatusHandler.QueryAsync(menuId, caller, db, ct);
}
