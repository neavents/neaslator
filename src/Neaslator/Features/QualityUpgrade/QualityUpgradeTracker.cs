namespace Neaslator.Features.QualityUpgrade;

public sealed record QualityUpgradeStatus(
    bool IsRunning,
    DateTimeOffset? LastRunAt,
    DateTimeOffset? LastCompletedAt,
    int LastScanned,
    int LastUpgraded,
    int LastFailedGroups,
    string? LastError);

/// <summary>
/// Tracks the <see cref="QualityUpgradeJob"/> execution state using <see cref="TimeProvider"/>
/// so admin job-monitoring panels can observe sweep progress and outcomes.
/// </summary>
public sealed class QualityUpgradeTracker
{
    private readonly TimeProvider _clock;
    private readonly object _sync = new();

    private bool _isRunning;
    private DateTimeOffset? _lastRunAt;
    private DateTimeOffset? _lastCompletedAt;
    private int _lastScanned;
    private int _lastUpgraded;
    private int _lastFailedGroups;
    private string? _lastError;

    public QualityUpgradeTracker(TimeProvider clock)
    {
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    public void MarkStarted()
    {
        lock (_sync)
        {
            _isRunning = true;
            _lastRunAt = _clock.GetUtcNow();
            _lastError = null;
        }
    }

    public void MarkCompleted(int scanned, int upgraded, int failedGroups)
    {
        lock (_sync)
        {
            _isRunning = false;
            _lastCompletedAt = _clock.GetUtcNow();
            _lastScanned = scanned;
            _lastUpgraded = upgraded;
            _lastFailedGroups = failedGroups;
        }
    }

    public void MarkFailed(string error)
    {
        lock (_sync)
        {
            _isRunning = false;
            _lastCompletedAt = _clock.GetUtcNow();
            _lastError = error;
        }
    }

    public QualityUpgradeStatus Snapshot()
    {
        lock (_sync)
        {
            return new QualityUpgradeStatus(
                _isRunning,
                _lastRunAt,
                _lastCompletedAt,
                _lastScanned,
                _lastUpgraded,
                _lastFailedGroups,
                _lastError);
        }
    }
}
