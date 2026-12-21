using System.Collections.Concurrent;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using MassTransit;
using Neavents.Messaging.Contracts.Translation;
using Neaslator.Domain.Entities;
using Neaslator.Domain.Enums;
using Neaslator.Features.Admin;
using Neaslator.Features.RetryFailedTranslations;
using Neaslator.Features.TranslateMenu;
using Neaslator.Infrastructure.Cache;
using Neaslator.Infrastructure.Diff;
using Neaslator.Infrastructure.LanguagePolicy;
using Neaslator.Infrastructure.MenuData;
using Neaslator.Infrastructure.Messaging;
using Neaslator.Infrastructure.Notifications;
using Neaslator.Infrastructure.Providers;
using Neaslator.Persistence;
using Neaslator.Tests.Shared;
using NSubstitute;
using Polly;

namespace Neaslator.Tests.Hardening.Pillar3;

[Collection(SharedInfraCollection.Name)]
[Trait("Category", "Integration")]
public sealed class RabbitMqOutboxAndInboxTests(SharedInfraFixture infra)
{
    private static readonly SemaphoreSlim _busLock = new(1, 1);
    private static SharedOutboxBus? _sharedBus;

    private sealed class SharedOutboxBus
    {
        public required ServiceProvider Services { get; init; }
        public required CapturingMenuProvider Menus { get; init; }
        public required ConcurrentBag<string> Logs { get; init; }
    }

    private sealed class CapturingMenuProvider : IMenuDataProvider
    {
        public ConcurrentDictionary<Ulid, MenuSnapshot> Snapshots { get; } = new();
        public ConcurrentDictionary<Ulid, int> FetchCounts { get; } = new();

        public Task<MenuSnapshot?> GetMenuSnapshotAsync(Ulid menuId, Ulid ownerId, Ulid? tenantId, CancellationToken ct)
        {
            FetchCounts.AddOrUpdate(menuId, 1, (_, c) => c + 1);
            return Task.FromResult(Snapshots.TryGetValue(menuId, out MenuSnapshot? snap) ? snap : null);
        }
    }

    private sealed class CountingEchoProvider : ITranslationProvider
    {
        public string ProviderName => "deepseek";
        public TranslationProviderTier Tier => TranslationProviderTier.Primary;
        public bool SupportsPrefixCaching => true;
        public int MaxBatchSize => 20;
        public int MaxConcurrentRequests => 20;

        public Task<TranslationBatchResult> TranslateBatchAsync(TranslationBatchRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new TranslationBatchResult
            {
                IsSuccess = true,
                Translations = request.Items.Select(i => new TranslatedUnit
                {
                    SourceHash = i.SourceHash,
                    TranslatedName = $"[{request.TargetLanguageCode}] {i.Name}"
                }).ToList(),
                TokenUsage = new TokenUsage(10, 5, 0),
                ProviderName = ProviderName,
                ProviderTier = Tier
            });

        public Task<bool> IsHealthyAsync(CancellationToken cancellationToken) => Task.FromResult(true);
    }

    private sealed class CompletedEventCollector : IConsumer<MenuTranslationCompletedEvent>
    {
        public static readonly ConcurrentBag<MenuTranslationCompletedEvent> Events = [];

        public Task Consume(ConsumeContext<MenuTranslationCompletedEvent> context)
        {
            Events.Add(context.Message);
            return Task.CompletedTask;
        }
    }

    private sealed class CapturingLoggerProvider(ConcurrentBag<string> logs) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new CategoryLogger(categoryName, logs);
        public void Dispose() { }

