using Microsoft.AspNetCore.Mvc;
using Neaslator.Persistence;

namespace Neaslator.Features.TranslationMemoryStats;

public static class MemoryStatsEndpoint
{
    public static void Map(RouteGroupBuilder group)
    {
        group.MapGet(
            "/translate/v1/memory/stats",
            (HttpRequest request, [FromServices] MemoryStatsHandler handler, CancellationToken ct) =>
                handler.HandleAsync(GatewayCaller.From(request), ct));
    }

    internal static Task<IResult> HandleAsync(GatewayCaller caller, NeaslatorDbContext db, CancellationToken ct) =>
        MemoryStatsHandler.QueryAsync(caller, db, ct);
}
