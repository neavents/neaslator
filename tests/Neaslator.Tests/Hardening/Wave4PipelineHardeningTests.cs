using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using MassTransit;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Neaslator.Domain.Entities;
using Neaslator.Domain.Enums;
using Neaslator.Features.QualityUpgrade;
using Neaslator.Features.TranslateMenu;
using Neaslator.Infrastructure.Cache;
using Neaslator.Infrastructure.Diff;
using Neaslator.Infrastructure.Hashing;
using Neaslator.Infrastructure.LanguagePolicy;
using Neaslator.Infrastructure.MenuData;
using Neaslator.Infrastructure.Normalization;
using Neaslator.Infrastructure.Notifications;
using Neaslator.Infrastructure.Providers;
using Neaslator.Persistence;
using Neavents.Messaging.Contracts.Identity;
using Neavents.Messaging.Contracts.Translation;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using StackExchange.Redis;

namespace Neaslator.Tests.Hardening;

public sealed class Wave4PipelineHardeningTests
{
    [Fact]
    public void DiffEngine_DoNotTranslate_UncheckedTrueToFalse_DetectsAllFieldsAsDirty()
    {
        Ulid secId = Ulid.NewUlid();
        Ulid itemId = Ulid.NewUlid();
        Ulid subId = Ulid.NewUlid();
        Ulid portionId = Ulid.NewUlid();
        Ulid modGroupId = Ulid.NewUlid();
        Ulid modOptId = Ulid.NewUlid();

        MenuSnapshot previous = new()
        {
            Name = "Menu Title",
            Description = "Menu Desc",
            DoNotTranslateName = true,
            DoNotTranslateDescription = true,
            Sections =
            [
                new SectionSnapshot
                {
                    Id = secId,
                    Name = "Mains",
                    Description = "Hot plates",
                    DoNotTranslateName = true,
                    DoNotTranslateDescription = true,
                    Items =
                    [
                        new ItemSnapshot
                        {
                            Id = itemId,
                            Name = "Adana Kebab",
                            Description = "Spicy lamb",
                            DoNotTranslateName = true,
                            DoNotTranslateDescription = true,
                            Portions = [new PortionOptionSnapshot { Id = portionId, Label = "1.5 Portion", DoNotTranslate = true }],
                            SubItems = [new SubItemSnapshot { Id = subId, Name = "Wrap", Description = "Lavash", DoNotTranslateName = true, DoNotTranslateDescription = true }]
                        }
                    ]
                }
            ],
            ModifierGroups =
            [
                new ModifierGroupSnapshot
                {
                    Id = modGroupId,
                    Name = "Sauce",
                    DoNotTranslateName = true,
                    Options = [new ModifierOptionSnapshot { Id = modOptId, Name = "Garlic", DoNotTranslateName = true }]
                }
            ]
        };

        // Initial run with all DoNotTranslate = true yields zero units.
        DiffEngine.ComputeDiff(previous, previousSnapshot: null).Should().BeEmpty();

        MenuSnapshot current = new()
        {
            Name = "Menu Title",
            Description = "Menu Desc",
            DoNotTranslateName = false,
            DoNotTranslateDescription = false,
            Sections =
            [
                new SectionSnapshot
                {
                    Id = secId,
                    Name = "Mains",
                    Description = "Hot plates",
                    DoNotTranslateName = false,
                    DoNotTranslateDescription = false,
                    Items =
                    [
                        new ItemSnapshot
                        {
                            Id = itemId,
                            Name = "Adana Kebab",
                            Description = "Spicy lamb",
                            DoNotTranslateName = false,
                            DoNotTranslateDescription = false,
                            Portions = [new PortionOptionSnapshot { Id = portionId, Label = "1.5 Portion", DoNotTranslate = false }],
                            SubItems = [new SubItemSnapshot { Id = subId, Name = "Wrap", Description = "Lavash", DoNotTranslateName = false, DoNotTranslateDescription = false }]
                        }
                    ]
                }
            ],
            ModifierGroups =
            [
                new ModifierGroupSnapshot
                {
                    Id = modGroupId,
                    Name = "Sauce",
                    DoNotTranslateName = false,
                    Options = [new ModifierOptionSnapshot { Id = modOptId, Name = "Garlic", DoNotTranslateName = false }]
                }
            ]
        };

        IReadOnlyList<TranslationUnit> diff = DiffEngine.ComputeDiff(current, previous);
        diff.Select(u => u.NormalizedSourceText).Should().BeEquivalentTo(
            "Menu Title",
            "Menu Desc",
            "Mains",
            "Hot plates",
            "Adana Kebab",
            "Spicy lamb",
            "1.5 Portion",
            "Wrap",
            "Lavash",
            "Sauce",
            "Garlic");
    }

