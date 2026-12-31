// SPDX-License-Identifier: Apache-2.0

using System;
using System.Threading;
using System.Threading.Tasks;
using NetDisc.Core.Adapters;
using NetDisc.Core.Logging;

namespace NetDisc.Core.Switching;

/// <summary>What one applied refresh tells the tray to paint.</summary>
/// <param name="State">Coordinator state after the optional reconcile.</param>
/// <param name="EnabledPhysicalAdapters">
/// Included physical adapters observed enabled, or null when no observation was
/// obtained.
/// </param>
/// <param name="ObservationComplete">
/// True only when the observation was complete and no included adapter had an
/// unknown enablement state.
/// </param>
public sealed record StatusSnapshot(
    ToggleState State,
    int? EnabledPhysicalAdapters,
    bool ObservationComplete);

/// <summary>
/// Runs the periodic and event-driven status refresh for the tray. Every
/// refresh carries the request sequence it was started for and the coordinator
/// version it enumerated under. A result that arrives after a newer request, a
/// switch, a pause or disposal is discarded: it neither reconciles the journal
/// nor repaints the UI, so a slow enumeration can never overwrite a newer state
/// or clear a journal written by a switch that finished meanwhile.
/// </summary>
public sealed class StatusRefreshCoordinator : IDisposable
{
    internal static readonly TimeSpan AlertInterval = TimeSpan.FromMinutes(5);

    private readonly IAdapterCatalog _catalog;
    private readonly ToggleCoordinator _coordinator;
    private readonly IAppLog _log;
    private readonly Action<StatusSnapshot> _apply;
    private readonly AlertThrottle _catalogFailureAlert;
    private readonly AlertThrottle _reconcileFailureAlert;
    private readonly object _sync = new();

    private long _latestSequence;
    private bool _paused;
    private bool _disposed;
    private Task? _loop;
    private bool _queued;
    private bool _queuedAnnounce;

    /// <summary>Creates a refresh coordinator.</summary>
    /// <param name="catalog">Adapter source.</param>
    /// <param name="coordinator">Coordinator whose state is refreshed and reconciled.</param>
    /// <param name="log">Application log.</param>
    /// <param name="apply">
    /// Receives each applied snapshot. May be called on a worker thread; the tray
    /// posts the result to the UI context itself.
    /// </param>
    /// <param name="timeProvider">Clock for the alert throttles; system clock by default.</param>
    public StatusRefreshCoordinator(
        IAdapterCatalog catalog,
        ToggleCoordinator coordinator,
        IAppLog log,
        Action<StatusSnapshot> apply,
        TimeProvider? timeProvider = null)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _apply = apply ?? throw new ArgumentNullException(nameof(apply));

