using System.Diagnostics;
using MassTransit;
using Neavents.Messaging.Contracts.Translation;
using Neaslator.Observability;
using StackExchange.Redis;

namespace Neaslator.Features.TranslateMenu;

public sealed class MenuPublishedConsumer : IConsumer<MenuPublishedEvent>
{
    private static readonly TimeSpan _debounceWindow = TimeSpan.FromSeconds(5);
    private readonly IConnectionMultiplexer _garnet;
    private readonly IPublishEndpoint _publisher;
    private readonly ILogger<MenuPublishedConsumer> _logger;

    public MenuPublishedConsumer(
        IConnectionMultiplexer garnet,
        IPublishEndpoint publishEndpoint,
        ILogger<MenuPublishedConsumer> logger)
    {
        _garnet = garnet;
        _publisher = publishEndpoint;
        _logger = logger;
    }

    public async Task Consume(ConsumeContext<MenuPublishedEvent> context)
    {
        using Activity? activity = NeaslatorActivitySources.Debounce.StartActivity("MenuPublished.Debounce");
        activity?.SetTag("neaslator.menu_id", context.Message.MenuId.ToString());
        activity?.SetTag("neaslator.owner_id", context.Message.OwnerId.ToString());
        activity?.SetTag("neaslator.source_language", context.Message.SourceLanguageCode);
        activity?.SetTag("neaslator.venue_type", context.Message.VenueType);
        activity?.SetTag("neaslator.cuisine_type", context.Message.CuisineType);
        activity?.SetTag("neaslator.published_at", context.Message.PublishedAt.ToString("O"));

        IDatabase db = _garnet.GetDatabase();
        string debounceKey = $"neaslator:debounce:{context.Message.MenuId}";

        bool isFirst = await db.StringSetAsync(
            debounceKey,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            _debounceWindow,
            When.NotExists);

        activity?.SetTag("neaslator.debounce.is_first", isFirst);

        if (!isFirst)
        {
            // Fixed-window coalesce: do NOT extend TTL past the scheduled fire time, otherwise
            // edits arriving right after the first scheduled run execute get coalesced into a
            // key that no scheduled job will ever pick up again.
            activity?.SetTag("neaslator.debounce.coalesced", true);
            activity?.AddEvent(new ActivityEvent("debounce_coalesced",
                tags: new ActivityTagsCollection([
                    new("menu_id", context.Message.MenuId.ToString()),
                    new("debounce_window_seconds", _debounceWindow.TotalSeconds)
                ])));
            NeaslatorMetrics.DebounceCoalescedTotal.Add(1,
                new KeyValuePair<string, object?>("menu_id", context.Message.MenuId.ToString()));
            _logger.LogInformation("Debounce coalesced for menu {MenuId}", context.Message.MenuId);
            return;
        }

        NeaslatorMetrics.DebounceTriggeredTotal.Add(1,
            new KeyValuePair<string, object?>("menu_id", context.Message.MenuId.ToString()));
        activity?.SetTag("neaslator.debounce.coalesced", false);
        activity?.AddEvent(new ActivityEvent("debounce_triggered",
            tags: new ActivityTagsCollection([
                new("menu_id", context.Message.MenuId.ToString()),
                new("debounce_window_seconds", _debounceWindow.TotalSeconds)
            ])));

        try
        {
            await context.SchedulePublish(_debounceWindow, StartTranslationCommand.From(context.Message));
        }
        catch
        {
            try
            {
                await db.KeyDeleteAsync(debounceKey);
            }
            catch (Exception cleanupEx)
            {
                _logger.LogWarning(cleanupEx, "Failed to release debounce key {DebounceKey} after SchedulePublish failure", debounceKey);
            }

            throw;
        }
    }
}

public sealed record StartTranslationCommand
{
    /// <summary>
    /// Builds the command from the event that triggered it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A named function rather than an object initialiser inside the consumer, because this mapping
    /// is a seam and the seam is what broke. <c>TenantId</c> existed on the event, on this command,
    /// and at the fetch that needs it — and was simply never copied here. Every end was individually
    /// correct, so nothing failed to compile and no assertion anywhere went red; translation just
    /// stopped working for every menu whose owner was not its tenant.
    /// </para>
    /// <para>
    /// Pulled out so a test can assert the mapping directly. The consumer's own output goes through
    /// <c>SchedulePublish</c>, an extension method that cannot be substituted, which is a large part
    /// of why this was never covered.
    /// </para>
    /// </remarks>
    public static StartTranslationCommand From(MenuPublishedEvent message) => new()
    {
        MenuId = message.MenuId,
        OwnerId = message.OwnerId,
        TenantId = message.TenantId,
        SourceLanguageCode = message.SourceLanguageCode,
        VenueType = message.VenueType,
        CuisineType = message.CuisineType,
        TriggeredAt = message.PublishedAt,
    };

    public required Ulid MenuId { get; init; }
    public required Ulid OwnerId { get; init; }

    /// <summary>
    /// The organisation the menu belongs to, which is NOT the owner.
    /// </summary>
    /// <remarks>
    /// The owner is the venue or event; the tenant is the organisation that owns it. The two were
    /// identical on every menu in the estate, so the owner was sent as the tenant header and it
    /// worked by coincidence. The first menu that genuinely belonged to a venue inside an
    /// organisation made the header name a tenant owning nothing, and the menu fetch answered 404.
    ///
    /// Nullable: a publisher that predates the field omits it, and the provider falls back to the
    /// owner — the previous behaviour rather than a hard failure.
    /// </remarks>
    public Ulid? TenantId { get; init; }

    public required string SourceLanguageCode { get; init; }

    /// <summary>
    /// The single language to produce, or null for "every active language except the source".
    /// </summary>
    /// <remarks>
    /// A publish wants every language and leaves this null. A person pressing Translate picked one
    /// in the dashboard, and that choice used to be discarded here — <c>MenuTranslationRequested</c>
    /// carried it and this command had no field to put it in, so the pipeline silently retargeted
    /// the whole active set.
    /// </remarks>
    public string? TargetLanguageCode { get; init; }

    /// <summary>
    /// Translate the whole menu rather than only what changed since the last run.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The diff is right for a publish: the previous snapshot is a faithful record of what has
    /// already been translated, so re-translating unchanged text would spend provider quota for
    /// nothing.
    /// </para>
    /// <para>
    /// It is wrong for an explicit request, and that is the mechanism behind "the toast said it
    /// worked and nothing appeared". The snapshot is written whether or not any language actually
    /// completed, so one failed run leaves a current snapshot with no translations behind it —
    /// after which every press of Translate diffs to zero units and returns "0/0 languages", for
    /// ever, until somebody edits a dish name.
    /// </para>
    /// <para>
    /// Translating the full snapshot is cheap anyway: the L1/L2 cache answers everything already
    /// translated, so a repeat run only pays for what is genuinely missing — which is also what
    /// makes pressing it twice converge when the provider chain exhausts partway through.
    /// </para>
    /// </remarks>
    public bool IgnorePreviousSnapshot { get; init; }

    public required string VenueType { get; init; }
    public required string CuisineType { get; init; }
    public required DateTimeOffset TriggeredAt { get; init; }
}
