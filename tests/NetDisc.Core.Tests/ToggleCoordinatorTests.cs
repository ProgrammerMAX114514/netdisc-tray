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
    public async Task JournalWriteFailureLeavesTheStateConnectedAndAllowsARetry()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Ethernet", enabled: true);
        var switcher = new FakeSwitcher(catalog);
        var blockedDirectory = Path.Combine(directory.Path, "blocked");
        File.WriteAllText(blockedDirectory, "not a directory");
        var journalPath = Path.Combine(blockedDirectory, "state.json");
        var journal = new StateJournal(journalPath, log);

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        var result = await coordinator.DisconnectAsync();

        Assert.Equal(ToggleOutcome.JournalWriteFailed, result.Outcome);
        Assert.Equal(ToggleState.Connected, result.State);
        Assert.Equal(ToggleState.Connected, coordinator.State);
        Assert.True(adapter.Enabled);
        Assert.Empty(switcher.Calls);
        Assert.False(journal.Exists);
        Assert.False(File.Exists(journalPath));
        Assert.True(log.Contains("toggle.journal_write_failed"));
        Assert.False(log.Contains("toggle.disconnected"));

        // The failure must not leave the coordinator in Faulted: Faulted would
        // send the next click to Reconnect with no journal to read. Removing the
        // blocker lets the same request succeed.
        File.Delete(blockedDirectory);

        var retry = await coordinator.ToggleAsync();

        Assert.Equal(ToggleOutcome.Completed, retry.Outcome);
        Assert.Equal(ToggleState.Disconnected, retry.State);
        Assert.False(adapter.Enabled);
        Assert.Single(switcher.Calls);
        Assert.True(journal.Exists);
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
    public async Task ToggleDisconnectsWhileConnectedAndReconnectsOtherwise()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Ethernet", enabled: true);
        var switcher = new FakeSwitcher(catalog);
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        var down = await coordinator.ToggleAsync();

        Assert.Equal(ToggleOutcome.Completed, down.Outcome);
        Assert.Equal(ToggleState.Disconnected, down.State);
        Assert.Equal((adapter.ConnectionName, false), switcher.Calls[0]);

        var up = await coordinator.ToggleAsync();

        Assert.Equal(ToggleOutcome.Completed, up.Outcome);
        Assert.Equal(ToggleState.Connected, up.State);
        Assert.Equal((adapter.ConnectionName, true), switcher.Calls[1]);
        Assert.False(journal.Exists);
    }

    [Fact]
    public async Task UnobservedDisableKeepsTheJournal()
    {
        // The failure seen on hardware: the command reported success, the device
        // really was disabled, the state could not be read back, and the rollback
        // list was empty. Reporting RolledBack here would delete the only record
        // of a machine that is still offline.
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("A", enabled: true);
        var switcher = new FakeSwitcher(catalog)
        {
            AppliesOnSuccess = false,
            Behaviour = (_, _) =>
            {
                // The command took effect; the state read did not see it.
                adapter.Enabled = false;
                return new SwitchResult(SwitchOutcome.StateNotObserved, 0, null);
            },
        };
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        var result = await coordinator.DisconnectAsync();

        Assert.Equal(ToggleOutcome.PartialFailure, result.Outcome);
        Assert.Equal(ToggleState.Faulted, result.State);
        Assert.False(adapter.Enabled);
        Assert.True(journal.Exists);
        Assert.False(log.Contains("toggle.rollback_completed"));
    }

    [Fact]
    public async Task RollbackThatReportsSuccessButLeavesTheDeviceDisabledKeepsTheJournal()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        var first = catalog.Add("A", enabled: true);
        catalog.Add("B", enabled: true);
        var switcher = new FakeSwitcher(catalog)
        {
            AppliesOnSuccess = false,
            Behaviour = (target, enabled) =>
            {
                if (target.ConnectionName == "B")
                {
                    return Rejected;
                }

                if (!enabled)
                {
                    first.Enabled = false;
                    return Success;
                }

                // The re-enable command was accepted but the device stayed down.
                return Success;
            },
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
    public async Task AdapterThatDisappearedDuringRollbackDoesNotPinTheStateAtFaulted()
    {
        // A USB adapter unplugged between the disable and the rollback must not
        // keep the journal forever: the next start could never enable it.
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        var first = catalog.Add("A", enabled: true);
        catalog.Add("B", enabled: true);
        var switcher = new FakeSwitcher(catalog)
        {
            AppliesOnSuccess = false,
            Behaviour = (target, enabled) =>
            {
                if (target.ConnectionName == "B")
                {
                    return Rejected;
                }

                if (!enabled)
                {
                    first.Enabled = false;
                    return Success;
                }

                catalog.Adapters.Remove(first);
                return new SwitchResult(SwitchOutcome.AdapterNotFound, null, null);
            },
        };
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        var result = await coordinator.DisconnectAsync();

        Assert.Equal(ToggleOutcome.RolledBack, result.Outcome);
        Assert.Equal(ToggleState.Connected, result.State);
        Assert.False(journal.Exists);
        Assert.True(log.Contains("toggle.enable_missing"));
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
    public async Task ReconnectWithoutJournalChangesNothing()
    {
        // An explicit reconnect without a journal must not enable adapters the
        // tool has no record of. A user disable made outside this tool looks the
        // same as a tool disable once the journal is gone, and the security
        // policy promises the tool never guesses between them.
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Ethernet", enabled: false);
        var switcher = new FakeSwitcher(catalog);
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        var result = await coordinator.ReconnectAsync();

        Assert.Equal(ToggleOutcome.JournalMissing, result.Outcome);
        Assert.Equal(ToggleState.Faulted, result.State);
        Assert.False(adapter.Enabled);
        Assert.Empty(switcher.Calls);
        Assert.True(log.Contains("toggle.journal_missing_on_reconnect"));
    }

    [Fact]
    public async Task ObserveDropsTheJournalWhenEveryTargetIsEnabledAgain()
    {
        // The user enables the adapter from Device Manager while the tool runs.
        // The journal still records a disconnect that no longer exists, and the
        // tray would keep offering a reconnect for it until the next start.
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Ethernet", enabled: true);
        var switcher = new FakeSwitcher(catalog);
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        await coordinator.DisconnectAsync();
        var callsAfterDisconnect = switcher.Calls.Count;

        adapter.Enabled = true;
        var snapshots = await catalog.EnumerateAsync();

        var result = coordinator.Observe(snapshots);

        Assert.Equal(ToggleState.Connected, result.State);
        Assert.Equal(ToggleState.Connected, coordinator.State);
        Assert.False(journal.Exists);
        Assert.True(log.Contains("toggle.observed_restored"));
        Assert.Equal(callsAfterDisconnect, switcher.Calls.Count);
    }

    [Fact]
    public async Task ObserveKeepsDisconnectedWhileATargetIsStillDisabled()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        catalog.Add("Ethernet", enabled: true);
        var switcher = new FakeSwitcher(catalog);
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        await coordinator.DisconnectAsync();
        var callsAfterDisconnect = switcher.Calls.Count;
        var snapshots = await catalog.EnumerateAsync();

        var result = coordinator.Observe(snapshots);

        Assert.Equal(ToggleState.Disconnected, result.State);
        Assert.True(journal.Exists);
        Assert.Equal(callsAfterDisconnect, switcher.Calls.Count);
    }

    [Fact]
    public async Task ObserveDoesNotClearFaulted()
    {
        // Faulted means the last operation did not finish cleanly. An adapter
        // enabled from outside must not turn that into a clean state: only an
        // explicit request or the next start may claim the machine is fine.
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        var first = catalog.Add("A", enabled: true);
        catalog.Add("B", enabled: true);
        var switcher = new FakeSwitcher(catalog)
        {
            Behaviour = (target, enabled) =>
                target.ConnectionName == "A" && enabled ? Rejected
                : target.ConnectionName == "B" ? Rejected
                : Success,
        };
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        await coordinator.DisconnectAsync();
        Assert.Equal(ToggleState.Faulted, coordinator.State);

        first.Enabled = true;
        var snapshots = await catalog.EnumerateAsync();

        var result = coordinator.Observe(snapshots);

        Assert.Equal(ToggleState.Faulted, result.State);
        Assert.True(journal.Exists);
    }

    [Fact]
    public async Task ObserveWithoutJournalTreatsAnAdapterItDidNotDisableAsTheUsers()
    {
        // The polling refresh runs while no journal exists on a machine where
        // the user disabled an adapter on purpose. It must stay connected and
        // must not enable anything.
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Ethernet", enabled: false);
        var switcher = new FakeSwitcher(catalog);
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        var snapshots = await catalog.EnumerateAsync();

        var result = coordinator.Observe(snapshots);

        Assert.Equal(ToggleState.Connected, result.State);
        Assert.False(adapter.Enabled);
        Assert.Empty(switcher.Calls);
        Assert.False(journal.Exists);
    }

    [Fact]
    public async Task ForceEnableAllEnablesEveryDisabledIncludedAdapterAndClearsTheJournal()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        var ours = catalog.Add("Ethernet", enabled: false);
        var userDisabled = catalog.Add("Wi-Fi", enabled: false);
        var virtualAdapter = catalog.Add("vEthernet", enabled: false);
        virtualAdapter.Classification = AdapterClassification.Exclude(ExclusionReason.VirtualDescription);
        var switcher = new FakeSwitcher(catalog);
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);

        journal.Write(
            StateDocument.CreateDisconnected(
                "2026-12-18T00:00:00.000Z",
                new[]
                {
                    new JournalEntry(ours.PnpDeviceId, ours.InterfaceId, ours.ConnectionName, WasEnabled: true),
                }));

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        var result = await coordinator.ForceEnableAllAsync();

        Assert.Equal(ToggleOutcome.Completed, result.Outcome);
        Assert.Equal(ToggleState.Connected, coordinator.State);
        Assert.True(ours.Enabled);
        Assert.True(userDisabled.Enabled);
        Assert.False(virtualAdapter.Enabled);
        Assert.False(journal.Exists);
        Assert.Equal(2, switcher.Calls.Count);
        Assert.All(switcher.Calls, call => Assert.True(call.Enabled));
        Assert.True(log.Contains("toggle.force_enabled"));
    }

    [Fact]
    public async Task ForceEnableAllWithoutDisabledAdaptersClearsTheJournal()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Ethernet", enabled: true);
        var switcher = new FakeSwitcher(catalog);
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);

        journal.Write(
            StateDocument.CreateDisconnected(
                "2026-12-18T00:00:00.000Z",
                new[]
                {
                    new JournalEntry(adapter.PnpDeviceId, adapter.InterfaceId, adapter.ConnectionName, WasEnabled: true),
                }));

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        var result = await coordinator.ForceEnableAllAsync();

        Assert.Equal(ToggleOutcome.NothingToDo, result.Outcome);
        Assert.Equal(ToggleState.Connected, result.State);
        Assert.False(journal.Exists);
        Assert.Empty(switcher.Calls);
    }

    [Fact]
    public async Task ForceEnableAllKeepsTheJournalWhenAnAdapterStillRefuses()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        var first = catalog.Add("A", enabled: false, pnpDeviceId: @"PCI\VEN_AAAA&DEV_0001");
        var second = catalog.Add("B", enabled: false, pnpDeviceId: @"PCI\VEN_BBBB&DEV_0002");
        var switcher = new FakeSwitcher(catalog)
        {
            Behaviour = (target, enabled) => target.ConnectionName == "A" ? Rejected : Success,
        };
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);

        journal.Write(
            StateDocument.CreateDisconnected(
                "2026-12-18T00:00:00.000Z",
                new[]
                {
                    new JournalEntry(first.PnpDeviceId, first.InterfaceId, first.ConnectionName, WasEnabled: true),
                    new JournalEntry(second.PnpDeviceId, second.InterfaceId, second.ConnectionName, WasEnabled: true),
                }));

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        var result = await coordinator.ForceEnableAllAsync();

        Assert.Equal(ToggleOutcome.PartialFailure, result.Outcome);
        Assert.Equal(ToggleState.Faulted, coordinator.State);
        Assert.False(first.Enabled);
        Assert.True(second.Enabled);
        Assert.True(journal.Exists);
        Assert.Equal(2, switcher.Calls.Count);
    }

    [Fact]
    public async Task ForceEnableAllKeepsAJournalEntryTheClassifierNoLongerIncludes()
    {
        // A journal entry whose adapter the classifier no longer includes is
        // not among the enabled targets. The journal must not be cleared on the
        // strength of the other adapters: the recorded one is still disabled.
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        var recorded = catalog.Add("Ethernet", enabled: false);
        recorded.Classification = AdapterClassification.Exclude(ExclusionReason.VirtualDescription);
        var included = catalog.Add("Wi-Fi", enabled: false);
        var switcher = new FakeSwitcher(catalog);
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);

        journal.Write(
            StateDocument.CreateDisconnected(
                "2026-12-18T00:00:00.000Z",
                new[]
                {
                    new JournalEntry(recorded.PnpDeviceId, recorded.InterfaceId, recorded.ConnectionName, WasEnabled: true),
                }));

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        var result = await coordinator.ForceEnableAllAsync();

        Assert.Equal(ToggleOutcome.PartialFailure, result.Outcome);
        Assert.Equal(ToggleState.Faulted, coordinator.State);
        Assert.False(recorded.Enabled);
        Assert.True(included.Enabled);
        Assert.True(journal.Exists);
        Assert.Single(switcher.Calls);
        Assert.True(log.Contains("toggle.force_enable_recorded_still_disabled"));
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

    [Fact]
    public async Task DisconnectIsBlockedInsideARemoteSession()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Ethernet", enabled: true);
        var switcher = new FakeSwitcher(catalog);
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);
        var probe = new RemoteProbe { IsRemoteSession = true };

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log, probe);

        var result = await coordinator.DisconnectAsync();

        Assert.Equal(ToggleOutcome.RemoteSessionBlocked, result.Outcome);
        Assert.Equal(ToggleState.Connected, coordinator.State);
        Assert.True(adapter.Enabled);
        Assert.Empty(switcher.Calls);
        Assert.False(journal.Exists);
        Assert.True(log.Contains("toggle.remote_session_blocked"));
    }

    [Fact]
    public async Task ToggleInsideARemoteSessionIsBlockedWhenConnected()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Ethernet", enabled: true);
        var switcher = new FakeSwitcher(catalog);
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);
        var probe = new RemoteProbe { IsRemoteSession = true };

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log, probe);

        var result = await coordinator.ToggleAsync();

        Assert.Equal(ToggleOutcome.RemoteSessionBlocked, result.Outcome);
        Assert.True(adapter.Enabled);
        Assert.Empty(switcher.Calls);
    }

    [Fact]
    public async Task ReconnectIsAllowedInsideARemoteSession()
    {
        // Restoring connectivity is what a remote user needs; the refusal is
        // only for the step that would drop the session.
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Ethernet", enabled: false);
        var switcher = new FakeSwitcher(catalog);
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);
        var probe = new RemoteProbe { IsRemoteSession = true };

        journal.Write(
            StateDocument.CreateDisconnected(
                "2026-12-19T00:00:00.000Z",
                new[]
                {
                    new JournalEntry(adapter.PnpDeviceId, adapter.InterfaceId, adapter.ConnectionName, WasEnabled: true),
                }));

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log, probe);

        var result = await coordinator.ReconnectAsync();

        Assert.Equal(ToggleOutcome.Completed, result.Outcome);
        Assert.True(adapter.Enabled);
        Assert.False(journal.Exists);
    }

    [Fact]
    public async Task AllowRemoteSessionPermitsDisconnect()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Ethernet", enabled: true);
        var switcher = new FakeSwitcher(catalog);
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);
        var probe = new RemoteProbe { IsRemoteSession = true };

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log, probe, allowRemoteSession: true);

        var result = await coordinator.DisconnectAsync();

        Assert.Equal(ToggleOutcome.Completed, result.Outcome);
        Assert.False(adapter.Enabled);
        Assert.True(journal.Exists);
    }

    [Fact]
    public async Task ForceEnableAllIsAllowedInsideARemoteSession()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Ethernet", enabled: false);
        var switcher = new FakeSwitcher(catalog);
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);
        var probe = new RemoteProbe { IsRemoteSession = true };

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log, probe);

        var result = await coordinator.ForceEnableAllAsync();

        Assert.Equal(ToggleOutcome.Completed, result.Outcome);
        Assert.True(adapter.Enabled);
    }

    [Fact]
    public async Task DisconnectFailsClosedWhenObservationIsIncomplete()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog { Completeness = AdapterEnumerationCompleteness.InterfacesOnly };
        var adapter = catalog.Add("Ethernet", enabled: true);
        var switcher = new FakeSwitcher(catalog);
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        var result = await coordinator.DisconnectAsync();

        Assert.Equal(ToggleOutcome.UnexpectedFailure, result.Outcome);
        Assert.Equal("observation_incomplete", result.Detail);
        Assert.Equal(ToggleState.Connected, result.State);
        Assert.True(adapter.Enabled);
        Assert.Empty(switcher.Calls);
        Assert.False(journal.Exists);
        Assert.True(log.Contains("toggle.observation_incomplete"));
    }

    [Fact]
    public async Task DisconnectFailsClosedWhenAnIncludedAdapterStateIsUnknown()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Ethernet", enabled: true);
        adapter.EnabledState = AdapterEnabledState.Unknown;
        var switcher = new FakeSwitcher(catalog);
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        var result = await coordinator.DisconnectAsync();

        Assert.Equal(ToggleOutcome.UnexpectedFailure, result.Outcome);
        Assert.Equal("state_unknown", result.Detail);
        Assert.Equal(ToggleState.Connected, result.State);
        Assert.Empty(switcher.Calls);
        Assert.False(journal.Exists);
        Assert.True(log.Contains("toggle.state_unknown"));
    }

    [Fact]
    public async Task DisconnectAllowsNothingToDoWhenEveryIncludedAdapterIsKnownDisabled()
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
    }

    [Fact]
    public async Task ReconnectFailsClosedWhenTheSwitcherReportsAnIncompleteObservation()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Ethernet", enabled: false);
        var switcher = new FakeSwitcher(catalog)
        {
            AppliesOnSuccess = false,
            Behaviour = (_, _) => new SwitchResult(SwitchOutcome.StateNotObserved, null, "observation_incomplete"),
        };
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);
        WriteJournal(journal, adapter);

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        var result = await coordinator.ReconnectAsync();

        Assert.Equal(ToggleOutcome.PartialFailure, result.Outcome);
        Assert.Equal(ToggleState.Faulted, result.State);
        Assert.Equal("observation_incomplete", result.Detail);
        Assert.False(adapter.Enabled);
        Assert.True(journal.Exists);
        Assert.True(log.Contains("toggle.enable_unknown"));
    }

    [Fact]
    public async Task ReconnectTreatsAnUnknownStateAfterTheCommandAsAnIncompleteObservation()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Ethernet", enabled: false);
        var switcher = new FakeSwitcher(catalog)
        {
            AppliesOnSuccess = false,
            Behaviour = (_, _) => new SwitchResult(SwitchOutcome.StateNotObserved, 0, "state_unknown"),
        };
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);
        WriteJournal(journal, adapter);

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        var result = await coordinator.ReconnectAsync();

        Assert.Equal(ToggleOutcome.PartialFailure, result.Outcome);
        Assert.Equal(ToggleState.Faulted, result.State);
        Assert.Equal("observation_incomplete", result.Detail);
        Assert.False(adapter.Enabled);
        Assert.True(journal.Exists);
        Assert.True(log.Contains("toggle.enable_unknown"));
    }

    [Fact]
    public async Task ReconnectKeepsTheJournalWhenVerificationObservationIsIncomplete()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Ethernet", enabled: false);
        var switcher = new FakeSwitcher(catalog)
        {
            Behaviour = (_, _) =>
            {
                catalog.Completeness = AdapterEnumerationCompleteness.InterfacesOnly;
                catalog.EnumerationError = "InvalidOperationException";
                return Success;
            },
        };
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);
        WriteJournal(journal, adapter);

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        var result = await coordinator.ReconnectAsync();

        Assert.Equal(ToggleOutcome.PartialFailure, result.Outcome);
        Assert.Equal(ToggleState.Faulted, result.State);
        Assert.Equal("observation_incomplete", result.Detail);
        Assert.True(adapter.Enabled);
        Assert.True(journal.Exists);
        Assert.True(log.Contains("toggle.reconnect_unverified"));
    }

    [Fact]
    public async Task StartupRecoveryKeepsTheJournalWhenObservationIsIncomplete()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Ethernet", enabled: false);
        var switcher = new FakeSwitcher(catalog)
        {
            Behaviour = (_, _) =>
            {
                catalog.Completeness = AdapterEnumerationCompleteness.InterfacesOnly;
                return Success;
            },
        };
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);
        WriteJournal(journal, adapter);

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        var result = await coordinator.RecoverOnStartupAsync();

        Assert.Equal(ToggleOutcome.PartialFailure, result.Outcome);
        Assert.Equal(ToggleState.Faulted, result.State);
        Assert.Equal("observation_incomplete", result.Detail);
        Assert.True(journal.Exists);
        Assert.False(log.Contains("toggle.recovered_on_start"));
    }

    [Fact]
    public async Task StartupRecoveryDoesNotAskTheSwitcherWhenObservationIsIncomplete()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog { Completeness = AdapterEnumerationCompleteness.InterfacesOnly };
        var adapter = catalog.Add("Ethernet", enabled: false);
        var switcher = new FakeSwitcher(catalog)
        {
            AppliesOnSuccess = false,
            Behaviour = (_, _) => new SwitchResult(SwitchOutcome.AdapterNotFound, null, null),
        };
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);
        WriteJournal(journal, adapter);

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        var result = await coordinator.RecoverOnStartupAsync();

        Assert.Equal(ToggleOutcome.PartialFailure, result.Outcome);
        Assert.Equal(ToggleState.Faulted, result.State);
        Assert.Equal("observation_incomplete", result.Detail);
        Assert.Empty(switcher.Calls);
        Assert.True(journal.Exists);
        Assert.True(log.Contains("toggle.observation_incomplete"));
        Assert.False(log.Contains("toggle.enable_missing"));
    }

    [Fact]
    public async Task ObserveKeepsTheJournalWhenObservationIsIncomplete()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Ethernet", enabled: true);
        var switcher = new FakeSwitcher(catalog);
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        await coordinator.DisconnectAsync();
        var callsAfterDisconnect = switcher.Calls.Count;

        adapter.Enabled = true;
        catalog.Completeness = AdapterEnumerationCompleteness.InterfacesOnly;
        var observation = await catalog.EnumerateAsync();

        var result = coordinator.Observe(observation);

        Assert.Equal(ToggleState.Disconnected, result.State);
        Assert.Equal(ToggleState.Disconnected, coordinator.State);
        Assert.True(journal.Exists);
        Assert.Equal(callsAfterDisconnect, switcher.Calls.Count);
        Assert.True(log.Contains("toggle.observation_incomplete"));
        Assert.False(log.Contains("toggle.observed_restored"));
    }

    [Fact]
    public async Task ObserveKeepsTheJournalWhenATargetStateIsUnknown()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Ethernet", enabled: true);
        var switcher = new FakeSwitcher(catalog);
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        await coordinator.DisconnectAsync();
        var callsAfterDisconnect = switcher.Calls.Count;

        adapter.EnabledState = AdapterEnabledState.Unknown;
        var observation = await catalog.EnumerateAsync();

        var result = coordinator.Observe(observation);

        Assert.Equal(ToggleState.Disconnected, result.State);
        Assert.Equal("state_unknown", result.Detail);
        Assert.True(journal.Exists);
        Assert.Equal(callsAfterDisconnect, switcher.Calls.Count);
        Assert.True(log.Contains("toggle.state_unknown"));
        Assert.False(log.Contains("toggle.observed_restored"));
    }

    [Fact]
    public async Task ForceEnableAllFailsClosedWhenObservationIsIncomplete()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog { Completeness = AdapterEnumerationCompleteness.InterfacesOnly };
        var adapter = catalog.Add("Ethernet", enabled: false);
        var switcher = new FakeSwitcher(catalog);
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);
        WriteJournal(journal, adapter);

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        var result = await coordinator.ForceEnableAllAsync();

        Assert.Equal(ToggleOutcome.UnexpectedFailure, result.Outcome);
        Assert.Equal(ToggleState.Faulted, result.State);
        Assert.Equal("observation_incomplete", result.Detail);
        Assert.False(adapter.Enabled);
        Assert.Empty(switcher.Calls);
        Assert.True(journal.Exists);
    }

    [Fact]
    public async Task ForceEnableAllFailsClosedWhenAnIncludedStateIsUnknown()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Ethernet", enabled: false);
        adapter.EnabledState = AdapterEnabledState.Unknown;
        var switcher = new FakeSwitcher(catalog);
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);
        WriteJournal(journal, adapter);

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        var result = await coordinator.ForceEnableAllAsync();

        Assert.Equal(ToggleOutcome.UnexpectedFailure, result.Outcome);
        Assert.Equal(ToggleState.Faulted, result.State);
        Assert.Equal("state_unknown", result.Detail);
        Assert.Empty(switcher.Calls);
        Assert.True(journal.Exists);
        Assert.True(log.Contains("toggle.state_unknown"));
    }

    [Fact]
    public async Task ForceEnableAllDoesNotReportNothingToDoWhenObservationIsIncomplete()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog { Completeness = AdapterEnumerationCompleteness.InterfacesOnly };
        catalog.Add("Ethernet", enabled: true);
        var switcher = new FakeSwitcher(catalog);
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        var result = await coordinator.ForceEnableAllAsync();

        Assert.Equal(ToggleOutcome.UnexpectedFailure, result.Outcome);
        Assert.Equal(ToggleState.Faulted, result.State);
        Assert.Empty(switcher.Calls);
        Assert.False(journal.Exists);
    }

    [Fact]
    public async Task RollbackKeepsTheJournalWhenVerificationObservationIsIncomplete()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        var first = catalog.Add("A", enabled: true);
        catalog.Add("B", enabled: true);
        var switcher = new FakeSwitcher(catalog)
        {
            AppliesOnSuccess = false,
            Behaviour = (target, enabled) =>
            {
                if (target.ConnectionName == "B")
                {
                    return Rejected;
                }

                if (!enabled)
                {
                    first.Enabled = false;
                    return Success;
                }

                first.Enabled = true;
                catalog.Completeness = AdapterEnumerationCompleteness.InterfacesOnly;
                return Success;
            },
        };
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        var result = await coordinator.DisconnectAsync();

        Assert.Equal(ToggleOutcome.PartialFailure, result.Outcome);
        Assert.Equal(ToggleState.Faulted, result.State);
        Assert.True(first.Enabled);
        Assert.True(journal.Exists);
    }

    [Fact]
    public async Task ForceEnableAllKeepsTheJournalWhenRecordedVerificationIsIncomplete()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Ethernet", enabled: false);
        var switcher = new FakeSwitcher(catalog)
        {
            Behaviour = (_, _) =>
            {
                catalog.Completeness = AdapterEnumerationCompleteness.InterfacesOnly;
                return Success;
            },
        };
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);
        WriteJournal(journal, adapter);

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        var result = await coordinator.ForceEnableAllAsync();

        Assert.Equal(ToggleOutcome.PartialFailure, result.Outcome);
        Assert.Equal(ToggleState.Faulted, result.State);
        Assert.Equal("observation_incomplete", result.Detail);
        Assert.True(journal.Exists);
    }

    [Fact]
    public async Task ReconnectEnablesAJournalRecordedAdapterTheClassifierNowExcludes()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Ethernet", enabled: false);
        var switcher = new FakeSwitcher(catalog);
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);
        WriteJournal(journal, adapter);

        // A driver update can add a virtual-description marker after the
        // journal was written. Recovery must not re-classify and skip it.
        adapter.Classification = AdapterClassification.Exclude(ExclusionReason.VirtualDescription);

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        var result = await coordinator.ReconnectAsync();

        Assert.Equal(ToggleOutcome.Completed, result.Outcome);
        Assert.True(adapter.Enabled);
        Assert.False(journal.Exists);
        var call = Assert.Single(switcher.Calls);
        Assert.Equal("Ethernet", call.ConnectionName);
        Assert.True(call.Enabled);
    }

    [Fact]
    public async Task StartupRecoveryEnablesAJournalRecordedAdapterTheClassifierNowExcludes()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Ethernet", enabled: false);
        var switcher = new FakeSwitcher(catalog);
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);
        WriteJournal(journal, adapter);
        adapter.Classification = AdapterClassification.Exclude(ExclusionReason.VirtualDescription);

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        var result = await coordinator.RecoverOnStartupAsync();

        Assert.Equal(ToggleOutcome.Completed, result.Outcome);
        Assert.True(adapter.Enabled);
        Assert.False(journal.Exists);
        Assert.Single(switcher.Calls);
    }

    [Fact]
    public async Task ReconnectRejectsAJournalEntryWhosePnpDeviceIdChanged()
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
                    new JournalEntry(@"PCI\VEN_STALE", adapter.InterfaceId, adapter.ConnectionName, WasEnabled: true),
                }));

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        var result = await coordinator.ReconnectAsync();

        Assert.Equal(ToggleOutcome.PartialFailure, result.Outcome);
        Assert.Equal(ToggleState.Faulted, result.State);
        Assert.Equal("pnp_mismatch", result.Detail);
        Assert.False(adapter.Enabled);
        Assert.Empty(switcher.Calls);
        Assert.True(journal.Exists);
        Assert.True(log.Contains("toggle.restore_pnp_mismatch"));
    }

    [Fact]
    public async Task StartupRecoveryRejectsAJournalEntryWhosePnpDeviceIdChanged()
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
                    new JournalEntry(@"PCI\VEN_STALE", adapter.InterfaceId, adapter.ConnectionName, WasEnabled: true),
                }));

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        var result = await coordinator.RecoverOnStartupAsync();

        Assert.Equal(ToggleOutcome.PartialFailure, result.Outcome);
        Assert.Equal(ToggleState.Faulted, result.State);
        Assert.Equal("pnp_mismatch", result.Detail);
        Assert.False(adapter.Enabled);
        Assert.Empty(switcher.Calls);
        Assert.True(journal.Exists);
        Assert.True(log.Contains("toggle.restore_pnp_mismatch"));
    }

    [Fact]
    public async Task ReconnectUsesLiveConnectionNameAndPnpFromTheSnapshot()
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
                    new JournalEntry(null, adapter.InterfaceId, "Old connection name", WasEnabled: true),
                }));

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        var result = await coordinator.ReconnectAsync();

        Assert.Equal(ToggleOutcome.Completed, result.Outcome);
        Assert.True(adapter.Enabled);
        Assert.False(journal.Exists);
        var call = Assert.Single(switcher.Calls);
        Assert.Equal("Ethernet", call.ConnectionName);
        Assert.True(call.Enabled);
    }

    [Fact]
    public async Task ObserveKeepsTheJournalWhenAPnpDeviceIdMismatches()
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
                    new JournalEntry(@"PCI\VEN_STALE", adapter.InterfaceId, adapter.ConnectionName, WasEnabled: true),
                }));

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);
        var observation = await catalog.EnumerateAsync();

        var result = coordinator.Observe(observation);

        Assert.Equal(ToggleOutcome.NothingToDo, result.Outcome);
        Assert.Equal("pnp_mismatch", result.Detail);
        Assert.True(journal.Exists);
        Assert.True(log.Contains("toggle.restore_pnp_mismatch"));
        Assert.False(log.Contains("toggle.observed_restored"));
    }

    [Fact]
    public async Task ForceEnableAllRejectsAJournalEntryWhosePnpDeviceIdChanged()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Ethernet", enabled: true);
        var switcher = new FakeSwitcher(catalog);
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);
        journal.Write(
            StateDocument.CreateDisconnected(
                "2026-12-06T00:00:00.000Z",
                new[]
                {
                    new JournalEntry(@"PCI\VEN_STALE", adapter.InterfaceId, adapter.ConnectionName, WasEnabled: true),
                }));

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        var result = await coordinator.ForceEnableAllAsync();

        Assert.Equal(ToggleOutcome.PartialFailure, result.Outcome);
        Assert.Equal(ToggleState.Faulted, result.State);
        Assert.Equal("pnp_mismatch", result.Detail);
        Assert.Empty(switcher.Calls);
        Assert.True(journal.Exists);
        Assert.True(log.Contains("toggle.verify_pnp_mismatch"));
    }

    [Fact]
    public async Task VersionAdvancesWhenASwitchStarts()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        catalog.Add("Ethernet", enabled: true);
        var switcher = new FakeSwitcher(catalog);
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        var before = coordinator.Version;
        await coordinator.DisconnectAsync();

        Assert.True(coordinator.Version > before);
    }

    [Fact]
    public async Task ObserveRejectsASnapshotTakenBeforeASwitchStarted()
    {
        // A slow refresh captures the version, then a switch writes a journal.
        // The snapshot it finally returns predates that journal and must not
        // reconcile it: the journal survives and the state stays disconnected.
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Ethernet", enabled: true);
        var switcher = new FakeSwitcher(catalog);
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        var staleVersion = coordinator.Version;

        var disconnected = await coordinator.DisconnectAsync();
        Assert.Equal(ToggleState.Disconnected, disconnected.State);
        Assert.True(journal.Exists);

        adapter.Enabled = true;
        var observation = await catalog.EnumerateAsync();

        var stale = coordinator.Observe(observation, staleVersion);

        Assert.Equal(ToggleOutcome.NothingToDo, stale.Outcome);
        Assert.Equal("stale", stale.Detail);
        Assert.True(journal.Exists);
        Assert.Equal(ToggleState.Disconnected, coordinator.State);
        Assert.False(log.Contains("toggle.observed_restored"));

        var fresh = coordinator.Observe(observation, coordinator.Version);

        Assert.Equal(ToggleState.Connected, fresh.State);
        Assert.False(journal.Exists);
    }

    [Fact]
    public async Task IncompleteObservationWarningsAreThrottledAndResetByACompleteOne()
    {
        var time = new ManualTimeProvider();
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Ethernet", enabled: true);
        var switcher = new FakeSwitcher(catalog);
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);
        WriteJournal(journal, adapter);

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log, timeProvider: time);

        catalog.Completeness = AdapterEnumerationCompleteness.InterfacesOnly;
        var incomplete = await catalog.EnumerateAsync();

        coordinator.Observe(incomplete);
        coordinator.Observe(incomplete);
        Assert.Equal(1, Count(log, "toggle.observation_incomplete"));

        time.Advance(TimeSpan.FromMinutes(5));
        coordinator.Observe(incomplete);
        Assert.Equal(2, Count(log, "toggle.observation_incomplete"));

        catalog.Completeness = AdapterEnumerationCompleteness.Complete;
        var complete = await catalog.EnumerateAsync();
        coordinator.Observe(complete);
        Assert.False(journal.Exists);

        WriteJournal(journal, adapter);
        catalog.Completeness = AdapterEnumerationCompleteness.InterfacesOnly;
        var incompleteAgain = await catalog.EnumerateAsync();
        coordinator.Observe(incompleteAgain);
        Assert.Equal(3, Count(log, "toggle.observation_incomplete"));
    }

    [Fact]
    public async Task UnknownStateWarningsAreThrottledAndResetByACompleteObservation()
    {
        var time = new ManualTimeProvider();
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Ethernet", enabled: true);
        var switcher = new FakeSwitcher(catalog);
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);
        WriteJournal(journal, adapter);

        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log, timeProvider: time);

        adapter.EnabledState = AdapterEnabledState.Unknown;
        var unknown = await catalog.EnumerateAsync();

        coordinator.Observe(unknown);
        coordinator.Observe(unknown);
        Assert.Equal(1, Count(log, "toggle.state_unknown"));

        time.Advance(TimeSpan.FromMinutes(5));
        coordinator.Observe(unknown);
        Assert.Equal(2, Count(log, "toggle.state_unknown"));

        adapter.EnabledState = AdapterEnabledState.Enabled;
        var complete = await catalog.EnumerateAsync();
        coordinator.Observe(complete);

        WriteJournal(journal, adapter);
        adapter.EnabledState = AdapterEnabledState.Unknown;
        var unknownAgain = await catalog.EnumerateAsync();
        coordinator.Observe(unknownAgain);
        Assert.Equal(3, Count(log, "toggle.state_unknown"));
    }

    [Fact]
    public async Task DisposeDuringAnInFlightSwitchLetsItFinishAndRejectsNewRequests()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Ethernet", enabled: true);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var switcher = new FakeSwitcher(catalog) { Delay = release.Task };
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);
        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        var inFlight = coordinator.DisconnectAsync();
        Assert.Single(switcher.Calls);

        await Task.Run(coordinator.Dispose).WaitAsync(TimeSpan.FromSeconds(5));

        var rejected = await coordinator.DisconnectAsync();
        var observed = coordinator.Observe(catalog.Snapshot());

        Assert.Equal(ToggleOutcome.Busy, rejected.Outcome);
        Assert.Equal(ToggleOutcome.Busy, observed.Outcome);

        release.SetResult();
        var result = await inFlight.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(ToggleOutcome.Completed, result.Outcome);
        Assert.Equal(ToggleState.Disconnected, result.State);
        Assert.False(adapter.Enabled);
        Assert.True(journal.Exists);
        Assert.Single(switcher.Calls);
    }

    [Fact]
    public async Task RequestsAfterDisposeAreRejectedWithoutTouchingStateOrJournal()
    {
        using var directory = new TemporaryDirectory();
        var log = new RecordingLog();
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Ethernet", enabled: true);
        var switcher = new FakeSwitcher(catalog);
        var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);
        using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

        var disconnect = await coordinator.DisconnectAsync();
        Assert.Equal(ToggleOutcome.Completed, disconnect.Outcome);
        var switchCalls = switcher.Calls.Count;
        var events = log.Events.Count;

        // Make the journal stale from Observe's point of view, so an observation
        // that ran after disposal would clear it and log observed_restored.
        adapter.Enabled = true;
        coordinator.Dispose();

        var results = new[]
        {
            await coordinator.DisconnectAsync(),
            await coordinator.ReconnectAsync(),
            await coordinator.ToggleAsync(),
            await coordinator.ForceEnableAllAsync(),
            await coordinator.RecoverOnStartupAsync(),
            coordinator.Observe(catalog.Snapshot()),
        };

        Assert.All(results, result =>
        {
            Assert.Equal(ToggleOutcome.Busy, result.Outcome);
            Assert.Equal(ToggleState.Disconnected, result.State);
        });
        Assert.True(adapter.Enabled);
        Assert.True(journal.Exists);
        Assert.Equal(switchCalls, switcher.Calls.Count);
        Assert.Equal(events, log.Events.Count);

        coordinator.Dispose();
    }

    [Fact]
    public async Task ConcurrentRequestsAndDisposeNeverThrow()
    {
        for (var round = 0; round < 10; round++)
        {
            using var directory = new TemporaryDirectory();
            var log = new RecordingLog();
            var catalog = new FakeCatalog();
            catalog.Add("Ethernet", enabled: true);
            var switcher = new FakeSwitcher(catalog);
            var journal = new StateJournal(Path.Combine(directory.Path, "state.json"), log);
            var coordinator = new ToggleCoordinator(catalog, switcher, journal, log);

            var requests = Enumerable.Range(0, 6)
                .Select(_ => Task.Run(async () =>
                {
                    await Task.Yield();
                    return await coordinator.DisconnectAsync().ConfigureAwait(false);
                }))
                .ToArray();

            coordinator.Dispose();
            var results = await Task.WhenAll(requests).WaitAsync(TimeSpan.FromSeconds(10));

            Assert.All(results, result => Assert.Contains(
                result.Outcome,
                new[] { ToggleOutcome.Busy, ToggleOutcome.Completed, ToggleOutcome.NothingToDo }));

            var afterDispose = await coordinator.DisconnectAsync();
            Assert.Equal(ToggleOutcome.Busy, afterDispose.Outcome);
            coordinator.Dispose();
        }
    }

    private static int Count(RecordingLog log, string eventName) =>
        log.Events.Count(name => string.Equals(name, eventName, StringComparison.Ordinal));

    private static void WriteJournal(StateJournal journal, MutableAdapter adapter) =>
        journal.Write(
            StateDocument.CreateDisconnected(
                "2026-12-27T00:00:00.000Z",
                new[]
                {
                    new JournalEntry(adapter.PnpDeviceId, adapter.InterfaceId, adapter.ConnectionName, WasEnabled: true),
                }));

    private sealed class RemoteProbe : ISessionProbe
    {
        public bool IsRemoteSession { get; set; }
    }
}
