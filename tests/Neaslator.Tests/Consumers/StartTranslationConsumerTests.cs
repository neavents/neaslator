using System.Text.Json;
using FluentAssertions;
using MassTransit;
using MassTransit.Testing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Neavents.Messaging.Contracts.Translation;
using Neaslator.Domain.Entities;
using Neaslator.Domain.Enums;
using Neaslator.Features.TranslateMenu;
using Neaslator.Infrastructure.Cache;
using Neaslator.Infrastructure.Diff;
using Neaslator.Infrastructure.MenuData;
using Neaslator.Infrastructure.Notifications;
using Neaslator.Infrastructure.Providers;
using Neaslator.Persistence;
using NSubstitute;

namespace Neaslator.Tests.Consumers;

/// <summary>
/// End-to-end coverage of the translation saga (<see cref="StartTranslationConsumer"/>) via the
/// MassTransit in-memory harness with a fully-cached pipeline, so the flow runs without a live
/// LLM: fetch snapshot -> diff -> resolve cache -> persist snapshot -> assemble -> publish
/// MenuTranslationCompletedEvent -> notify. Also covers the snapshot-not-found short circuit.
/// </summary>
public sealed class StartTranslationConsumerTests
{
    private readonly IMenuDataProvider _menuData = Substitute.For<IMenuDataProvider>();
    private readonly ITranslationCache _cache = Substitute.For<ITranslationCache>();
    private readonly ITranslationRouter _router = Substitute.For<ITranslationRouter>();
    private readonly IClientProxy _clientProxy = Substitute.For<IClientProxy>();

    private ServiceProvider BuildHarness(string dbName)
    {
        IHubContext<TranslationHub> hub = Substitute.For<IHubContext<TranslationHub>>();
        IHubClients clients = Substitute.For<IHubClients>();
        hub.Clients.Returns(clients);
        clients.Group(Arg.Any<string>()).Returns(_clientProxy);

        return new ServiceCollection()
            .AddLogging()
            .AddDbContext<NeaslatorDbContext>(o => o.UseInMemoryDatabase(dbName))
            .AddSingleton(_menuData)
            .AddSingleton(_cache)
            .AddSingleton(_router)
            .AddSingleton(hub)
            .AddScoped<TranslationNotifier>()
            .AddScoped<TranslationPipeline>()
            .AddSingleton<Neaslator.Infrastructure.LanguagePolicy.ITranslationLanguagePolicySource>(Neaslator.Tests.Shared.FixedLanguagePolicy.Unrestricted)
            .AddMassTransitTestHarness(x =>
            {
                x.AddConsumer<StartTranslationConsumer>();
                x.UsingInMemory((context, cfg) => cfg.ConfigureEndpoints(context));
            })
            .BuildServiceProvider(true);
    }

    private static async Task SeedLanguages(ServiceProvider provider, params string[] codes)
    {
        using IServiceScope scope = provider.CreateScope();
        NeaslatorDbContext db = scope.ServiceProvider.GetRequiredService<NeaslatorDbContext>();
        short order = 0;
        foreach (string code in codes)
            db.SupportedLanguages.Add(new SupportedLanguage { Code = code, EnglishName = code, NativeName = code, IsActive = true, SortOrder = order++ });
        await db.SaveChangesAsync();
    }