    [Fact]
    public void DiffEngine_RespectsDoNotTranslate_OnPortionsAndModifiers_OnInitialAndIncrementalDiff()
    {
        Ulid secId = Ulid.NewUlid();
        Ulid itemId = Ulid.NewUlid();
        Ulid portionSkipped = Ulid.NewUlid();
        Ulid portionAllowed = Ulid.NewUlid();
        Ulid modGroupSkipped = Ulid.NewUlid();
        Ulid modOptSkipped = Ulid.NewUlid();
        Ulid modOptAllowed = Ulid.NewUlid();

        MenuSnapshot snapshot = new()
        {
            Sections =
            [
                new SectionSnapshot
                {
                    Id = secId,
                    Name = "Drinks",
                    Items =
                    [
                        new ItemSnapshot
                        {
                            Id = itemId,
                            Name = "Coffee",
                            Portions =
                            [
                                new PortionOptionSnapshot { Id = portionSkipped, Label = "Venti", DoNotTranslate = true },
                                new PortionOptionSnapshot { Id = portionAllowed, Label = "Large", DoNotTranslate = false }
                            ]
                        }
                    ]
                }
            ],
            ModifierGroups =
            [
                new ModifierGroupSnapshot
                {
                    Id = modGroupSkipped,
                    Name = "Syrup",
                    DoNotTranslateName = true,
                    Options =
                    [
                        new ModifierOptionSnapshot { Id = modOptSkipped, Name = "Monin Vanilla", DoNotTranslateName = true },
                        new ModifierOptionSnapshot { Id = modOptAllowed, Name = "Caramel", DoNotTranslateName = false }
                    ]
                }
            ]
        };

        IReadOnlyList<TranslationUnit> initial = DiffEngine.ComputeDiff(snapshot, previousSnapshot: null);
        initial.Select(u => u.NormalizedSourceText).Should().BeEquivalentTo("Drinks", "Coffee", "Large", "Caramel");

        // Changing text of a DoNotTranslate portion/modifier still emits nothing.
        MenuSnapshot edited = snapshot with
        {
            Sections =
            [
                snapshot.Sections[0] with
                {
                    Items =
                    [
                        snapshot.Sections[0].Items[0] with
                        {
                            Portions =
                            [
                                new PortionOptionSnapshot { Id = portionSkipped, Label = "Trenta", DoNotTranslate = true },
                                new PortionOptionSnapshot { Id = portionAllowed, Label = "Large", DoNotTranslate = false }
                            ]
                        }
                    ]
                }
            ],
            ModifierGroups =
            [
                new ModifierGroupSnapshot
                {
                    Id = modGroupSkipped,
                    Name = "Syrup Brand",
                    DoNotTranslateName = true,
                    Options =
                    [
                        new ModifierOptionSnapshot { Id = modOptSkipped, Name = "Torani Vanilla", DoNotTranslateName = true },
                        new ModifierOptionSnapshot { Id = modOptAllowed, Name = "Caramel", DoNotTranslateName = false }
                    ]
                }
            ]
        };

        DiffEngine.ComputeDiff(edited, snapshot).Should().BeEmpty();
    }

