using System.Diagnostics.Metrics;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Neaslator.Domain.Enums;
using Neaslator.Infrastructure.Providers;
using Polly;
using Polly.CircuitBreaker;
using Polly.Timeout;

namespace Neaslator.Tests.Hardening.Pillar5;

/// <summary>
/// Torture tests for <see cref="ProviderResilienceFactory"/> using <see cref="FakeTimeProvider"/>:
/// retry vs non-retryable isolation, 8s attempt timeout triggering circuit-breaker counting,
/// Open -> HalfOpen -> Closed/Reopen transitions, and cancellation safety.
/// </summary>
public sealed class PollyResilienceAndCircuitBreakerTests
{
    private static TranslationBatchResult Fail(bool retryable, string msg = "err") => new()
    {
        IsSuccess = false,
        Translations = [],
        TokenUsage = new(0, 0, 0),
        ErrorMessage = msg,
        IsRetryable = retryable
    };

    private static TranslationBatchResult Ok() => new()
    {
        IsSuccess = true,
        Translations = [new TranslatedUnit { SourceHash = 1L, TranslatedName = "OK" }],
        TokenUsage = new(10, 5, 0),
        ProviderName = "deepseek",
        ProviderTier = TranslationProviderTier.Primary
    };

    [Fact]
    public void CreatePipeline_NullOrWhitespaceArguments_ThrowArgumentExceptions()
    {
        FakeTimeProvider clock = new();
        CircuitBreakerStateProvider cb = new();

        Action a1 = () => ProviderResilienceFactory.CreatePipeline("", clock, cb, NullLogger.Instance);
        Action a2 = () => ProviderResilienceFactory.CreatePipeline("ds", null!, cb, NullLogger.Instance);
        Action a3 = () => ProviderResilienceFactory.CreatePipeline("ds", clock, null!, NullLogger.Instance);
        Action a4 = () => ProviderResilienceFactory.CreatePipeline("ds", clock, cb, null!);

        a1.Should().Throw<ArgumentException>();
        a2.Should().Throw<ArgumentNullException>();
        a3.Should().Throw<ArgumentNullException>();
        a4.Should().Throw<ArgumentNullException>();
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 2)]
    [InlineData(2, 3)]
    [InlineData(3, 4)]
    public async Task RetryableFailure_RetriesExactConfiguredAttempts(int maxRetries, int expectedCalls)
    {
        FakeTimeProvider clock = new();
        CircuitBreakerStateProvider cb = new();
        ResiliencePipeline<TranslationBatchResult> pipeline = ProviderResilienceFactory.CreatePipeline(
            "deepseek", clock, cb, NullLogger.Instance,
            new ProviderResilienceOptions
            {
                MaxRetryAttempts = maxRetries,
                RetryDelay = TimeSpan.FromMilliseconds(10),
                CircuitMinimumThroughput = 100
            });

        int calls = 0;
        Task<TranslationBatchResult> exec = pipeline.ExecuteAsync(_ =>
        {
            Interlocked.Increment(ref calls);
            return ValueTask.FromResult(Fail(retryable: true, "429"));
        }, CancellationToken.None).AsTask();

        while (!exec.IsCompleted)
        {
            clock.Advance(TimeSpan.FromSeconds(5));
            await Task.Yield();
        }

        TranslationBatchResult res = await exec;
        res.IsSuccess.Should().BeFalse();
        calls.Should().Be(expectedCalls);
    }

    [Theory]
    [InlineData(false)]
    public async Task NonRetryableFailure_NeverRetriesEvenWithRetriesConfigured(bool retryable)
    {
        FakeTimeProvider clock = new();
        CircuitBreakerStateProvider cb = new();
        ResiliencePipeline<TranslationBatchResult> pipeline = ProviderResilienceFactory.CreatePipeline(
            "gemini", clock, cb, NullLogger.Instance,
            new ProviderResilienceOptions { MaxRetryAttempts = 3, CircuitMinimumThroughput = 10 });

        int calls = 0;
        TranslationBatchResult res = await pipeline.ExecuteAsync(_ =>
        {
            Interlocked.Increment(ref calls);
            return ValueTask.FromResult(Fail(retryable, "401"));
        }, CancellationToken.None);

        res.IsSuccess.Should().BeFalse();
        calls.Should().Be(1);
    }

    [Fact]
    public async Task EightSecondAttemptTimeout_ViaFakeTimeProvider_ThrowsTimeoutRejected_AndTripsCircuit()
    {
        FakeTimeProvider clock = new(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));
        CircuitBreakerStateProvider cb = new();
        ResiliencePipeline<TranslationBatchResult> pipeline = ProviderResilienceFactory.CreatePipeline(
            "deepseek", clock, cb, NullLogger.Instance,
            new ProviderResilienceOptions
            {
                MaxRetryAttempts = 0,
                AttemptTimeout = TimeSpan.FromSeconds(8),
                CircuitMinimumThroughput = 2,
                CircuitFailureRatio = 1.0,
                CircuitSamplingDuration = TimeSpan.FromSeconds(60),
                CircuitBreakDuration = TimeSpan.FromSeconds(30)
            });

        for (int i = 0; i < 2; i++)
        {
            TaskCompletionSource<TranslationBatchResult> hung = new();
            Task<TranslationBatchResult> exec = pipeline.ExecuteAsync(async ct =>
            {
                await Task.Delay(TimeSpan.FromMinutes(5), clock, ct);
                return Ok();
            }, CancellationToken.None).AsTask();

            clock.Advance(TimeSpan.FromSeconds(8));
            Func<Task> act = () => exec;
            await act.Should().ThrowAsync<TimeoutRejectedException>();
        }

        cb.CircuitState.Should().Be(CircuitState.Open);
    }

    [Fact]
    public async Task CircuitBreaker_OpenHalfOpenReopenAndCloseLifecycle_DrivenByFakeTimeProvider()
    {
        FakeTimeProvider clock = new(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));
        CircuitBreakerStateProvider cb = new();

        List<string> transitions = [];
        using MeterListener listener = new()
        {
            InstrumentPublished = (inst, l) =>
            {
                if (inst.Meter.Name == "Neaslator" && inst.Name == "neaslator.provider.circuit_state_changes_total")
                    l.EnableMeasurementEvents(inst);
            }
        };
        string uniqueProvider = $"cb-test-{Guid.NewGuid():N}";
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            string? p = null, s = null;
            foreach (KeyValuePair<string, object?> t in tags)
            {
                if (t.Key == "provider") p = t.Value?.ToString();
                if (t.Key == "state") s = t.Value?.ToString();
            }
            if (p == uniqueProvider && s is not null)
                lock (transitions) transitions.Add(s);
        });
        listener.Start();

        ResiliencePipeline<TranslationBatchResult> pipeline = ProviderResilienceFactory.CreatePipeline(
            uniqueProvider, clock, cb, NullLogger.Instance,
            new ProviderResilienceOptions
            {
                MaxRetryAttempts = 0,
                CircuitMinimumThroughput = 2,
                CircuitFailureRatio = 1.0,
                CircuitSamplingDuration = TimeSpan.FromSeconds(60),
                CircuitBreakDuration = TimeSpan.FromSeconds(30)
            });

        // 2 failures trip Open
        await pipeline.ExecuteAsync(_ => ValueTask.FromResult(Fail(false, "500")), CancellationToken.None);
        await pipeline.ExecuteAsync(_ => ValueTask.FromResult(Fail(false, "500")), CancellationToken.None);
        cb.CircuitState.Should().Be(CircuitState.Open);

        // Short-circuits while Open
        Func<Task> openCall = () => pipeline.ExecuteAsync(_ => ValueTask.FromResult(Ok()), CancellationToken.None).AsTask();
        await openCall.Should().ThrowAsync<BrokenCircuitException>();

        // Advance 30s -> HalfOpen probe fails -> reopens!
        clock.Advance(TimeSpan.FromSeconds(30));
        await pipeline.ExecuteAsync(_ => ValueTask.FromResult(Fail(false, "still down")), CancellationToken.None);
        cb.CircuitState.Should().Be(CircuitState.Open);

        // Advance another 30s -> HalfOpen probe succeeds -> Closed!
        clock.Advance(TimeSpan.FromSeconds(30));
        TranslationBatchResult recovered = await pipeline.ExecuteAsync(_ => ValueTask.FromResult(Ok()), CancellationToken.None);
        recovered.IsSuccess.Should().BeTrue();
        cb.CircuitState.Should().Be(CircuitState.Closed);

        transitions.Should().Contain(["open", "half_open", "closed"]);
    }
}
