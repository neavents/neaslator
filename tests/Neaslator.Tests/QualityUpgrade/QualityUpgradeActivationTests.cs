using System.Diagnostics;
using System.Diagnostics.Metrics;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Neaslator.Domain.Entities;
using Neaslator.Domain.Enums;
using Neaslator.Features.QualityUpgrade;
using Neaslator.Infrastructure.Cache;
using Neaslator.Infrastructure.Providers;
using Neaslator.Observability;
using Neaslator.Persistence;
using NSubstitute;

namespace Neaslator.Tests.QualityUpgrade;

public sealed class QualityUpgradeActivationTests : IDisposable
{
    private readonly NeaslatorDbContext _db;
    private readonly ITranslationRouter _router = Substitute.For<ITranslationRouter>();
    private readonly ITranslationCache _cache = Substitute.For<ITranslationCache>();
    private readonly FakeClock _clock = new(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));
    private readonly QualityUpgradeTracker _tracker;
    private readonly QualityUpgradeJob _sut;

    public QualityUpgradeActivationTests()
    {
        DbContextOptions<NeaslatorDbContext> options = new DbContextOptionsBuilder<NeaslatorDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        _db = new NeaslatorDbContext(options);
        _tracker = new QualityUpgradeTracker(_clock);

        IServiceProvider sp = Substitute.For<IServiceProvider>();
        sp.GetService(typeof(NeaslatorDbContext)).Returns(_db);
        sp.GetService(typeof(ITranslationRouter)).Returns(_router);
        sp.GetService(typeof(ITranslationCache)).Returns(_cache);

        IServiceScope scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(sp);
        IServiceScopeFactory scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(scope);

        _sut = new QualityUpgradeJob(scopeFactory, Substitute.For<ILogger<QualityUpgradeJob>>(), _clock, _tracker);
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task LargeGroupOver20Entries_ChunksIntoBatchesOfAtMost20_AndUpdatesTracker()
    {
        for (int i = 0; i < 45; i++)
        {
            _db.TranslationMemory.Add(new TranslationMemoryEntry
            {
                SourceHash = 1000L + i,
                NormalizedSourceText = $"Dish {i}",
                SourceLanguageCode = "en",
                TargetLanguageCode = "fr",
                TranslatedText = $"Old {i}",
                ProviderTier = TranslationProviderTier.Degraded,
                ProviderName = "openai",
                CreatedAt = _clock.GetUtcNow(),
                UpdatedAt = _clock.GetUtcNow()
            });
        }
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        List<int> batchSizes = [];
        _router.TranslateAsync(Arg.Any<TranslationBatchRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                TranslationBatchRequest req = ci.ArgAt<TranslationBatchRequest>(0);
                batchSizes.Add(req.Items.Count);
                return new TranslationBatchResult
                {
                    IsSuccess = true,
                    Translations = req.Items.Select(x => new TranslatedUnit { SourceHash = x.SourceHash, TranslatedName = $"Up {x.SourceHash}" }).ToList(),
                    TokenUsage = new TokenUsage(10, 10, 0),
                    ProviderName = "deepseek",
                    ProviderTier = TranslationProviderTier.Primary
                };
            });

        await _sut.UpgradeDegradedEntries(CancellationToken.None);

        batchSizes.Should().Equal(20, 20, 5);
        await _cache.Received(45).StoreAsync(
            Arg.Any<long>(), Arg.Any<string>(), "en", "fr", Arg.Any<string>(),
            TranslationProviderTier.Primary, "quality_upgrade", Arg.Any<float>(), Arg.Any<CancellationToken>());

        QualityUpgradeStatus status = _tracker.Snapshot();
        status.IsRunning.Should().BeFalse();
        status.LastScanned.Should().Be(45);
        status.LastUpgraded.Should().Be(45);
        status.LastFailedGroups.Should().Be(0);
        status.LastRunAt.Should().Be(_clock.GetUtcNow());
        status.LastCompletedAt.Should().Be(_clock.GetUtcNow());
    }

    [Fact]
    public async Task RouterFallsBackToSameOrWorseTier_DoesNotFalselyPromoteToPrimary()
    {
        _db.TranslationMemory.Add(new TranslationMemoryEntry
        {
            SourceHash = 77L,
            NormalizedSourceText = "Soup",
            SourceLanguageCode = "en",
            TargetLanguageCode = "de",
            TranslatedText = "Suppe-secondary",
            ProviderTier = TranslationProviderTier.Secondary,
            ProviderName = "gemini",
            CreatedAt = _clock.GetUtcNow(),
            UpdatedAt = _clock.GetUtcNow()
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        // DeepSeek circuit was open, so router fell back to OpenAI (Degraded).
        _router.TranslateAsync(Arg.Any<TranslationBatchRequest>(), Arg.Any<CancellationToken>())
            .Returns(new TranslationBatchResult
            {
                IsSuccess = true,
                Translations = [new TranslatedUnit { SourceHash = 77L, TranslatedName = "Suppe-degraded" }],
                TokenUsage = new TokenUsage(5, 5, 0),
                ProviderName = "openai",
                ProviderTier = TranslationProviderTier.Degraded
            });

        await _sut.UpgradeDegradedEntries(CancellationToken.None);

        await _cache.DidNotReceive().StoreAsync(
            Arg.Any<long>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<TranslationProviderTier>(), Arg.Any<string>(),
            Arg.Any<float>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void QualityUpgradeTracker_MarkFailed_ClearsRunningAndRecordsError()
    {
        _tracker.MarkStarted();
        _tracker.Snapshot().IsRunning.Should().BeTrue();
        _tracker.MarkFailed("db timeout");
        QualityUpgradeStatus snap = _tracker.Snapshot();
        snap.IsRunning.Should().BeFalse();
        snap.LastError.Should().Be("db timeout");
    }

    [Fact]
    public async Task QualityUpgradeJob_EmitsActivitiesAndMetrics_AndOrdersOldestFirst()
    {
        using Activity testScope = new Activity("test-qu").Start();
        List<Activity> activities = [];
        using ActivityListener al = new()
        {
            ShouldListenTo = s => s.Name == NeaslatorActivitySources.QualityUpgradeName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a => { if (a.TraceId == testScope.TraceId) lock (activities) activities.Add(a); }
        };
        ActivitySource.AddActivityListener(al);

        System.Collections.Concurrent.ConcurrentBag<string> metricNames = [];
        using MeterListener ml = new()
        {
            InstrumentPublished = (inst, l) => { if (inst.Meter.Name == "Neaslator") l.EnableMeasurementEvents(inst); }
        };
        ml.SetMeasurementEventCallback<long>((inst, _, _, _) => metricNames.Add(inst.Name));
        ml.Start();

        _db.TranslationMemory.AddRange(
            new TranslationMemoryEntry
            {
                SourceHash = 200L,
                NormalizedSourceText = "Newer",
                SourceLanguageCode = "en",
                TargetLanguageCode = "fr",
                TranslatedText = "old",
                ProviderTier = TranslationProviderTier.Degraded,
                ProviderName = "openai",
                CreatedAt = _clock.GetUtcNow(),
                UpdatedAt = _clock.GetUtcNow().AddMinutes(10)
            },
            new TranslationMemoryEntry
            {
                SourceHash = 100L,
                NormalizedSourceText = "Older",
                SourceLanguageCode = "en",
                TargetLanguageCode = "fr",
                TranslatedText = "old",
                ProviderTier = TranslationProviderTier.Degraded,
                ProviderName = "openai",
                CreatedAt = _clock.GetUtcNow(),
                UpdatedAt = _clock.GetUtcNow()
            });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        List<long> sentOrder = [];
        _router.TranslateAsync(Arg.Any<TranslationBatchRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                TranslationBatchRequest req = ci.ArgAt<TranslationBatchRequest>(0);
                sentOrder.AddRange(req.Items.Select(i => i.SourceHash));
                return new TranslationBatchResult
                {
                    IsSuccess = true,
                    Translations = req.Items.Select(x => new TranslatedUnit { SourceHash = x.SourceHash, TranslatedName = $"Up {x.SourceHash}" }).ToList(),
                    TokenUsage = new TokenUsage(12, 6, 0),
                    ProviderName = "deepseek",
                    ProviderTier = TranslationProviderTier.Primary
                };
            });

        await _sut.UpgradeDegradedEntries(CancellationToken.None);

        sentOrder.Should().Equal(100L, 200L);
        Activity runAct = activities.Single(a => a.OperationName == "QualityUpgradeJob.Run");
        runAct.GetTagItem("neaslator.quality.scanned").Should().Be(2);
        runAct.GetTagItem("neaslator.quality.upgraded").Should().Be(2);
        runAct.GetTagItem("neaslator.quality.failed_groups").Should().Be(0);
        runAct.GetTagItem("neaslator.quality.language_groups").Should().Be(1);
        runAct.GetTagItem("neaslator.quality.total_entries").Should().Be(2);
        runAct.Events.Select(e => e.Name).Should().Contain(["quality_upgrade_started", "quality_upgrade_completed"]);

        Activity grpAct = activities.Single(a => a.OperationName == "QualityUpgrade.LanguageGroup");
        grpAct.GetTagItem("neaslator.quality.source_language").Should().Be("en");
        grpAct.GetTagItem("neaslator.quality.target_language").Should().Be("fr");
        grpAct.GetTagItem("neaslator.quality.group_size").Should().Be(2);
        grpAct.GetTagItem("neaslator.quality.group_upgraded").Should().Be(2);
        grpAct.Events.Select(e => e.Name).Should().Contain("quality_upgrade_entry_upgraded");

        metricNames.Should().Contain(["neaslator.quality_upgrade.entries_scanned_total", "neaslator.quality_upgrade.entries_upgraded_total"]);
    }

    [Fact]
    public async Task ExecuteAsync_FiresAfterIntervalAndMarksFailureOnUnhandledException()
    {
        InstantTimerClock timerClock = new(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));
        QualityUpgradeTracker tracker = new(timerClock);
        IServiceScopeFactory failingFactory = Substitute.For<IServiceScopeFactory>();
        int calls = 0;
        using CancellationTokenSource cts = new();
        failingFactory.CreateScope().Returns(_ =>
        {
            if (Interlocked.Increment(ref calls) >= 1)
                cts.Cancel();
            throw new InvalidOperationException("scope boom");
        });

        QualityUpgradeJob job = new(failingFactory, Substitute.For<ILogger<QualityUpgradeJob>>(), timerClock, tracker);
        await job.StartAsync(cts.Token);
        await timerClock.FirstWaitCompleted.WaitAsync(TimeSpan.FromSeconds(5));
        await job.StopAsync(CancellationToken.None);

        tracker.Snapshot().LastError.Should().Be("scope boom");
    }

    private sealed class InstantTimerClock(DateTimeOffset initial) : TimeProvider
    {
        public SemaphoreSlim FirstWaitCompleted { get; } = new(0, 10);
        public override DateTimeOffset GetUtcNow() => initial;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            return new ImmediateTimer(callback, state, FirstWaitCompleted);
        }

        private sealed class ImmediateTimer : ITimer
        {
            public ImmediateTimer(TimerCallback callback, object? state, SemaphoreSlim signal)
            {
                Task.Run(() =>
                {
                    callback(state);
                    signal.Release();
                });
            }

            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class FakeClock(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;
        public override DateTimeOffset GetUtcNow() => _now;
    }
}
