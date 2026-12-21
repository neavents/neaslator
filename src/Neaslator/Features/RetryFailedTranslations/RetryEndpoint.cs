using MassTransit;
using Microsoft.AspNetCore.Mvc;
using Neaslator.Persistence;

namespace Neaslator.Features.RetryFailedTranslations;

public static class RetryEndpoint
{
    public static void Map(RouteGroupBuilder group)
    {
        group.MapPost("/translate/v1/menu/{menuId}/retry", (
            string menuId,
            RetryTranslationRequest request,
            HttpRequest httpRequest,
            [FromServices] RetryTranslationHandler handler,
            CancellationToken ct) => handler.HandleAsync(menuId, request, GatewayCaller.From(httpRequest), ct));
    }

    internal static Task<IResult> HandleAsync(
        string menuId,
        RetryTranslationRequest request,
        GatewayCaller caller,
        NeaslatorDbContext db,
        IPublishEndpoint publisher,
        CancellationToken ct,
        TimeProvider? clock = null) =>
        RetryTranslationHandler.ExecuteAsync(menuId, request, caller, db, publisher, ct, clock);
}

public sealed record RetryTranslationRequest(
    string SourceLanguageCode,
    string VenueType,
    string CuisineType,
    string? TargetLanguageCode = null);