        private sealed class CategoryLogger(string category, ConcurrentBag<string> logs) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel))
                    logs.Add($"[{logLevel}] {category}: {formatter(state, exception)} {exception}");
            }
        }
    }

    private async Task<SharedOutboxBus> GetOrStartBusAsync()
    {
        if (_sharedBus is not null)
            return _sharedBus;

        await _busLock.WaitAsync();
        try
        {
            if (_sharedBus is not null)
                return _sharedBus;

            CapturingMenuProvider menuProvider = new();
            CountingEchoProvider llm = new();
            ConcurrentBag<string> logs = [];

            ServiceCollection services = new();
            services.AddLogging(b =>
            {
                b.SetMinimumLevel(LogLevel.Warning);
                b.AddProvider(new CapturingLoggerProvider(logs));
            });
            services.AddDbContext<NeaslatorDbContext>(o =>
                o.UseNpgsql(infra.PostgresConnectionString).AddInterceptors(new InboxLockReadInterceptor()));
            services.AddSingleton(infra.Garnet);
            services.AddScoped<TranslationCache>();
            services.AddScoped<ITranslationCache>(sp => sp.GetRequiredService<TranslationCache>());
            services.AddSingleton<IMenuDataProvider>(menuProvider);
            services.AddSingleton<ITranslationProvider>(llm);
            services.AddScoped<ITranslationRouter>(sp => new TranslationRouter(
                [new ProviderRegistration { Provider = llm, Pipeline = ResiliencePipeline<TranslationBatchResult>.Empty }],
                sp.GetRequiredService<ILogger<TranslationRouter>>()));
            services.AddScoped<TranslationPipeline>();
            services.AddSingleton<ITranslationLanguagePolicySource>(FixedLanguagePolicy.Unrestricted);

            IHubContext<TranslationHub> hub = Substitute.For<IHubContext<TranslationHub>>();
            IHubClients clients = Substitute.For<IHubClients>();
            hub.Clients.Returns(clients);
            clients.Group(Arg.Any<string>()).Returns(Substitute.For<IClientProxy>());
            services.AddSingleton(hub);
            services.AddScoped<TranslationNotifier>();

            services.AddMassTransit(cfg =>
            {
                cfg.AddConsumer<MenuPublishedConsumer>().Endpoint(e => e.Name = "p3-neaslator-menu-published");
                cfg.AddConsumer<MenuTranslationRequestedConsumer>().Endpoint(e => e.Name = "p3-neaslator-translation-requested");
                cfg.AddConsumer<StartTranslationConsumer>().Endpoint(e => e.Name = "p3-neaslator-start-translation");
                cfg.AddConsumer<CompletedEventCollector>().Endpoint(e => e.Name = "p3-neaslator-completed-collector");

                cfg.AddEntityFrameworkOutbox<NeaslatorDbContext>(o =>
                {
                    o.UsePostgres();
                    o.UseBusOutbox();
                    o.QueryDelay = TimeSpan.FromMilliseconds(100);
                });

                cfg.AddConfigureEndpointsCallback((ctx, _, ep) =>
                {
                    ep.UseEntityFrameworkOutbox<NeaslatorDbContext>(ctx);
                });

                cfg.UsingRabbitMq((ctx, rabbit) =>
                {
                    rabbit.Host(infra.RabbitMqHost, infra.RabbitMqPort, "/", h =>
                    {
                        h.Username("guest");
                        h.Password("guest");
                        h.PublisherConfirmation = true;
                    });
                    rabbit.UseDelayedMessageScheduler();
                    rabbit.ConfigureEndpoints(ctx);
                });
            });

            ServiceProvider sp = services.BuildServiceProvider(true);
            foreach (IHostedService hs in sp.GetServices<IHostedService>())
                await hs.StartAsync(CancellationToken.None);

            IBusControl busControl = sp.GetRequiredService<IBusControl>();
            bool busReady = await SharedInfraFixture.WaitUntilAsync(
                () => busControl.CheckHealth().Status == BusHealthStatus.Healthy,
                TimeSpan.FromSeconds(10));
            busReady.Should().BeTrue();

            _sharedBus = new SharedOutboxBus
            {
                Services = sp,
                Menus = menuProvider,
                Logs = logs
            };
            return _sharedBus;
        }
        finally
        {
            _busLock.Release();
        }
    }

    [Fact]
    public async Task InboxDeduplication_DuplicateMessageIdDeliveredTwice_ExecutesConsumerOnce()
    {
        SharedOutboxBus busHost = await GetOrStartBusAsync();

        Ulid menuId = Ulid.NewUlid();
        Ulid ownerId = Ulid.NewUlid();
        Ulid tenantId = Ulid.NewUlid();
        busHost.Menus.Snapshots[menuId] = new MenuSnapshot
        {
            Name = $"Dedup-{Ulid.NewUlid()}",
            Sections = [new SectionSnapshot { Id = Ulid.NewUlid(), Name = $"Sec-{Ulid.NewUlid()}", Items = [new ItemSnapshot { Id = Ulid.NewUlid(), Name = $"Item-{Ulid.NewUlid()}" }] }]
        };

        Guid messageId = Guid.NewGuid();
        StartTranslationCommand cmd = new()
        {
            MenuId = menuId,
            OwnerId = ownerId,
            TenantId = tenantId,
            SourceLanguageCode = "tr",
            VenueType = "Restaurant",
            CuisineType = "Turkish",
            TriggeredAt = DateTimeOffset.UtcNow
        };

        IBus bus = busHost.Services.GetRequiredService<IBus>();
        await bus.Publish(cmd, ctx => ctx.MessageId = messageId);
        await bus.Publish(cmd, ctx => ctx.MessageId = messageId);

        bool completed = await SharedInfraFixture.WaitUntilAsync(
            () => CompletedEventCollector.Events.Any(e => e.MenuId == menuId),
            TimeSpan.FromSeconds(20));

        completed.Should().BeTrue($"FetchCount={busHost.Menus.FetchCounts.GetValueOrDefault(menuId)} Warnings: {string.Join(" | ", busHost.Logs)}");
        busHost.Menus.FetchCounts.GetValueOrDefault(menuId).Should().Be(1,
            "MassTransit EF Inbox + InboxLockReadInterceptor must deduplicate identical MessageId");
    }

    [Fact]
    public async Task RetryEndpoint_AndAdminDlqRetry_FlushOutboxAndDeliverToRabbitMq()
    {
        SharedOutboxBus busHost = await GetOrStartBusAsync();

        Ulid menuUserRetry = Ulid.NewUlid();
        Ulid menuAdminRetry = Ulid.NewUlid();
        Ulid ownerId = Ulid.NewUlid();
        Ulid tenantId = Ulid.NewUlid();

        busHost.Menus.Snapshots[menuUserRetry] = new MenuSnapshot
        {
            Name = $"UserRetry-{Ulid.NewUlid()}",
            Sections = []
        };
        busHost.Menus.Snapshots[menuAdminRetry] = new MenuSnapshot
        {
            Name = $"AdminRetry-{Ulid.NewUlid()}",
            Sections = []
        };

        await using (NeaslatorDbContext seedDb = infra.CreateDbContext())
        {
            seedDb.MenuPublishSnapshots.AddRange(
                new MenuPublishSnapshot { MenuId = menuUserRetry, OwnerId = ownerId, TenantId = tenantId, SnapshotJson = "{\"Sections\":[]}", PublishedAt = DateTimeOffset.UtcNow },
                new MenuPublishSnapshot { MenuId = menuAdminRetry, OwnerId = ownerId, TenantId = tenantId, SnapshotJson = "{\"Sections\":[]}", PublishedAt = DateTimeOffset.UtcNow });
            await seedDb.SaveChangesAsync();
        }

        await using (AsyncServiceScope scope = busHost.Services.CreateAsyncScope())
        {
            NeaslatorDbContext db = scope.ServiceProvider.GetRequiredService<NeaslatorDbContext>();
            IPublishEndpoint pub = scope.ServiceProvider.GetRequiredService<IPublishEndpoint>();
            FakeTimeProvider clock = new(DateTimeOffset.UtcNow);

            IResult r1 = await RetryEndpoint.HandleAsync(
                menuUserRetry.ToString(),
                new RetryTranslationRequest("en", "Cafe", "Coffee"),
                new GatewayCaller(tenantId, false, false, OrgRole: GatewayCaller.OwnerRole,
                    Entitlements: new HashSet<string>(StringComparer.Ordinal) { GatewayCaller.QrSmartMenuFeature }),
                db, pub, CancellationToken.None, clock);

            IResult r2 = await NeaslatorAdminEndpoints.RetryDlqMenuAsync(
                menuAdminRetry.ToString(),
                new GatewayCaller(null, true, false),
                db, pub, clock, CancellationToken.None);

            r1.Should().NotBeNull();
            r2.Should().NotBeNull();
        }

        bool bothArrived = await SharedInfraFixture.WaitUntilAsync(
            () => CompletedEventCollector.Events.Any(e => e.MenuId == menuUserRetry)
               && CompletedEventCollector.Events.Any(e => e.MenuId == menuAdminRetry),
            TimeSpan.FromSeconds(25));

        bothArrived.Should().BeTrue($"both RetryEndpoint and AdminDlqRetry must flush the EF outbox. Warnings: {string.Join(" | ", busHost.Logs)}");
    }

    [Fact]
    public async Task MenuTranslationRequested_FlowsThroughRabbitMqOutbox_ToCompletedEvent()
    {
        SharedOutboxBus busHost = await GetOrStartBusAsync();

        Ulid menuId = Ulid.NewUlid();
        Ulid ownerId = Ulid.NewUlid();
        Ulid tenantId = Ulid.NewUlid();
        busHost.Menus.Snapshots[menuId] = new MenuSnapshot
        {
            Name = $"ExplicitReq-{Ulid.NewUlid()}",
            Sections = []
        };

        IBus bus = busHost.Services.GetRequiredService<IBus>();
        await bus.Publish(new MenuTranslationRequested
        {
            MenuId = menuId,
            OwnerId = ownerId,
            TenantId = tenantId,
            SourceLanguageCode = "tr",
            TargetLanguageCode = "de",
            VenueType = "Restaurant",
            CuisineType = "Turkish",
            RequestedBy = "owner@venue.test",
            RequestedAt = DateTimeOffset.UtcNow
        });

        bool done = await SharedInfraFixture.WaitUntilAsync(
            () => CompletedEventCollector.Events.Any(e => e.MenuId == menuId),
            TimeSpan.FromSeconds(20));

        done.Should().BeTrue($"Warnings: {string.Join(" | ", busHost.Logs)}");
        MenuTranslationCompletedEvent evt = CompletedEventCollector.Events.First(e => e.MenuId == menuId);
        evt.TranslatedMenus.Should().ContainSingle(l => l.LanguageCode == "de");
    }

    [Fact]
    public async Task MenuPublished_BurstOf10Events_CoalescesDebounceInGarnet_AndSchedulesOnceOnRabbitMq()
    {
        SharedOutboxBus busHost = await GetOrStartBusAsync();

        Ulid menuId = Ulid.NewUlid();
        Ulid ownerId = Ulid.NewUlid();
        Ulid tenantId = Ulid.NewUlid();
        busHost.Menus.Snapshots[menuId] = new MenuSnapshot
        {
            Name = $"Burst-{Ulid.NewUlid()}",
            Sections = []
        };

        IBus bus = busHost.Services.GetRequiredService<IBus>();
        MenuPublishedEvent ev = new()
        {
            MenuId = menuId,
            OwnerId = ownerId,
            TenantId = tenantId,
            SourceLanguageCode = "tr",
            VenueType = "Cafe",
            CuisineType = "Bakery",
            PublishedAt = DateTimeOffset.UtcNow
        };

        await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => bus.Publish(ev)));

        bool done = await SharedInfraFixture.WaitUntilAsync(
            () => CompletedEventCollector.Events.Any(e => e.MenuId == menuId),
            TimeSpan.FromSeconds(20));

        done.Should().BeTrue($"Warnings: {string.Join(" | ", busHost.Logs)}");
        CompletedEventCollector.Events.Count(e => e.MenuId == menuId).Should().Be(1);
    }
}