        var time = timeProvider ?? TimeProvider.System;
        _catalogFailureAlert = new AlertThrottle(AlertInterval, time);
        _reconcileFailureAlert = new AlertThrottle(AlertInterval, time);
    }

    /// <summary>
    /// Handles an event or poll refresh. Bursts are coalesced: while a loop runs
    /// one pending iteration is queued instead of a second enumeration. A request
    /// while paused (a switch is running) or after disposal is ignored.
    /// </summary>
    public Task RequestRefreshAsync(bool announce = false)
    {
        lock (_sync)
        {
            if (_disposed || _paused)
            {
                return Task.CompletedTask;
            }

            Interlocked.Increment(ref _latestSequence);

            if (_loop is not null && !_loop.IsCompleted)
            {
                _queued = true;
                _queuedAnnounce |= announce;
                return _loop;
            }

            _queued = false;
            _queuedAnnounce = false;
            _loop = RunLoopAsync(announce);
            return _loop;
        }
    }

    /// <summary>
    /// Runs one refresh now, regardless of a coalescing loop in flight. A newer
    /// request supersedes any enumeration still running: the older one completes
    /// but its result is discarded. Used at start and after a switch, where the
    /// painted state must reflect what happened, not what a poll saw earlier.
    /// </summary>
    public Task RefreshNowAsync(bool announce = false)
    {
        long sequence;

        lock (_sync)
        {
            if (_disposed)
            {
                return Task.CompletedTask;
            }

            sequence = Interlocked.Increment(ref _latestSequence);
        }

        return ExecuteAsync(sequence, announce);
    }

    /// <summary>
    /// Freezes refreshes while a switch runs. A refresh already in flight is
    /// invalidated so its result cannot be applied after the switch.
    /// </summary>
    public void Pause()
    {
        lock (_sync)
        {
            _paused = true;
            Interlocked.Increment(ref _latestSequence);
        }
    }

    /// <summary>Lifts the pause; a switch calls this before its own refresh.</summary>
    public void Resume()
    {
        lock (_sync)
        {
            _paused = false;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Interlocked.Increment(ref _latestSequence);
        }
    }

    private async Task RunLoopAsync(bool announce)
    {
        var currentAnnounce = announce;

        try
        {
            while (true)
            {
                await ExecuteAsync(Interlocked.Increment(ref _latestSequence), currentAnnounce).ConfigureAwait(false);

                lock (_sync)
                {
                    if (_disposed || _paused || !_queued)
                    {
                        _loop = null;
                        return;
                    }

                    _queued = false;
                    currentAnnounce = _queuedAnnounce;
                    _queuedAnnounce = false;
                }
            }
        }
        catch (Exception exception)
        {
            lock (_sync)
            {
                _loop = null;
            }

            // A refresh is background work. It must not reach the message loop.
            _log.LogError("tray.refresh_failed", exception);
        }
    }

    private async Task ExecuteAsync(long sequence, bool announce)
    {
        var version = _coordinator.Version;
        AdapterEnumeration? observation = null;

        try
        {
            observation = await _catalog.EnumerateAsync().ConfigureAwait(false);
            _catalogFailureAlert.Reset();
        }
        catch (Exception exception)
        {
            // The observation stays null: the tray paints the query-failed state
            // instead of keeping a stale count. Repeated failures are throttled.
            if (_catalogFailureAlert.TryEmit())
            {
                _log.LogError("catalog.failed", exception);
            }
        }

        if (!IsCurrent(sequence, version))
        {
            return;
        }

        var state = _coordinator.State;
        int? enabledPhysical = null;
        var observationComplete = false;

        if (observation is not null)
        {
            var enabled = 0;
            var unknownIncluded = false;

            foreach (var adapter in observation.Snapshots)
            {
                if (!adapter.Classification.Include)
                {
                    continue;
                }

                if (adapter.EnabledState == AdapterEnabledState.Enabled)
                {
                    enabled++;
                }
                else if (adapter.EnabledState == AdapterEnabledState.Unknown)
                {
                    unknownIncluded = true;
                }
            }

            enabledPhysical = enabled;
            observationComplete = observation.IsComplete && !unknownIncluded;

            // The observation decides whether the journal still describes this
            // machine: an adapter enabled from Device Manager, or a USB adapter
            // that was unplugged, makes the record stale. Observe never changes
            // an adapter; the version it receives makes a snapshot taken before
            // a switch a no-op. A rejected call (a switch holds the gate) leaves
            // the state as the switch reported it.
            try
            {
                state = _coordinator.Observe(observation, version).State;
                _reconcileFailureAlert.Reset();
            }
            catch (Exception exception)
            {
                if (_reconcileFailureAlert.TryEmit())
                {
                    _log.LogError("tray.reconcile_failed", exception);
                }
            }
        }

        if (!IsCurrent(sequence, version))
        {
            return;
        }

        if (announce && observation is not null)
        {
            _log.LogInfo(
                "catalog.snapshot",
                ("adapters", observation.Snapshots.Count),
                ("physical_enabled", enabledPhysical ?? 0),
                ("observation", observation.Completeness.ToString()));
        }

        try
        {
            _apply(new StatusSnapshot(state, enabledPhysical, observationComplete));
        }
        catch (Exception exception)
        {
            _log.LogError("tray.refresh_apply_failed", exception);
        }
    }

    private bool IsCurrent(long sequence, long version)
    {
        lock (_sync)
        {
            return !_disposed
                && !_paused
                && sequence == Interlocked.Read(ref _latestSequence)
                && version == _coordinator.Version;
        }
    }
}
