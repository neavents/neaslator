using MassTransit;
using Microsoft.AspNetCore.Mvc;
using Neaslator.Features.QualityUpgrade;
using Neaslator.Infrastructure.Cache;
using Neaslator.Infrastructure.Providers;
using Neaslator.Persistence;
using StackExchange.Redis;

namespace Neaslator.Features.Admin;

public sealed record PurgeCacheRequest(
    string Mode = "l1_all",
    long? SourceHash = null,
    string? TargetLanguageCode = null,
    string? SourceLanguageCode = null);

public static class NeaslatorAdminEndpoints
{
    public static void Map(RouteGroupBuilder group)
    {
        group.MapGet("/translate/v1/admin/jobs", (
            HttpRequest request,
            [FromServices] NeaslatorAdminHandler handler,
            CancellationToken ct) =>
            handler.GetJobsAsync(GatewayCaller.From(request), ct));

        group.MapGet("/translate/v1/admin/dlq", (
            HttpRequest request,
            [FromServices] NeaslatorAdminHandler handler,
            CancellationToken ct) =>
            handler.GetDlqAsync(GatewayCaller.From(request), ct));

        group.MapPost("/translate/v1/admin/dlq/{menuId}/retry", (
            string menuId,
            HttpRequest request,
            [FromServices] NeaslatorAdminHandler handler,
            CancellationToken ct) =>
            handler.RetryDlqMenuAsync(menuId, GatewayCaller.From(request), ct));

        group.MapPost("/translate/v1/admin/quality-upgrade/run", (
            HttpRequest request,
            [FromServices] NeaslatorAdminHandler handler,
            CancellationToken ct) =>
            handler.TriggerQualityUpgradeAsync(GatewayCaller.From(request), ct));

        group.MapPost("/translate/v1/admin/cache/purge", (
            PurgeCacheRequest body,
            HttpRequest request,
            [FromServices] NeaslatorAdminHandler handler,
            CancellationToken ct) =>
            handler.PurgeCacheAsync(body, GatewayCaller.From(request), ct));
    }

    internal static Task<IResult> GetJobsAsync(
        GatewayCaller caller,
        NeaslatorDbContext db,
        ProviderHealthRegistry healthRegistry,
        QualityUpgradeTracker upgradeTracker,
        CancellationToken ct) =>
        NeaslatorAdminHandler.QueryJobsAsync(caller, db, healthRegistry, upgradeTracker, ct);

    internal static Task<IResult> GetDlqAsync(
        GatewayCaller caller,
        NeaslatorDbContext db,
        CancellationToken ct) =>
        NeaslatorAdminHandler.QueryDlqAsync(caller, db, ct);

    internal static Task<IResult> RetryDlqMenuAsync(
        string menuId,
        GatewayCaller caller,
        NeaslatorDbContext db,
        IPublishEndpoint publisher,
        TimeProvider clock,
        CancellationToken ct) =>
        NeaslatorAdminHandler.ExecuteRetryDlqMenuAsync(menuId, caller, db, publisher, clock, ct);

    internal static Task<IResult> TriggerQualityUpgradeAsync(
        GatewayCaller caller,
        QualityUpgradeJob? job,
        QualityUpgradeTracker tracker,
        CancellationToken ct) =>
        NeaslatorAdminHandler.ExecuteTriggerQualityUpgradeAsync(caller, job, tracker, ct);

    internal static Task<IResult> PurgeCacheAsync(
        PurgeCacheRequest body,
        GatewayCaller caller,
        NeaslatorDbContext db,
        ITranslationCache cache,
        IConnectionMultiplexer garnet,
        CancellationToken ct) =>
        NeaslatorAdminHandler.ExecutePurgeCacheAsync(body, caller, db, cache, garnet, ct);
}