    private void CacheReturnsHitsForEverything()
    {
        _cache.LookupAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                string text = ci.ArgAt<string>(1);
                IReadOnlyList<string> targets = ci.ArgAt<IReadOnlyList<string>>(3);
                return (IReadOnlyList<CacheLookupResult>)targets
                    .Select(t => new CacheLookupResult(t,
                        new CachedTranslation($"{text}::{t}", TranslationProviderTier.Primary, 1f, text),
                        CacheSource.L1Garnet))
                    .ToList();
            });
    }

    private static MenuSnapshot SingleItemSnapshot(Ulid sectionId, Ulid itemId) => new()
    {
        Sections =
        [
            new SectionSnapshot
            {
                Id = sectionId,
                Name = "Starters",
                Items = [new ItemSnapshot { Id = itemId, Name = "Soup", Description = "Tomato soup" }]
            }
        ]
    };

    private static StartTranslationCommand Command(Ulid menuId, Ulid ownerId) => new()
    {
        MenuId = menuId,
        OwnerId = ownerId,
        SourceLanguageCode = "en",
        VenueType = "Restaurant",
        CuisineType = "Italian",
        TriggeredAt = DateTimeOffset.UtcNow
    };

    /// <summary>A section holding one item that has two sub-items — a portion and a size.</summary>
    private static MenuSnapshot ItemWithSubItemsSnapshot(Ulid sectionId, Ulid itemId, Ulid subA, Ulid subB) => new()
    {
        Sections =
        [
            new SectionSnapshot
            {
                Id = sectionId,
                Name = "Starters",
                Items =
                [
                    new ItemSnapshot
                    {
                        Id = itemId,
                        Name = "Soup",
                        Description = "Tomato soup",
                        SubItems =
                        [
                            new SubItemSnapshot { Id = subA, Name = "Small bowl" },
                            new SubItemSnapshot { Id = subB, Name = "Large bowl", Description = "Serves two" },
                        ],
                    }
                ]
            }
        ]
    };

    [Fact]
    public async Task SubItemTranslationsReachTheCompletionEvent()
    {
        // The defect this pins: sub-items were translated and then thrown away.
        //
        // DiffEngine has always sent them to the provider — AddSubItemUnits sits directly beside
        // AddItemUnits — so every portion, size and variant was translated, paid for at the LLM and
        // written to the translation memory. The assembly loop then built the completion event from
        // section.Items alone, and not one of those translations ever reached the wire.
        //
        // Nothing reported it. The payload was valid, the item names above the sub-items were
        // correct, and a diner simply saw every variant in the source language in every language.
        //
        // They belong in the SAME Items list rather than a nested one, because qrmenu-edge's parser
        // gives each sub-item its own dense id and its own SourceIds entry, and its translator
        // resolves every entry in this list against that dictionary. A flat list is therefore
        // translated by the code already at the edge — no contract change, no edge change.
        Ulid menuId = Ulid.NewUlid();
        Ulid ownerId = Ulid.NewUlid();
        Ulid sectionId = Ulid.NewUlid();
        Ulid itemId = Ulid.NewUlid();
        Ulid subA = Ulid.NewUlid();
        Ulid subB = Ulid.NewUlid();

        _menuData.GetMenuSnapshotAsync(menuId, Arg.Any<Ulid>(), Arg.Any<Ulid?>(), Arg.Any<CancellationToken>())
            .Returns(ItemWithSubItemsSnapshot(sectionId, itemId, subA, subB));
        CacheReturnsHitsForEverything();

        await using ServiceProvider provider = BuildHarness($"saga-subitems-{menuId}");
        await SeedLanguages(provider, "fr");
        ITestHarness harness = provider.GetRequiredService<ITestHarness>();
        await harness.Start();
        try
        {
            await harness.Bus.Publish(Command(menuId, ownerId));

            Assert.True(await harness.Published.Any<MenuTranslationCompletedEvent>());

            MenuTranslationCompletedEvent evt = harness.Published
                .Select<MenuTranslationCompletedEvent>()
                .Select(p => p.Context.Message)
                .First();

            TranslatedSectionData section = Assert.Single(
                evt.TranslatedMenus.Single(m => m.LanguageCode == "fr").Sections);

            // Three entries: the item and both sub-items, each keyed by its own id.
            Assert.Equal(3, section.Items.Count);

            TranslatedItemData small = Assert.Single(section.Items, i => i.ItemId == subA);
            Assert.Equal("Small bowl::fr", small.TranslatedName);

            TranslatedItemData large = Assert.Single(section.Items, i => i.ItemId == subB);
            Assert.Equal("Large bowl::fr", large.TranslatedName);

            // A sub-item description is carried too. It is the field most likely to be dropped
            // silently, because most sub-items do not have one and a test using only names would
            // pass with it missing.
            Assert.Equal("Serves two::fr", large.TranslatedDescription);
        }
        finally
        {
            await harness.Stop();
        }
    }

    [Fact]
    public async Task HappyPath_PublishesCompletedEvent_SavesSnapshot_Notifies()
    {
        Ulid menuId = Ulid.NewUlid();
        Ulid ownerId = Ulid.NewUlid();
        Ulid sectionId = Ulid.NewUlid();
        Ulid itemId = Ulid.NewUlid();

        _menuData.GetMenuSnapshotAsync(menuId, Arg.Any<Ulid>(), Arg.Any<Ulid?>(), Arg.Any<CancellationToken>())
            .Returns(SingleItemSnapshot(sectionId, itemId));
        CacheReturnsHitsForEverything();

        await using ServiceProvider provider = BuildHarness($"saga-happy-{menuId}");
        await SeedLanguages(provider, "fr", "de");
        ITestHarness harness = provider.GetRequiredService<ITestHarness>();
        await harness.Start();
        try
        {
            await harness.Bus.Publish(Command(menuId, ownerId));

            (await harness.Consumed.Any<StartTranslationCommand>()).Should().BeTrue();
            (await harness.Published.Any<MenuTranslationCompletedEvent>()).Should().BeTrue();

            IPublishedMessage<MenuTranslationCompletedEvent> published =
                harness.Published.Select<MenuTranslationCompletedEvent>().First();
            MenuTranslationCompletedEvent evt = published.Context.Message;
            evt.MenuId.Should().Be(menuId);
            evt.OwnerId.Should().Be(ownerId);
            evt.TotalLanguages.Should().Be(2);
            evt.CompletedLanguages.Should().Be(2);
            evt.FailedLanguages.Should().Be(0);
            evt.TranslatedMenus.Should().HaveCount(2);
            evt.TranslatedMenus.Should().OnlyContain(m => m.Sections.Count == 1 && m.Sections[0].Items.Count == 1);

            // Router is never touched on a full cache hit.
            await _router.DidNotReceive().TranslateAsync(Arg.Any<TranslationBatchRequest>(), Arg.Any<CancellationToken>());

            // Snapshot persisted exactly once for this menu.
            using IServiceScope scope = provider.CreateScope();
            NeaslatorDbContext db = scope.ServiceProvider.GetRequiredService<NeaslatorDbContext>();
            (await db.MenuPublishSnapshots.CountAsync(s => s.MenuId == menuId)).Should().Be(1);

            // Started (+ target list) + per-language Progress (2 langs) + Completed notifications were sent to the owner group.
            await _clientProxy.ReceivedWithAnyArgs(5).SendCoreAsync(default!, default!, default);
        }
        finally
        {
            await harness.Stop();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CompletedEventCarriesTheCommandTenant(bool hasTenant)
    {
        Ulid menuId = Ulid.NewUlid();
        Ulid ownerId = Ulid.NewUlid();
        Ulid? tenantId = hasTenant ? Ulid.NewUlid() : null;

        _menuData.GetMenuSnapshotAsync(menuId, Arg.Any<Ulid>(), Arg.Any<Ulid?>(), Arg.Any<CancellationToken>())
            .Returns(SingleItemSnapshot(Ulid.NewUlid(), Ulid.NewUlid()));
        CacheReturnsHitsForEverything();

        await using ServiceProvider provider = BuildHarness($"saga-tenant-{menuId}");
        await SeedLanguages(provider, "fr");
        ITestHarness harness = provider.GetRequiredService<ITestHarness>();
        await harness.Start();
        try
        {
            await harness.Bus.Publish(Command(menuId, ownerId) with { TenantId = tenantId });

            (await harness.Published.Any<MenuTranslationCompletedEvent>()).Should().BeTrue();

            MenuTranslationCompletedEvent evt = harness.Published.Select<MenuTranslationCompletedEvent>().First().Context.Message;
            evt.TenantId.Should().Be(tenantId);
            evt.OwnerId.Should().Be(ownerId);
        }
        finally
        {
            await harness.Stop();
        }
    }

    [Fact]
    public async Task PartialFailure_ReportsCompletedAndFailedLanguages()
    {
        Ulid menuId = Ulid.NewUlid();
        Ulid ownerId = Ulid.NewUlid();
        Ulid sectionId = Ulid.NewUlid();
        Ulid itemId = Ulid.NewUlid();

        _menuData.GetMenuSnapshotAsync(menuId, Arg.Any<Ulid>(), Arg.Any<Ulid?>(), Arg.Any<CancellationToken>())
            .Returns(SingleItemSnapshot(sectionId, itemId));

        // fr resolves from cache; de misses and is sent to the provider.
        _cache.LookupAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                string text = ci.ArgAt<string>(1);
                IReadOnlyList<string> targets = ci.ArgAt<IReadOnlyList<string>>(3);
                return (IReadOnlyList<CacheLookupResult>)targets.Select(t =>
                    t == "fr"
                        ? new CacheLookupResult(t, new CachedTranslation($"{text}::fr", TranslationProviderTier.Primary, 1f, text), CacheSource.L1Garnet)
                        : new CacheLookupResult(t, null, CacheSource.Miss)).ToList();
            });

        // The provider (only hit for de) fails.
        _router.TranslateAsync(Arg.Any<TranslationBatchRequest>(), Arg.Any<CancellationToken>())
            .Returns(new TranslationBatchResult
            {
                IsSuccess = false,
                Translations = [],
                TokenUsage = new TokenUsage(0, 0, 0),
                ErrorMessage = "provider down"
            });

        await using ServiceProvider provider = BuildHarness($"saga-partial-{menuId}");
        await SeedLanguages(provider, "fr", "de");
        ITestHarness harness = provider.GetRequiredService<ITestHarness>();
        await harness.Start();
        try
        {
            await harness.Bus.Publish(Command(menuId, ownerId));

            (await harness.Consumed.Any<StartTranslationCommand>()).Should().BeTrue();
            (await harness.Published.Any<MenuTranslationCompletedEvent>()).Should().BeTrue();

            MenuTranslationCompletedEvent evt = harness.Published.Select<MenuTranslationCompletedEvent>().First().Context.Message;
            evt.TotalLanguages.Should().Be(2);
            evt.CompletedLanguages.Should().Be(1);
            evt.FailedLanguages.Should().Be(1);
            evt.FailedLanguageCodes.Should().ContainSingle().And.Contain("de");
            evt.TranslatedMenus.Should().ContainSingle(m => m.LanguageCode == "fr");
        }
        finally
        {
            await harness.Stop();
        }
    }

    /// <summary>
    /// An explicit request translates the whole menu even when nothing has changed.
    /// </summary>
    /// <remarks>
    /// This is the fix for "I pressed Translate, the toast went green, nothing appeared". A person
    /// pressing the button wants the languages they are MISSING, not the text that has CHANGED —
    /// and once a snapshot exists, the diff for an unmodified menu is empty for ever.
    ///
    /// It is affordable because the cache answers everything already translated: the run only pays
    /// for what is genuinely absent, which is also what lets a second press finish a run the
    /// provider chain abandoned partway through.
    /// </remarks>
    [Fact]
    public async Task ExplicitRequest_IgnoresThePreviousSnapshotAndTranslatesEverything()
    {
        Ulid menuId = Ulid.NewUlid();
        Ulid ownerId = Ulid.NewUlid();
        Ulid sectionId = Ulid.NewUlid();
        Ulid itemId = Ulid.NewUlid();
        MenuSnapshot snapshot = SingleItemSnapshot(sectionId, itemId);

        _menuData.GetMenuSnapshotAsync(menuId, Arg.Any<Ulid>(), Arg.Any<Ulid?>(), Arg.Any<CancellationToken>()).Returns(snapshot);
        CacheReturnsHitsForEverything();

        await using ServiceProvider provider = BuildHarness($"saga-explicit-{menuId}");
        await SeedLanguages(provider, "fr", "de");

        // The snapshot is already current — a publish-triggered run would diff to nothing here.
        using (IServiceScope seed = provider.CreateScope())
        {
            NeaslatorDbContext seedDb = seed.ServiceProvider.GetRequiredService<NeaslatorDbContext>();
            seedDb.MenuPublishSnapshots.Add(new MenuPublishSnapshot
            {
                MenuId = menuId,
                OwnerId = ownerId,
                SnapshotJson = JsonSerializer.Serialize(snapshot),
                PublishedAt = DateTimeOffset.UtcNow.AddDays(-1)
            });
            await seedDb.SaveChangesAsync();
        }

        ITestHarness harness = provider.GetRequiredService<ITestHarness>();
        await harness.Start();
        try
        {
            await harness.Bus.Publish(Command(menuId, ownerId) with { IgnorePreviousSnapshot = true });

            (await harness.Published.Any<MenuTranslationCompletedEvent>()).Should().BeTrue();

            MenuTranslationCompletedEvent evt = harness.Published.Select<MenuTranslationCompletedEvent>().First().Context.Message;
            evt.TotalLanguages.Should().Be(2, "an explicit request does not subtract a snapshot");
            evt.CompletedLanguages.Should().Be(2);
            evt.TranslatedMenus.Should().HaveCount(2);
        }
        finally
        {
            await harness.Stop();
        }
    }

    /// <summary>
    /// Naming a target language runs that language and no other.
    /// </summary>
    /// <remarks>
    /// The dashboard has always sent one, and it was discarded in MenuTranslationRequestedConsumer
    /// because StartTranslationCommand had no field to carry it — so asking for German re-ran every
    /// active language at provider cost.
    /// </remarks>
    [Fact]
    public async Task ARequestedTargetLanguage_NarrowsTheRunToThatLanguage()
    {
        Ulid menuId = Ulid.NewUlid();
        Ulid ownerId = Ulid.NewUlid();
        Ulid sectionId = Ulid.NewUlid();
        Ulid itemId = Ulid.NewUlid();

        _menuData.GetMenuSnapshotAsync(menuId, Arg.Any<Ulid>(), Arg.Any<Ulid?>(), Arg.Any<CancellationToken>())
            .Returns(SingleItemSnapshot(sectionId, itemId));
        CacheReturnsHitsForEverything();

        await using ServiceProvider provider = BuildHarness($"saga-target-{menuId}");
        await SeedLanguages(provider, "fr", "de");
        ITestHarness harness = provider.GetRequiredService<ITestHarness>();
        await harness.Start();
        try
        {
            await harness.Bus.Publish(Command(menuId, ownerId) with { TargetLanguageCode = "de" });

            (await harness.Published.Any<MenuTranslationCompletedEvent>()).Should().BeTrue();

            MenuTranslationCompletedEvent evt = harness.Published.Select<MenuTranslationCompletedEvent>().First().Context.Message;
            evt.TotalLanguages.Should().Be(1);
            evt.TranslatedMenus.Should().ContainSingle(m => m.LanguageCode == "de");
        }
        finally
        {
            await harness.Stop();
        }
    }

    /// <summary>
    /// A run that completed no languages leaves the previous snapshot exactly where it was.
    /// </summary>
    /// <remarks>
    /// This asserted the opposite — that the timestamp advances — and that is the mechanism behind
    /// "the toast said it worked and nothing appeared". The snapshot is what the diff subtracts, so
    /// advancing it on a run that produced nothing records "this text has been dealt with" when it
    /// has not. Every later press of Translate then diffs to zero and returns 0/0, permanently,
    /// until somebody edits a dish name.
    /// </remarks>
    [Fact]
    public async Task ExistingSnapshotIdenticalToCurrent_NoChanges_LeavesTheSnapshotAlone()
    {
        Ulid menuId = Ulid.NewUlid();
        Ulid ownerId = Ulid.NewUlid();
        Ulid sectionId = Ulid.NewUlid();
        Ulid itemId = Ulid.NewUlid();
        MenuSnapshot snapshot = SingleItemSnapshot(sectionId, itemId);

        _menuData.GetMenuSnapshotAsync(menuId, Arg.Any<Ulid>(), Arg.Any<Ulid?>(), Arg.Any<CancellationToken>()).Returns(snapshot);
        CacheReturnsHitsForEverything();

        await using ServiceProvider provider = BuildHarness($"saga-nochange-{menuId}");
        await SeedLanguages(provider, "fr", "de");

        // Pre-existing snapshot identical to the current one -> diff is empty.
        DateTimeOffset seededAt = DateTimeOffset.UtcNow.AddDays(-1);
        using (IServiceScope seed = provider.CreateScope())
        {
            NeaslatorDbContext seedDb = seed.ServiceProvider.GetRequiredService<NeaslatorDbContext>();
            seedDb.MenuPublishSnapshots.Add(new MenuPublishSnapshot
            {
                MenuId = menuId,
                OwnerId = ownerId,
                SnapshotJson = JsonSerializer.Serialize(snapshot),
                PublishedAt = seededAt
            });
            await seedDb.SaveChangesAsync();
        }

        ITestHarness harness = provider.GetRequiredService<ITestHarness>();
        await harness.Start();
        try
        {
            await harness.Bus.Publish(Command(menuId, ownerId));

            (await harness.Consumed.Any<StartTranslationCommand>()).Should().BeTrue();
            (await harness.Published.Any<MenuTranslationCompletedEvent>()).Should().BeTrue();

            MenuTranslationCompletedEvent evt = harness.Published.Select<MenuTranslationCompletedEvent>().First().Context.Message;
            evt.TotalLanguages.Should().Be(0, "an identical snapshot yields no diff");
            evt.CompletedLanguages.Should().Be(0);
            evt.FailedLanguages.Should().Be(0);
            evt.TranslatedMenus.Should().BeEmpty();

            // The existing row is neither duplicated nor touched: nothing was translated, so the
            // next attempt must still see the same work to do.
            using IServiceScope scope = provider.CreateScope();
            NeaslatorDbContext db = scope.ServiceProvider.GetRequiredService<NeaslatorDbContext>();
            List<MenuPublishSnapshot> rows = await db.MenuPublishSnapshots.Where(s => s.MenuId == menuId).ToListAsync();
            rows.Should().ContainSingle();
            rows[0].PublishedAt.Should().Be(seededAt);
        }
        finally
        {
            await harness.Stop();
        }
    }

    [Fact]
    public async Task MenuFetchThrows_ConsumerFaults_NoCompletedEventPublished()
    {
        Ulid menuId = Ulid.NewUlid();
        Ulid ownerId = Ulid.NewUlid();

        _menuData.GetMenuSnapshotAsync(menuId, Arg.Any<Ulid>(), Arg.Any<Ulid?>(), Arg.Any<CancellationToken>())
            .Returns<MenuSnapshot?>(_ => throw new HttpRequestException("menu service unreachable"));

        await using ServiceProvider provider = BuildHarness($"saga-throw-{menuId}");
        await SeedLanguages(provider, "fr", "de");
        ITestHarness harness = provider.GetRequiredService<ITestHarness>();
        await harness.Start();
        try
        {
            await harness.Bus.Publish(Command(menuId, ownerId));

            (await harness.Consumed.Any<StartTranslationCommand>()).Should().BeTrue();

            // The saga rethrows -> the message faults with the original exception.
            IReceivedMessage<StartTranslationCommand> consumed =
                harness.Consumed.Select<StartTranslationCommand>().First();
            consumed.Exception.Should().BeOfType<HttpRequestException>();

            harness.Published.Select<MenuTranslationCompletedEvent>().Should().BeEmpty();

            // "Started" was still announced before the failure.
            await _clientProxy.ReceivedWithAnyArgs(1).SendCoreAsync(default!, default!, default);
        }
        finally
        {
            await harness.Stop();
        }
    }

    [Fact]
    public async Task SnapshotNotFound_ShortCircuits_NoCompletedEventPublished()
    {
        Ulid menuId = Ulid.NewUlid();
        Ulid ownerId = Ulid.NewUlid();

        _menuData.GetMenuSnapshotAsync(menuId, Arg.Any<Ulid>(), Arg.Any<Ulid?>(), Arg.Any<CancellationToken>())
            .Returns((MenuSnapshot?)null);

        await using ServiceProvider provider = BuildHarness($"saga-null-{menuId}");
        await SeedLanguages(provider, "fr", "de");
        ITestHarness harness = provider.GetRequiredService<ITestHarness>();
        await harness.Start();
        try
        {
            await harness.Bus.Publish(Command(menuId, ownerId));

            (await harness.Consumed.Any<StartTranslationCommand>()).Should().BeTrue();

            // No completion event, no snapshot saved.
            harness.Published.Select<MenuTranslationCompletedEvent>().Should().BeEmpty();
            using IServiceScope scope = provider.CreateScope();
            NeaslatorDbContext db = scope.ServiceProvider.GetRequiredService<NeaslatorDbContext>();
            (await db.MenuPublishSnapshots.CountAsync(s => s.MenuId == menuId)).Should().Be(0);

            // Only the "Started" notification fired before the short circuit.
            await _clientProxy.ReceivedWithAnyArgs(1).SendCoreAsync(default!, default!, default);
        }
        finally
        {
            await harness.Stop();
        }
    }

    [Fact]
    public async Task The_snapshot_records_the_menus_tenant()
    {
        Ulid menuId = Ulid.NewUlid();
        Ulid tenantId = Ulid.NewUlid();

        _menuData.GetMenuSnapshotAsync(menuId, Arg.Any<Ulid>(), Arg.Any<Ulid?>(), Arg.Any<CancellationToken>())
            .Returns(SingleItemSnapshot(Ulid.NewUlid(), Ulid.NewUlid()));
        CacheReturnsHitsForEverything();

        await using ServiceProvider provider = BuildHarness($"saga-tenant-{menuId}");
        await SeedLanguages(provider, "fr");
        ITestHarness harness = provider.GetRequiredService<ITestHarness>();
        await harness.Start();
        try
        {
            await harness.Bus.Publish(Command(menuId, Ulid.NewUlid()) with { TenantId = tenantId });
            (await harness.Published.Any<MenuTranslationCompletedEvent>()).Should().BeTrue();

            using IServiceScope scope = provider.CreateScope();
            NeaslatorDbContext db = scope.ServiceProvider.GetRequiredService<NeaslatorDbContext>();
            (await db.MenuPublishSnapshots.SingleAsync(s => s.MenuId == menuId)).TenantId.Should().Be(tenantId);
        }
        finally
        {
            await harness.Stop();
        }
    }

    [Fact]
    public async Task A_row_written_before_tenants_were_recorded_is_stamped_even_when_nothing_changed()
    {
        Ulid menuId = Ulid.NewUlid();
        Ulid ownerId = Ulid.NewUlid();
        Ulid tenantId = Ulid.NewUlid();
        MenuSnapshot snapshot = SingleItemSnapshot(Ulid.NewUlid(), Ulid.NewUlid());

        _menuData.GetMenuSnapshotAsync(menuId, Arg.Any<Ulid>(), Arg.Any<Ulid?>(), Arg.Any<CancellationToken>()).Returns(snapshot);
        CacheReturnsHitsForEverything();

        await using ServiceProvider provider = BuildHarness($"saga-legacy-tenant-{menuId}");
        await SeedLanguages(provider, "fr");

        DateTimeOffset seededAt = DateTimeOffset.UtcNow.AddDays(-1);
        using (IServiceScope seed = provider.CreateScope())
        {
            NeaslatorDbContext seedDb = seed.ServiceProvider.GetRequiredService<NeaslatorDbContext>();
            seedDb.MenuPublishSnapshots.Add(new MenuPublishSnapshot
            {
                MenuId = menuId,
                OwnerId = ownerId,
                SnapshotJson = JsonSerializer.Serialize(snapshot),
                PublishedAt = seededAt
            });
            await seedDb.SaveChangesAsync();
        }

        ITestHarness harness = provider.GetRequiredService<ITestHarness>();
        await harness.Start();
        try
        {
            await harness.Bus.Publish(Command(menuId, ownerId) with { TenantId = tenantId });
            (await harness.Published.Any<MenuTranslationCompletedEvent>()).Should().BeTrue();

            using IServiceScope scope = provider.CreateScope();
            NeaslatorDbContext db = scope.ServiceProvider.GetRequiredService<NeaslatorDbContext>();
            MenuPublishSnapshot row = await db.MenuPublishSnapshots.SingleAsync(s => s.MenuId == menuId);
            row.TenantId.Should().Be(tenantId);
            row.PublishedAt.Should().Be(seededAt, "stamping the tenant is not a translation");
        }
        finally
        {
            await harness.Stop();
        }
    }
}
