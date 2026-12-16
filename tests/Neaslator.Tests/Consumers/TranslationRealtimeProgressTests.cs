using System.Collections.Concurrent;
using FluentAssertions;
using MassTransit;
using MassTransit.Testing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Neaslator.Domain.Entities;
using Neaslator.Domain.Enums;
using Neaslator.Features.TranslateMenu;
using Neaslator.Infrastructure.Cache;
using Neaslator.Infrastructure.Diff;
using Neaslator.Infrastructure.LanguagePolicy;
using Neaslator.Infrastructure.MenuData;
using Neaslator.Infrastructure.Notifications;
using Neaslator.Infrastructure.Providers;
using Neaslator.Persistence;
using NSubstitute;

namespace Neaslator.Tests.Consumers;

public sealed class TranslationRealtimeProgressTests
{
    [Fact]
    public async Task Pipeline_ReportsPerLanguageProgress_ForMixedSuccessAndFailure_AndSurvivesThrowingCallback()
    {
        string dbName = $"progress-pipeline-{Guid.NewGuid():N}";
        ITranslationCache cache = Substitute.For<ITranslationCache>();
        cache.LookupAsync(
                Arg.Any<long>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<IReadOnlyList<string>>(),
                Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                IReadOnlyList<string> targets = ci.ArgAt<IReadOnlyList<string>>(3);
                return (IReadOnlyList<CacheLookupResult>)targets
                    .Select(t => new CacheLookupResult(t, null, CacheSource.Miss))
                    .ToList();
            });