    [Fact]
    public async Task TranslationPipeline_SingleLanguageRequestBeyondMaxCap_IsRejected()
    {
        DbContextOptions<NeaslatorDbContext> dbOpts = new DbContextOptionsBuilder<NeaslatorDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using NeaslatorDbContext db = new(dbOpts);
        db.SupportedLanguages.AddRange(
            new SupportedLanguage { Code = "tr", EnglishName = "Turkish", NativeName = "Türkçe", IsActive = true, SortOrder = 1 },
            new SupportedLanguage { Code = "en", EnglishName = "English", NativeName = "English", IsActive = true, SortOrder = 2 },
            new SupportedLanguage { Code = "de", EnglishName = "German", NativeName = "Deutsch", IsActive = true, SortOrder = 3 },
            new SupportedLanguage { Code = "fr", EnglishName = "French", NativeName = "Français", IsActive = true, SortOrder = 4 },
            new SupportedLanguage { Code = "ja", EnglishName = "Japanese", NativeName = "日本語", IsActive = true, SortOrder = 5 });
        await db.SaveChangesAsync();

        ITranslationCache cache = Substitute.For<ITranslationCache>();
        ITranslationRouter router = Substitute.For<ITranslationRouter>();
        IServiceScopeFactory scopeFactory = Substitute.For<IServiceScopeFactory>();

        TranslationPipeline pipeline = new(db, cache, router, scopeFactory, NullLogger<TranslationPipeline>.Instance);
        MenuSnapshot snapshot = new()
        {
            Sections = [new SectionSnapshot { Id = Ulid.NewUlid(), Name = "Çorbalar", Items = [] }]
        };

        // Plan cap is 2 (ordered active targets after source 'tr': en, de). Requesting 'ja' directly must NOT bypass cap!
        TranslationLanguagePolicy cappedPolicy = new(Allowed: null, MaxLanguages: 2);
        TranslationPipelineResult blocked = await pipeline.ExecuteAsync(
            snapshot, null, "tr", "Restaurant", "Turkish", CancellationToken.None,
            targetLanguageCode: "ja", languagePolicy: cappedPolicy);

        blocked.TotalLanguages.Should().Be(0);
        blocked.Results.Should().BeEmpty();
        await router.DidNotReceive().TranslateAsync(Arg.Any<TranslationBatchRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task StartTranslationConsumer_PlannedTargets_RespectMaxLanguagesCap_AndSingleLanguageBypassClosed()
    {
        DbContextOptions<NeaslatorDbContext> dbOpts = new DbContextOptionsBuilder<NeaslatorDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using NeaslatorDbContext db = new(dbOpts);
        db.SupportedLanguages.AddRange(
            new SupportedLanguage { Code = "tr", EnglishName = "Turkish", NativeName = "Türkçe", IsActive = true, SortOrder = 1 },
            new SupportedLanguage { Code = "en", EnglishName = "English", NativeName = "English", IsActive = true, SortOrder = 2 },
            new SupportedLanguage { Code = "de", EnglishName = "German", NativeName = "Deutsch", IsActive = true, SortOrder = 3 },
            new SupportedLanguage { Code = "fr", EnglishName = "French", NativeName = "Français", IsActive = true, SortOrder = 4 });
        await db.SaveChangesAsync();

        IMenuDataProvider menuData = Substitute.For<IMenuDataProvider>();
        menuData.GetMenuSnapshotAsync(Arg.Any<Ulid>(), Arg.Any<Ulid>(), Arg.Any<Ulid?>(), Arg.Any<CancellationToken>())
            .Returns(new MenuSnapshot
            {
                Sections = [new SectionSnapshot { Id = Ulid.NewUlid(), Name = "Çorba", Items = [] }]
            });

        ITranslationCache cache = Substitute.For<ITranslationCache>();
        cache.LookupAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(ci => ci.ArgAt<IReadOnlyList<string>>(3)
                .Select(lang => new CacheLookupResult(lang, new CachedTranslation($"t-{lang}", TranslationProviderTier.Primary, 1f, "Çorba"), CacheSource.L1Garnet))
                .ToList());

        ITranslationRouter router = Substitute.For<ITranslationRouter>();
        IServiceScopeFactory scopeFactory = Substitute.For<IServiceScopeFactory>();
        IHubContext<TranslationHub> hub = Substitute.For<IHubContext<TranslationHub>>();
        IHubClients clients = Substitute.For<IHubClients>();
        clients.Group(Arg.Any<string>()).Returns(Substitute.For<IClientProxy>());
        hub.Clients.Returns(clients);
        TranslationNotifier notifier = new(hub);

        IPublishEndpoint publisher = Substitute.For<IPublishEndpoint>();
        IBus bus = Substitute.For<IBus>();
        List<MenuTranslationStartedEvent> startedEvents = [];
        bus.Publish(Arg.Do<MenuTranslationStartedEvent>(e => startedEvents.Add(e)), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        ITranslationLanguagePolicySource policySource = Substitute.For<ITranslationLanguagePolicySource>();
        policySource.GetAsync(Arg.Any<Ulid>(), Arg.Any<CancellationToken>())
            .Returns(new TranslationLanguagePolicy(Allowed: null, MaxLanguages: 1));

        TranslationPipeline pipeline = new(db, cache, router, scopeFactory, NullLogger<TranslationPipeline>.Instance);
        StartTranslationConsumer consumer = new(
            pipeline, db, publisher, notifier, menuData, cache, policySource,
            NullLogger<StartTranslationConsumer>.Instance, bus);

        // 1. All-languages run with MaxLanguages = 1 must plan ONLY ["en"] (not en, de, fr).
        ConsumeContext<StartTranslationCommand> allCtx = Substitute.For<ConsumeContext<StartTranslationCommand>>();
        allCtx.Message.Returns(new StartTranslationCommand
        {
            MenuId = Ulid.NewUlid(),
            OwnerId = Ulid.NewUlid(),
            SourceLanguageCode = "tr",
            VenueType = "Restaurant",
            CuisineType = "Turkish",
            TriggeredAt = DateTimeOffset.UtcNow
        });
        await consumer.Consume(allCtx);
        startedEvents.Should().ContainSingle();
        startedEvents[0].TargetLanguageCodes.Should().Equal("en");

        // 2. Single-language run for "fr" (beyond cap of 1) must plan ZERO languages and emit NO StartedEvent.
        startedEvents.Clear();
        ConsumeContext<StartTranslationCommand> singleCtx = Substitute.For<ConsumeContext<StartTranslationCommand>>();
        singleCtx.Message.Returns(new StartTranslationCommand
        {
            MenuId = Ulid.NewUlid(),
            OwnerId = Ulid.NewUlid(),
            SourceLanguageCode = "tr",
            TargetLanguageCode = "fr",
            VenueType = "Restaurant",
            CuisineType = "Turkish",
            TriggeredAt = DateTimeOffset.UtcNow
        });
        await consumer.Consume(singleCtx);
        startedEvents.Should().BeEmpty();
    }

    [Fact]
    public async Task IdentityLanguagePolicy_404Response_FailsClosed_AndDoesNotCache()
    {
        IDatabase redis = Substitute.For<IDatabase>();
        redis.StringGetAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>()).Returns(RedisValue.Null);
        IConnectionMultiplexer garnet = Substitute.For<IConnectionMultiplexer>();
        garnet.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(redis);

        using HttpClient http = new(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)))
        {
            BaseAddress = new Uri("http://identity.local")
        };

        IdentityTranslationLanguagePolicySource source = new(http, garnet, NullLogger<IdentityTranslationLanguagePolicySource>.Instance);
        TranslationLanguagePolicy policy = await source.GetAsync(Ulid.NewUlid(), CancellationToken.None);

        policy.Should().Be(TranslationLanguagePolicy.DenyAll);
        policy.Permits("en").Should().BeFalse();
        policy.FilterTargetLanguages(["en", "de"], "en").Should().BeEmpty();
        await redis.DidNotReceive().StringSetAsync(
            Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<bool>(), Arg.Any<When>(), Arg.Any<CommandFlags>());
    }

