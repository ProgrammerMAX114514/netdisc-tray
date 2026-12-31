// SPDX-License-Identifier: Apache-2.0

using NetDisc.Core.Adapters;
using NetDisc.Core.State;
using NetDisc.Core.Switching;

namespace NetDisc.Core.Tests;

public sealed class StatusRefreshCoordinatorTests
{
    [Fact]
    public async Task RefreshAppliesACompleteObservation()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        catalog.Add("Ethernet", enabled: true);
        var switcher = new FakeSwitcher(catalog);
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);
        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);
        var applied = new List<StatusSnapshot>();
        using var refresh = new StatusRefreshCoordinator(catalog, coordinator, log, applied.Add);

        await refresh.RequestRefreshAsync(announce: true);

        var snapshot = Assert.Single(applied);
        Assert.Equal(ToggleState.Connected, snapshot.State);
        Assert.Equal(1, snapshot.EnabledPhysicalAdapters);
        Assert.True(snapshot.ObservationComplete);
        Assert.True(log.Contains("catalog.snapshot"));
    }

    [Fact]
    public async Task AnIncompleteObservationIsNeverReportedAsConnected()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog { Completeness = AdapterEnumerationCompleteness.InterfacesOnly };
        catalog.Add("Ethernet", enabled: true);
        var switcher = new FakeSwitcher(catalog);
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);
        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);
        var applied = new List<StatusSnapshot>();
        using var refresh = new StatusRefreshCoordinator(catalog, coordinator, log, applied.Add);

        await refresh.RequestRefreshAsync();

        var snapshot = Assert.Single(applied);
        Assert.False(snapshot.ObservationComplete);
        Assert.Equal(
            TrayDisplayKind.QueryFailed,
            TrayStatusDisplay.Decide(snapshot.State, snapshot.ObservationComplete));
    }

    [Fact]
    public async Task AnUnknownIncludedAdapterMakesTheSnapshotUntrustworthy()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Ethernet", enabled: true);
        adapter.EnabledState = AdapterEnabledState.Unknown;
        var switcher = new FakeSwitcher(catalog);
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);
        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);
        var applied = new List<StatusSnapshot>();
        using var refresh = new StatusRefreshCoordinator(catalog, coordinator, log, applied.Add);

        await refresh.RequestRefreshAsync();

        var snapshot = Assert.Single(applied);
        Assert.False(snapshot.ObservationComplete);
        Assert.Equal(0, snapshot.EnabledPhysicalAdapters);
        Assert.Equal(
            TrayDisplayKind.QueryFailed,
            TrayStatusDisplay.Decide(snapshot.State, snapshot.ObservationComplete));
    }

    [Fact]
    public async Task AFailedEnumerationAppliesTheQueryFailedState()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        catalog.Add("Ethernet", enabled: true);
        var switcher = new FakeSwitcher(catalog);
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);
        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);
        var applied = new List<StatusSnapshot>();
        using var refresh = new StatusRefreshCoordinator(catalog, coordinator, log, applied.Add);
        catalog.Handler = _ => throw new InvalidOperationException("wmi down");

        await refresh.RequestRefreshAsync();

        var snapshot = Assert.Single(applied);
        Assert.Equal(ToggleState.Connected, snapshot.State);
        Assert.Null(snapshot.EnabledPhysicalAdapters);
        Assert.False(snapshot.ObservationComplete);
        Assert.True(log.Contains("catalog.failed"));
    }

    [Fact]
    public async Task RepeatedCatalogFailuresAreThrottledUntilTheAlertIntervalElapses()
    {
        var time = new ManualTimeProvider();
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        catalog.Add("Ethernet", enabled: true);
        var switcher = new FakeSwitcher(catalog);
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);
        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);
        var applied = new List<StatusSnapshot>();
        using var refresh = new StatusRefreshCoordinator(catalog, coordinator, log, applied.Add, time);
        catalog.Handler = _ => throw new InvalidOperationException("wmi down");

        await refresh.RequestRefreshAsync();
        await refresh.RequestRefreshAsync();
        Assert.Equal(1, Count(log, "catalog.failed"));

        time.Advance(TimeSpan.FromMinutes(5));
        await refresh.RequestRefreshAsync();
        Assert.Equal(2, Count(log, "catalog.failed"));

        catalog.Handler = null;
        await refresh.RequestRefreshAsync();
        catalog.Handler = _ => throw new InvalidOperationException("wmi down");
        await refresh.RequestRefreshAsync();
        Assert.Equal(3, Count(log, "catalog.failed"));
    }

    [Fact]
    public async Task ASlowEnumerationDoesNotBlockTheCallingThread()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        catalog.Add("Ethernet", enabled: true);
        var switcher = new FakeSwitcher(catalog);
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);
        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);
        var applied = new List<StatusSnapshot>();
        using var refresh = new StatusRefreshCoordinator(catalog, coordinator, log, applied.Add);
        var gate = new TaskCompletionSource<AdapterEnumeration>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        catalog.Handler = async _ =>
        {
            entered.TrySetResult();
            return await gate.Task.ConfigureAwait(false);
        };

        var task = refresh.RefreshNowAsync();

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(task.IsCompleted);
        Assert.Empty(applied);

        gate.SetResult(catalog.Snapshot());
        await task;

        Assert.Single(applied);
    }

    [Fact]
    public async Task AResultFromAnOlderRequestDoesNotOverwriteANewerOne()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Ethernet", enabled: false);
        var switcher = new FakeSwitcher(catalog);
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);
        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);
        var applied = new List<StatusSnapshot>();
        using var refresh = new StatusRefreshCoordinator(catalog, coordinator, log, applied.Add);

        var stale = catalog.Snapshot();
        var gate = new TaskCompletionSource<AdapterEnumeration>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        catalog.Handler = _ =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.TrySetResult();
                return new ValueTask<AdapterEnumeration>(gate.Task);
            }

            return ValueTask.FromResult(catalog.Snapshot());
        };

        var first = refresh.RefreshNowAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        adapter.Enabled = true;
        await refresh.RefreshNowAsync();

        gate.SetResult(stale);
        await first;

        var snapshot = Assert.Single(applied);
        Assert.Equal(1, snapshot.EnabledPhysicalAdapters);
        Assert.True(snapshot.ObservationComplete);
    }

    [Fact]
    public async Task ASwitchInvalidatesAnInFlightRefresh()
    {
        // The snapshot shows every adapter enabled, but it was taken before the
        // disconnect. Applying it would reconcile away the journal the switch
        // just wrote and repaint the menu as connected.
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        catalog.Add("Ethernet", enabled: true);
        var switcher = new FakeSwitcher(catalog);
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);
        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);
        var applied = new List<StatusSnapshot>();
        using var refresh = new StatusRefreshCoordinator(catalog, coordinator, log, applied.Add);

        var preSwitch = catalog.Snapshot();
        var gate = new TaskCompletionSource<AdapterEnumeration>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        catalog.Handler = _ =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.TrySetResult();
                return new ValueTask<AdapterEnumeration>(gate.Task);
            }

            return ValueTask.FromResult(catalog.Snapshot());
        };

        var refreshTask = refresh.RefreshNowAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var switched = await coordinator.DisconnectAsync();
        Assert.Equal(ToggleState.Disconnected, switched.State);
        Assert.True(journal.Exists);

        gate.SetResult(preSwitch);
        await refreshTask;

        Assert.Empty(applied);
        Assert.True(journal.Exists);
        Assert.Equal(ToggleState.Disconnected, coordinator.State);
        Assert.False(log.Contains("toggle.observed_restored"));
    }

    [Fact]
    public async Task PauseDiscardsInFlightResultsAndBlocksNewRequests()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        catalog.Add("Ethernet", enabled: true);
        var switcher = new FakeSwitcher(catalog);
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);
        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);
        var applied = new List<StatusSnapshot>();
        using var refresh = new StatusRefreshCoordinator(catalog, coordinator, log, applied.Add);
        var gate = new TaskCompletionSource<AdapterEnumeration>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        catalog.Handler = _ =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.TrySetResult();
                return new ValueTask<AdapterEnumeration>(gate.Task);
            }

            return ValueTask.FromResult(catalog.Snapshot());
        };

        var inFlight = refresh.RefreshNowAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        refresh.Pause();
        await refresh.RequestRefreshAsync();
        Assert.Equal(1, calls);

        gate.SetResult(catalog.Snapshot());
        await inFlight;
        Assert.Empty(applied);

        refresh.Resume();
        await refresh.RequestRefreshAsync();

        Assert.Single(applied);
    }

    [Fact]
    public async Task DisposeDiscardsInFlightResultsAndRefusesNewRequests()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        catalog.Add("Ethernet", enabled: true);
        var switcher = new FakeSwitcher(catalog);
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);
        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);
        var applied = new List<StatusSnapshot>();
        var refresh = new StatusRefreshCoordinator(catalog, coordinator, log, applied.Add);
        var gate = new TaskCompletionSource<AdapterEnumeration>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        catalog.Handler = async _ =>
        {
            entered.TrySetResult();
            return await gate.Task.ConfigureAwait(false);
        };

        var inFlight = refresh.RefreshNowAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        refresh.Dispose();
        var callsAfterDispose = catalog.EnumerateCount;

        gate.SetResult(catalog.Snapshot());
        await inFlight;
        await refresh.RequestRefreshAsync();
        await refresh.RefreshNowAsync();

        Assert.Empty(applied);
        Assert.Equal(callsAfterDispose, catalog.EnumerateCount);
    }

    [Fact]
    public async Task ABurstOfRequestsIsCoalescedIntoOneQueuedRefresh()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        catalog.Add("Ethernet", enabled: true);
        var switcher = new FakeSwitcher(catalog);
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);
        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);
        var applied = new List<StatusSnapshot>();
        using var refresh = new StatusRefreshCoordinator(catalog, coordinator, log, applied.Add);
        var gate = new TaskCompletionSource<AdapterEnumeration>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        catalog.Handler = _ =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.TrySetResult();
                return new ValueTask<AdapterEnumeration>(gate.Task);
            }

            return ValueTask.FromResult(catalog.Snapshot());
        };

        var first = refresh.RequestRefreshAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var second = refresh.RequestRefreshAsync();
        var third = refresh.RequestRefreshAsync();
        Assert.Same(first, second);
        Assert.Same(first, third);

        gate.SetResult(catalog.Snapshot());
        await first;

        Assert.Equal(2, calls);
        var snapshot = Assert.Single(applied);
        Assert.True(snapshot.ObservationComplete);
    }

    private static int Count(RecordingLog log, string eventName) =>
        log.Events.Count(name => string.Equals(name, eventName, StringComparison.Ordinal));
}
