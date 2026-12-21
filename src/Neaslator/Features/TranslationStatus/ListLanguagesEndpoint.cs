using Microsoft.AspNetCore.Mvc;
using Neaslator.Persistence;

namespace Neaslator.Features.TranslationStatus;

public static class ListLanguagesEndpoint
{
    public static void Map(RouteGroupBuilder group)
    {
        group.MapGet(
            "/translate/v1/languages",
            ([FromServices] ListLanguagesHandler handler, CancellationToken ct) => handler.HandleAsync(ct));
    }

    internal static Task<IResult> HandleAsync(NeaslatorDbContext db, CancellationToken ct) =>
        ListLanguagesHandler.QueryAsync(db, ct);
}
