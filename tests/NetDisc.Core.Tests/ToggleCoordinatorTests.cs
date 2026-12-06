// SPDX-License-Identifier: Apache-2.0

using NetDisc.Core.Adapters;
using NetDisc.Core.State;
using NetDisc.Core.Switching;

namespace NetDisc.Core.Tests;

public sealed class ToggleCoordinatorTests
{
    private static readonly SwitchResult Success = new(SwitchOutcome.Succeeded, 0, null);
    private static readonly SwitchResult Rejected = new(SwitchOutcome.CommandFailed, 1, "rejected");

    [Fact]
    public async Task DisconnectDisablesEveryIncludedAdapterAndWritesTheJournal()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        var first = catalog.Add("Ethernet", enabled: true);
        var second = catalog.Add("Wi-Fi", enabled: true);
        var switcher = new FakeSwitcher(catalog);
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        var result = await coordinator.DisconnectAsync();

        Assert.Equal(ToggleOutcome.Completed, result.Outcome);
        Assert.Equal(ToggleState.Disconnected, result.State);
        Assert.False(first.Enabled);
        Assert.False(second.Enabled);
        Assert.True(journal.Exists);
        Assert.All(switcher.Calls, call => Assert.False(call.Enabled));
    }

    [Fact]
    public async Task DisconnectLeavesExcludedAdaptersAlone()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        var physical = catalog.Add("Ethernet", enabled: true);
        var virtualAdapter = catalog.Add("vEthernet", enabled: true);
        virtualAdapter.Classification = AdapterClassification.Exclude(ExclusionReason.VirtualDescription);
        var switcher = new FakeSwitcher(catalog);
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        await coordinator.DisconnectAsync();

        Assert.False(physical.Enabled);
        Assert.True(virtualAdapter.Enabled);
        Assert.Single(switcher.Calls);
    }

    [Fact]
    public async Task DisconnectWithoutEnabledAdapterTouchesNothing()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        catalog.Add("Ethernet", enabled: false);
        var switcher = new FakeSwitcher(catalog);
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        var result = await coordinator.DisconnectAsync();

        Assert.Equal(ToggleOutcome.NothingToDo, result.Outcome);
        Assert.Equal(ToggleState.Connected, result.State);
        Assert.Empty(switcher.Calls);
        Assert.False(journal.Exists);
    }

    [Fact]
    public async Task FailureRollsBackTheAdaptersAlreadyDisabledAndClearsTheJournal()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        var first = catalog.Add("A", enabled: true);
        var second = catalog.Add("B", enabled: true);
        var switcher = new FakeSwitcher(catalog)
        {
            Behaviour = (target, enabled) =>
                !enabled && target.ConnectionName == "B" ? Rejected : Success,
        };
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        var result = await coordinator.DisconnectAsync();

        Assert.Equal(ToggleOutcome.RolledBack, result.Outcome);
        Assert.Equal(ToggleState.Connected, result.State);

        // The first adapter was disabled, then enabled again. The second one
        // never changed, so it must not be touched a second time.
        Assert.Equal("A", switcher.Calls[0].ConnectionName);
        Assert.False(switcher.Calls[0].Enabled);
        Assert.Equal("B", switcher.Calls[1].ConnectionName);
        Assert.False(switcher.Calls[1].Enabled);
        Assert.Equal("A", switcher.Calls[2].ConnectionName);
        Assert.True(switcher.Calls[2].Enabled);
        Assert.Equal(3, switcher.Calls.Count);

        Assert.True(first.Enabled);
        Assert.True(second.Enabled);
        Assert.False(journal.Exists);
    }

    [Fact]
    public async Task FailedRollbackKeepsTheJournalForTheNextStart()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        var first = catalog.Add("A", enabled: true);
        catalog.Add("B", enabled: true);
        var switcher = new FakeSwitcher(catalog)
        {
            // Disabling A succeeds, disabling B fails, and re-enabling A fails.
            Behaviour = (target, enabled) =>
                target.ConnectionName == "A" && enabled ? Rejected
                : target.ConnectionName == "B" ? Rejected
                : Success,
        };
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        var result = await coordinator.DisconnectAsync();

        Assert.Equal(ToggleOutcome.PartialFailure, result.Outcome);
        Assert.Equal(ToggleState.Faulted, result.State);
        Assert.False(first.Enabled);
        Assert.True(journal.Exists);
    }

    [Fact]
    public async Task ConcurrentRequestIsRejectedWhileAnotherIsRunning()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        catalog.Add("Ethernet", enabled: true);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var switcher = new FakeSwitcher(catalog) { Delay = gate.Task };
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        var first = coordinator.DisconnectAsync();
        var second = await coordinator.DisconnectAsync();

        Assert.Equal(ToggleOutcome.Busy, second.Outcome);

        gate.SetResult();
        var firstResult = await first;

        Assert.Equal(ToggleOutcome.Completed, firstResult.Outcome);
    }

    [Fact]
    public async Task ReconnectEnablesOnlyAdaptersRecordedAsEnabled()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        var ours = catalog.Add("Ethernet", enabled: false);
        var userDisabled = catalog.Add("Wi-Fi", enabled: false);
        var switcher = new FakeSwitcher(catalog);
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);

        journal.Write(
            StateDocument.CreateDisconnected(
                "2026-12-06T00:00:00.000Z",
                new[]
                {
                    new JournalEntry(ours.PnpDeviceId, ours.InterfaceId, ours.ConnectionName, WasEnabled: true),
                    new JournalEntry(
                        userDisabled.PnpDeviceId,
                        userDisabled.InterfaceId,
                        userDisabled.ConnectionName,
                        WasEnabled: false),
                }));

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        var result = await coordinator.ReconnectAsync();

        Assert.Equal(ToggleOutcome.Completed, result.Outcome);
        Assert.True(ours.Enabled);
        Assert.False(userDisabled.Enabled);
        Assert.Single(switcher.Calls);
        Assert.False(journal.Exists);
    }

    [Fact]
    public async Task ReconnectWithoutJournalEnablesDisabledPhysicalAdapters()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Ethernet", enabled: false);
        var switcher = new FakeSwitcher(catalog);
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        var result = await coordinator.ReconnectAsync();

        Assert.Equal(ToggleOutcome.Completed, result.Outcome);
        Assert.True(adapter.Enabled);
        Assert.True(log.Contains("toggle.journal_missing_on_reconnect"));
    }

    [Fact]
    public async Task StartupRecoveryTouchesNothingWhenNoJournalExists()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        var disabled = catalog.Add("Ethernet", enabled: false);
        var switcher = new FakeSwitcher(catalog);
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        var result = await coordinator.RecoverOnStartupAsync();

        Assert.Equal(ToggleOutcome.NothingToDo, result.Outcome);
        Assert.Empty(switcher.Calls);
        Assert.False(disabled.Enabled);
    }

    [Fact]
    public async Task StartupRecoveryEnablesAdaptersFromTheJournal()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Ethernet", enabled: false);
        var switcher = new FakeSwitcher(catalog);
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);

        journal.Write(
            StateDocument.CreateDisconnected(
                "2026-12-06T00:00:00.000Z",
                new[]
                {
                    new JournalEntry(adapter.PnpDeviceId, adapter.InterfaceId, adapter.ConnectionName, WasEnabled: true),
                }));

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        var result = await coordinator.RecoverOnStartupAsync();

        Assert.Equal(ToggleOutcome.Completed, result.Outcome);
        Assert.Equal("recovered", result.Detail);
        Assert.True(adapter.Enabled);
        Assert.False(journal.Exists);
    }
}