        ITranslationRouter router = Substitute.For<ITranslationRouter>();
        router.TranslateAsync(Arg.Any<TranslationBatchRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                TranslationBatchRequest req = ci.Arg<TranslationBatchRequest>();
                if (req.TargetLanguageCode == "fr")
                {
                    return Task.FromResult(new TranslationBatchResult
                    {
                        IsSuccess = false,
                        ErrorCode = "rate_limited",
                        ErrorMessage = "429",
                        ProviderName = "gemini",
                        ProviderTier = TranslationProviderTier.Primary,
                        TokenUsage = new TokenUsage(10, 10, 0),
                        Translations = [],
                    });
                }

                return Task.FromResult(new TranslationBatchResult
                {
                    IsSuccess = true,
                    ProviderName = "gemini",
                    ProviderTier = TranslationProviderTier.Primary,
                    TokenUsage = new TokenUsage(10, 10, 0),
                    Translations = req.Items.Select(i => new TranslatedUnit
                    {
                        SourceHash = i.SourceHash,
                        TranslatedName = $"{req.TargetLanguageCode}:{i.Name}",
                        ConfidenceScore = 0.99f,
                    }).ToList(),
                });
            });

        await using ServiceProvider sp = new ServiceCollection()
            .AddLogging()
            .AddDbContext<NeaslatorDbContext>(o => o.UseInMemoryDatabase(dbName))
            .AddSingleton(cache)
            .AddSingleton(router)
            .BuildServiceProvider();

        using (IServiceScope seedScope = sp.CreateScope())
        {
            NeaslatorDbContext db = seedScope.ServiceProvider.GetRequiredService<NeaslatorDbContext>();
            db.SupportedLanguages.AddRange(
                new SupportedLanguage { Code = "de", EnglishName = "German", NativeName = "Deutsch", IsActive = true, SortOrder = 1 },
                new SupportedLanguage { Code = "fr", EnglishName = "French", NativeName = "Français", IsActive = true, SortOrder = 2 });
            await db.SaveChangesAsync();
        }

        MenuSnapshot snapshot = new()
        {
            Name = "Menu",
            Sections =
            [
                new SectionSnapshot
                {
                    Id = Ulid.NewUlid(),
                    Name = "Starters",
                    Items = [new ItemSnapshot { Id = Ulid.NewUlid(), Name = "Soup" }]
                }
            ]
        };

        ConcurrentBag<(string Lang, bool Ok, int Total, int Completed, int Failed)> ticks = [];
        int callbackCount = 0;

        using IServiceScope execScope = sp.CreateScope();
        TranslationPipeline pipeline = new(
            execScope.ServiceProvider.GetRequiredService<NeaslatorDbContext>(),
            cache,
            router,
            sp.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<TranslationPipeline>.Instance);

        TranslationPipelineResult result = await pipeline.ExecuteAsync(
            snapshot,
            previousSnapshot: null,
            sourceLanguageCode: "tr",
            venueType: "Restaurant",
            cuisineType: "Turkish",
            cancellationToken: CancellationToken.None,
            onLanguageCompleted: (langResult, total, completed, failed, _) =>
            {
                ticks.Add((langResult.TargetLanguageCode, langResult.IsSuccess, total, completed, failed));
                if (Interlocked.Increment(ref callbackCount) == 1)
                    throw new InvalidOperationException("Simulated SignalR blip");
                return Task.CompletedTask;
            });

        result.TotalLanguages.Should().Be(2);
        result.CompletedLanguages.Should().Be(1);
        result.FailedLanguages.Should().Be(1);
        ticks.Should().HaveCount(2);
        ticks.Should().Contain(t => t.Lang == "de" && t.Ok && t.Total == 2);
        ticks.Should().Contain(t => t.Lang == "fr" && !t.Ok && t.Total == 2);
    }

    [Fact]
    public async Task StartTranslationConsumer_BroadcastsStartedTargets_PerLanguageProgress_AndCompleted()
    {
        string dbName = $"progress-consumer-{Guid.NewGuid():N}";
        Ulid menuId = Ulid.NewUlid();
        Ulid ownerId = Ulid.NewUlid();

        IMenuDataProvider menuData = Substitute.For<IMenuDataProvider>();
        ITranslationCache cache = Substitute.For<ITranslationCache>();
        ITranslationRouter router = Substitute.For<ITranslationRouter>();
        IClientProxy proxy = Substitute.For<IClientProxy>();
        IHubClients clients = Substitute.For<IHubClients>();
        IHubContext<TranslationHub> hub = Substitute.For<IHubContext<TranslationHub>>();
        hub.Clients.Returns(clients);
        clients.Group(Arg.Any<string>()).Returns(proxy);

        ConcurrentQueue<TranslationStatusNotification> sent = new();
        proxy.SendCoreAsync("TranslationStatus", Arg.Any<object?[]>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                object?[] args = ci.ArgAt<object?[]>(1);
                if (args.Length > 0 && args[0] is TranslationStatusNotification n)
                    sent.Enqueue(n);
                return Task.CompletedTask;
            });

        MenuSnapshot snapshot = new()
        {
            Name = "Ana Menü",
            Sections =
            [
                new SectionSnapshot
                {
                    Id = Ulid.NewUlid(),
                    Name = "Kahvaltı",
                    Items = [new ItemSnapshot { Id = Ulid.NewUlid(), Name = "Menemen" }]
                }
            ]
        };

        menuData.GetMenuSnapshotAsync(menuId, ownerId, Arg.Any<Ulid?>(), Arg.Any<CancellationToken>())
            .Returns(snapshot);

        cache.LookupAsync(
                Arg.Any<long>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<IReadOnlyList<string>>(),
                Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                string text = ci.ArgAt<string>(1);
                IReadOnlyList<string> langs = ci.ArgAt<IReadOnlyList<string>>(3);
                return (IReadOnlyList<CacheLookupResult>)langs
                    .Select(lang => new CacheLookupResult(
                        lang,
                        new CachedTranslation($"{lang}:{text}", TranslationProviderTier.Primary, 1f, text),
                        CacheSource.L1Garnet))
                    .ToList();
            });

        await using ServiceProvider provider = new ServiceCollection()
            .AddLogging()
            .AddDbContext<NeaslatorDbContext>(o => o.UseInMemoryDatabase(dbName))
            .AddSingleton(menuData)
            .AddSingleton(cache)
            .AddSingleton(router)
            .AddSingleton(hub)
            .AddScoped<TranslationNotifier>()
            .AddScoped<TranslationPipeline>()
            .AddSingleton<ITranslationLanguagePolicySource>(Neaslator.Tests.Shared.FixedLanguagePolicy.Unrestricted)
            .AddMassTransitTestHarness(x =>
            {
                x.AddConsumer<StartTranslationConsumer>();
                x.UsingInMemory((ctx, cfg) => cfg.ConfigureEndpoints(ctx));
            })
            .BuildServiceProvider(true);

        using (IServiceScope seedScope = provider.CreateScope())
        {
            NeaslatorDbContext db = seedScope.ServiceProvider.GetRequiredService<NeaslatorDbContext>();
            db.SupportedLanguages.AddRange(
                new SupportedLanguage { Code = "en", EnglishName = "English", NativeName = "English", IsActive = true, SortOrder = 1 },
                new SupportedLanguage { Code = "de", EnglishName = "German", NativeName = "Deutsch", IsActive = true, SortOrder = 2 });
            await db.SaveChangesAsync();
        }

        ITestHarness harness = provider.GetRequiredService<ITestHarness>();
        await harness.Start();
        try
        {
            await harness.Bus.Publish(new StartTranslationCommand
            {
                MenuId = menuId,
                OwnerId = ownerId,
                SourceLanguageCode = "tr",
                VenueType = "Restaurant",
                CuisineType = "Turkish",
                TriggeredAt = DateTimeOffset.UtcNow,
            });

            (await harness.Consumed.Any<StartTranslationCommand>()).Should().BeTrue();
        }
        finally
        {
            await harness.Stop();
        }

        TranslationStatusNotification[] notifications = sent.ToArray();
        notifications.Should().Contain(n =>
            n.Type == TranslationNotificationType.Started
            && n.TargetLanguageCodes != null
            && n.TargetLanguageCodes.Contains("en")
            && n.TargetLanguageCodes.Contains("de"));

        notifications.Should().Contain(n =>
            n.Type == TranslationNotificationType.Progress
            && n.LanguageCode == "en"
            && n.LanguageSucceeded == true);

        notifications.Should().Contain(n =>
            n.Type == TranslationNotificationType.Progress
            && n.LanguageCode == "de"
            && n.LanguageSucceeded == true);

        notifications.Should().Contain(n =>
            n.Type == TranslationNotificationType.Completed
            && n.TotalLanguages == 2
            && n.CompletedLanguages == 2
            && n.FailedLanguages == 0);
    }
}
