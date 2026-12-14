using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.SnipeIt;

namespace Kintsugi.WebApi.SnipeIt;

/// <summary>
/// One Snipe-IT sync at a time, between "Sync now" and the hourly timer in <see cref="SnipeItSyncBackgroundService"/>:
/// <c>VantaSyncCoordinator</c>'s shape, including <see cref="TryStartScheduledRun"/> so the timer can claim a run
/// without leaving a permit that would start a second one straight after.
/// </summary>
public class SnipeItSyncCoordinator : ISnipeItSyncCoordinator
{
    private readonly SemaphoreSlim _signal = new(0, 1);
    private readonly object _lock = new();

    private bool _running;
    private DateTimeOffset? _startedUtc;
    private DateTimeOffset? _completedUtc;
    private string? _message;

    public bool TryRequestStart()
    {
        if (!TryStartScheduledRun())
        {
            return false;
        }

        if (_signal.CurrentCount == 0)
        {
            _signal.Release();
        }

        return true;
    }

    public bool TryStartScheduledRun()
    {
        lock (_lock)
        {
            if (_running)
            {
                return false;
            }

            _running = true;
            _startedUtc = DateTimeOffset.UtcNow;
            _completedUtc = null;
            return true;
        }
    }

    public void Complete(string? message)
    {
        lock (_lock)
        {
            _running = false;
            _completedUtc = DateTimeOffset.UtcNow;
            _message = message;
        }
    }

    /// <summary>When the last run finished, whatever its outcome: the hour is measured from here, so a failing run does
    /// not retry in a tight loop.</summary>
    public DateTimeOffset? LastCompletedUtc
    {
        get
        {
            lock (_lock)
            {
                return _completedUtc;
            }
        }
    }

    public Task<bool> WaitForSignalAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
        _signal.WaitAsync(timeout, cancellationToken);

    public SnipeItSyncStatusDto GetStatus()
    {
        lock (_lock)
        {
            return new SnipeItSyncStatusDto(_running, _startedUtc, _completedUtc, _message);
        }
    }
}
