// SPDX-License-Identifier: Apache-2.0

using System;

namespace NetDisc.Core.Logging;

/// <summary>
/// Rate limits a repeated warning. The first occurrence is always emitted; later
/// ones are emitted only once <see cref="Interval"/> has elapsed since the last
/// emitted one, so a thirty second poll cannot turn one failure into a page of
/// identical log lines. A condition that clears calls <see cref="Reset"/> so the
/// next occurrence is reported immediately.
/// </summary>
public sealed class AlertThrottle
{
    private readonly TimeProvider _timeProvider;
    private readonly object _lock = new();
    private long? _lastEmitted;

    /// <summary>Creates a throttle with the minimum spacing between two alerts.</summary>
    public AlertThrottle(TimeSpan interval, TimeProvider? timeProvider = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero, nameof(interval));

        Interval = interval;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Minimum spacing between two emitted alerts.</summary>
    public TimeSpan Interval { get; }

    /// <summary>Returns true when the alert should be written now.</summary>
    public bool TryEmit()
    {
        lock (_lock)
        {
            var now = _timeProvider.GetTimestamp();

            if (_lastEmitted is null
                || _timeProvider.GetElapsedTime(_lastEmitted.Value) >= Interval)
            {
                _lastEmitted = now;
                return true;
            }

            return false;
        }
    }

    /// <summary>Forgets the last emission, for when the condition has cleared.</summary>
    public void Reset()
    {
        lock (_lock)
        {
            _lastEmitted = null;
        }
    }
}