    [Fact]
    public async Task MenuPublishedConsumer_DeletesDebounceKey_WhenSchedulePublishFails()
    {
        IDatabase redis = Substitute.For<IDatabase>();
        redis.StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<TimeSpan>(), When.NotExists)
            .Returns(true);
        redis.KeyDeleteAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>()).Returns(true);

        IConnectionMultiplexer garnet = Substitute.For<IConnectionMultiplexer>();
        garnet.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(redis);

        MenuPublishedConsumer consumer = new(garnet, Substitute.For<IPublishEndpoint>(), NullLogger<MenuPublishedConsumer>.Instance);
        Ulid menuId = Ulid.NewUlid();

        ConsumeContext<MenuPublishedEvent> ctx = Substitute.For<ConsumeContext<MenuPublishedEvent>>();
        ctx.Message.Returns(new MenuPublishedEvent
        {
            MenuId = menuId,
            OwnerId = Ulid.NewUlid(),
            SourceLanguageCode = "en",
            VenueType = "Restaurant",
            CuisineType = "Italian",
            PublishedAt = DateTimeOffset.UtcNow
        });
        // SchedulePublish looks up MessageSchedulerContext payload; throwing simulates RabbitMQ publish failure.
        ctx.TryGetPayload(out MessageSchedulerContext? _).Returns(_ => throw new InvalidOperationException("RabbitMQ down"));

        await FluentActions.Invoking(() => consumer.Consume(ctx))
            .Should().ThrowAsync<InvalidOperationException>();

        await redis.Received(1).KeyDeleteAsync(
            Arg.Is<RedisKey>(k => k.ToString() == $"neaslator:debounce:{menuId}"),
            Arg.Any<CommandFlags>());
    }

    [Fact]
    public async Task QualityUpgradeJob_RepublishesMenuTranslationCompleted_OnRouterUpgradeAndCacheHit()
    {
        DbContextOptions<NeaslatorDbContext> dbOpts = new DbContextOptionsBuilder<NeaslatorDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using NeaslatorDbContext db = new(dbOpts);

        string norm = TextNormalizer.Normalize("Bruschetta");
        long hash = TranslationHasher.ComputeHash(norm);
        Ulid menuId = Ulid.NewUlid();
        Ulid ownerId = Ulid.NewUlid();
        Ulid tenantId = Ulid.NewUlid();
        Ulid secId = Ulid.NewUlid();
        Ulid itemId = Ulid.NewUlid();

        db.TranslationMemory.Add(new TranslationMemoryEntry
        {
            SourceHash = hash,
            NormalizedSourceText = norm,
            SourceLanguageCode = "en",
            TargetLanguageCode = "fr",
            TranslatedText = "old-fr",
            ProviderTier = TranslationProviderTier.Secondary,
            ProviderName = "openai",
            ConfidenceScore = 0.7f,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });

        MenuSnapshot snap = new()
        {
            SourceLanguageCode = "en",
            CompletedLanguages = ["fr"],
            Sections = [new SectionSnapshot { Id = secId, Name = "Starters", Items = [new ItemSnapshot { Id = itemId, Name = "Bruschetta" }] }]
        };
        db.MenuPublishSnapshots.Add(new MenuPublishSnapshot
        {
            MenuId = menuId,
            OwnerId = ownerId,
            TenantId = tenantId,
            SnapshotJson = JsonSerializer.Serialize(snap),
            PublishedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        ITranslationRouter router = Substitute.For<ITranslationRouter>();
        router.TranslateAsync(Arg.Any<TranslationBatchRequest>(), Arg.Any<CancellationToken>())
            .Returns(new TranslationBatchResult
            {
                IsSuccess = true,
                Translations = [new TranslatedUnit { SourceHash = hash, TranslatedName = "Bruschetta Premium" }],
                TokenUsage = new TokenUsage(10, 10, 0),
                ProviderName = "gemini",
                ProviderTier = TranslationProviderTier.Primary
            });

        ITranslationCache cache = Substitute.For<ITranslationCache>();
        IPublishEndpoint publishEndpoint = Substitute.For<IPublishEndpoint>();
        List<MenuTranslationCompletedEvent> published = [];
        publishEndpoint.Publish(Arg.Do<MenuTranslationCompletedEvent>(e => published.Add(e)), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        IServiceProvider sp = Substitute.For<IServiceProvider>();
        sp.GetService(typeof(NeaslatorDbContext)).Returns(db);
        sp.GetService(typeof(ITranslationRouter)).Returns(router);
        sp.GetService(typeof(ITranslationCache)).Returns(cache);
        sp.GetService(typeof(IPublishEndpoint)).Returns(publishEndpoint);

        IServiceScope scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(sp);
        IServiceScopeFactory scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(scope);

        QualityUpgradeJob job = new(scopeFactory, NullLogger<QualityUpgradeJob>.Instance);
        await job.UpgradeDegradedEntries(CancellationToken.None);

        published.Should().ContainSingle(e => e.MenuId == menuId && e.OwnerId == ownerId);
        published[0].TranslatedMenus.Should().ContainSingle(m => m.LanguageCode == "fr");
        published[0].TranslatedMenus[0].Sections[0].Items[0].TranslatedName.Should().Be("Bruschetta Premium");

        // Now verify cache-hit path also republishes without calling router!
        published.Clear();
        router.ClearReceivedCalls();
        cache.LookupAsync(hash, norm, "en", Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns([new CacheLookupResult("fr", new CachedTranslation("Bruschetta Cached Primary", TranslationProviderTier.Primary, 0.99f, norm), CacheSource.L1Garnet)]);

        await job.UpgradeDegradedEntries(CancellationToken.None);

        await router.DidNotReceive().TranslateAsync(Arg.Any<TranslationBatchRequest>(), Arg.Any<CancellationToken>());
        published.Should().ContainSingle(e => e.MenuId == menuId);
        published[0].TranslatedMenus[0].Sections[0].Items[0].TranslatedName.Should().Be("Bruschetta Cached Primary");
    }

    [Fact]
    public async Task VenueDeletedAndOrgDeactivatedConsumers_PurgeTenantScopedSnapshotsIdempotently()
    {
        DbContextOptions<NeaslatorDbContext> dbOpts = new DbContextOptionsBuilder<NeaslatorDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using NeaslatorDbContext db = new(dbOpts);

        Ulid orgA = Ulid.NewUlid();
        Ulid orgB = Ulid.NewUlid();
        Ulid venueA1 = Ulid.NewUlid();
        Ulid venueA2 = Ulid.NewUlid();
        Ulid venueB1 = Ulid.NewUlid();

        db.MenuPublishSnapshots.AddRange(
            new MenuPublishSnapshot { MenuId = Ulid.NewUlid(), OwnerId = venueA1, TenantId = orgA, SnapshotJson = "{}", PublishedAt = DateTimeOffset.UtcNow },
            new MenuPublishSnapshot { MenuId = Ulid.NewUlid(), OwnerId = venueA2, TenantId = orgA, SnapshotJson = "{}", PublishedAt = DateTimeOffset.UtcNow },
            new MenuPublishSnapshot { MenuId = Ulid.NewUlid(), OwnerId = venueB1, TenantId = orgB, SnapshotJson = "{}", PublishedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();

        IDatabase redis = Substitute.For<IDatabase>();
        IConnectionMultiplexer garnet = Substitute.For<IConnectionMultiplexer>();
        garnet.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(redis);

        VenueDeletedConsumer venueConsumer = new(db, NullLogger<VenueDeletedConsumer>.Instance, garnet);
        ConsumeContext<VenueDeleted> venueCtx = Substitute.For<ConsumeContext<VenueDeleted>>();
        venueCtx.Message.Returns(new VenueDeleted
        {
            CorrelationId = Guid.NewGuid(),
            VenueId = venueA1,
            OrgId = orgA,
            DeletedBy = Ulid.NewUlid(),
            Timestamp = DateTime.UtcNow
        });

        await venueConsumer.Consume(venueCtx);
        // Idempotent second delivery:
        await venueConsumer.Consume(venueCtx);

        (await db.MenuPublishSnapshots.Select(s => s.OwnerId).ToListAsync())
            .Should().BeEquivalentTo([venueA2, venueB1]);

        ITranslationLanguagePolicySource policies = Substitute.For<ITranslationLanguagePolicySource>();
        OrgDeactivatedConsumer orgConsumer = new(db, policies, NullLogger<OrgDeactivatedConsumer>.Instance, garnet);
        ConsumeContext<OrgDeactivated> orgCtx = Substitute.For<ConsumeContext<OrgDeactivated>>();
        orgCtx.Message.Returns(new OrgDeactivated
        {
            CorrelationId = Guid.NewGuid(),
            OrgId = orgA,
            DeactivatedBy = Ulid.NewUlid(),
            MemberCount = 2,
            PendingInvitesRevoked = 0,
            Timestamp = DateTime.UtcNow
        });

        await orgConsumer.Consume(orgCtx);
        await orgConsumer.Consume(orgCtx);

        (await db.MenuPublishSnapshots.Select(s => s.OwnerId).ToListAsync())
            .Should().Equal(venueB1);
        await policies.Received(2).ForgetOrganisationAsync(orgA, Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Program_ExemptsStartTranslationEndpoint_FromAmbientEfInboxTransaction()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "Neaslator")))
            dir = dir.Parent;
        dir.Should().NotBeNull();

        string registration = File.ReadAllText(Path.Combine(dir!.FullName, "src", "Neaslator", "ServiceDefaults", "NeaslatorServiceRegistration.cs"));
        registration.Should().Contain("StartTranslation");
        registration.Should().Contain("if (!isStartTranslation)");
        registration.Should().Contain("AddConsumer<VenueDeletedConsumer>()");
        registration.Should().Contain("AddConsumer<OrgDeactivatedConsumer>()");
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
