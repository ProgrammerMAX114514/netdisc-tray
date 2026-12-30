// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NetDisc.Core.Adapters;
using NetDisc.Core.Processes;
using NetDisc.Core.Switching;
using Xunit;

namespace NetDisc.Core.Tests;

/// <summary>
/// Covers the command the switcher builds and how it classifies the outcome. No
/// real process is started: the runner is a double, and the adapter catalog is
/// in memory.
/// </summary>
public sealed class NetshAdapterSwitcherTests
{
    private static readonly string NetshPath = Path.Combine(Environment.SystemDirectory, "netsh.exe");
    private static readonly string PnpUtilPath = Path.Combine(Environment.SystemDirectory, "pnputil.exe");

    [Fact]
    public async Task SendsTheAdapterNameAsOneArgumentWithoutConcatenation()
    {
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Local Area Connection", enabled: true);
        var runner = new FakeProcessRunner(catalog);
        var log = new RecordingLog();

        var result = await CreateSwitcher(runner, catalog, log)
            .SetEnabledAsync(SwitchTarget.From(adapter.ToSnapshot()), enabled: false);

        Assert.True(result.Succeeded);
        var call = Assert.Single(runner.Calls);
        Assert.True(Path.IsPathFullyQualified(call.FileName));
        Assert.Equal(NetshPath, call.FileName);
        Assert.Equal(
            ["interface", "set", "interface", "name=Local Area Connection", "admin=disabled"],
            call.Arguments);
        Assert.False(adapter.Enabled);
    }

    [Fact]
    public async Task RejectsAConnectionNameContainingAControlCharacter()
    {
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("bad\tname", enabled: true);
        var runner = new FakeProcessRunner(catalog);

        var result = await CreateSwitcher(runner, catalog, new RecordingLog())
            .SetEnabledAsync(SwitchTarget.From(adapter.ToSnapshot()), enabled: false);

        Assert.Equal(SwitchOutcome.NameRejected, result.Outcome);
        Assert.Empty(runner.Calls);
        Assert.True(adapter.Enabled);
    }

    [Fact]
    public async Task RejectsAConnectionNameContainingAQuote()
    {
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("name\"with quote", enabled: true);
        var runner = new FakeProcessRunner(catalog);

        var result = await CreateSwitcher(runner, catalog, new RecordingLog())
            .SetEnabledAsync(SwitchTarget.From(adapter.ToSnapshot()), enabled: false);

        Assert.Equal(SwitchOutcome.NameRejected, result.Outcome);
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task ReportsAdapterNotFoundWhenTheAdapterIsGone()
    {
        var catalog = new FakeCatalog();
        var runner = new FakeProcessRunner(catalog);
        var target = new SwitchTarget("{MISSING}", "Ethernet", @"PCI\VEN_0000&DEV_0000");

        var result = await CreateSwitcher(runner, catalog, new RecordingLog())
            .SetEnabledAsync(target, enabled: false);

        Assert.Equal(SwitchOutcome.AdapterNotFound, result.Outcome);
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task SkipsTheCommandWhenTheAdapterIsAlreadyInTheRequestedState()
    {
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Ethernet", enabled: false);
        var runner = new FakeProcessRunner(catalog);

        var result = await CreateSwitcher(runner, catalog, new RecordingLog())
            .SetEnabledAsync(SwitchTarget.From(adapter.ToSnapshot()), enabled: false);

        Assert.Equal(SwitchOutcome.AlreadyInDesiredState, result.Outcome);
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task ReportsCommandFailedOnANonZeroExitCode()
    {
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Ethernet", enabled: true);
        var runner = new FakeProcessRunner(catalog)
        {
            Result = new ProcessResult(1, "The requested operation requires elevation.", string.Empty, TimedOut: false),
            AppliesStateChange = false,
        };

        var result = await CreateSwitcher(runner, catalog, new RecordingLog())
            .SetEnabledAsync(SwitchTarget.From(adapter.ToSnapshot()), enabled: false);

        Assert.Equal(SwitchOutcome.CommandFailed, result.Outcome);
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("elevation", result.Detail, System.StringComparison.Ordinal);
        Assert.True(adapter.Enabled);
    }

    [Fact]
    public async Task ReportsTimeoutInsteadOfAFailedCommand()
    {
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Ethernet", enabled: true);
        var runner = new FakeProcessRunner(catalog)
        {
            Result = new ProcessResult(-1, string.Empty, string.Empty, TimedOut: true),
            AppliesStateChange = false,
        };

        var result = await CreateSwitcher(runner, catalog, new RecordingLog())
            .SetEnabledAsync(SwitchTarget.From(adapter.ToSnapshot()), enabled: false);

        Assert.Equal(SwitchOutcome.TimedOut, result.Outcome);
    }

    [Fact]
    public async Task FallsBackToTheInterfaceIdWhenThePnpIdChanged()
    {
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Ethernet", enabled: true);
        var target = new SwitchTarget(adapter.InterfaceId, "Ethernet", @"PCI\VEN_FFFF&DEV_FFFF");
        var runner = new FakeProcessRunner(catalog);

        var result = await CreateSwitcher(runner, catalog, new RecordingLog())
            .SetEnabledAsync(target, enabled: false);

        Assert.True(result.Succeeded);
        Assert.False(adapter.Enabled);
    }

    [Fact]
    public async Task FallsBackToPnpUtilWhenNetshRejectsAnEnable()
    {
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Ethernet", enabled: false);
        var runner = new FakeProcessRunner(catalog)
        {
            Behaviour = (fileName, _) =>
            {
                if (fileName == NetshPath)
                {
                    return new ProcessResult(1, "The network connection does not exist.", string.Empty, TimedOut: false);
                }

                adapter.Enabled = true;
                return new ProcessResult(0, string.Empty, string.Empty, TimedOut: false);
            },
        };
        var log = new RecordingLog();

        var result = await CreateSwitcher(runner, catalog, log)
            .SetEnabledAsync(SwitchTarget.From(adapter.ToSnapshot()), enabled: true);

        Assert.Equal(SwitchOutcome.Succeeded, result.Outcome);
        Assert.True(adapter.Enabled);
        Assert.Equal(2, runner.Calls.Count);
        Assert.Equal(NetshPath, runner.Calls[0].FileName);
        Assert.Equal(PnpUtilPath, runner.Calls[1].FileName);
        Assert.Equal(["/enable-device", adapter.PnpDeviceId], runner.Calls[1].Arguments);
        Assert.True(log.Contains("adapter.enable_fallback"));
        Assert.True(log.Contains("adapter.switched"));
    }

    [Fact]
    public async Task ReportsTheNetshFailureWhenTheFallbackAlsoFails()
    {
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Ethernet", enabled: false);
        var runner = new FakeProcessRunner(catalog)
        {
            Behaviour = (fileName, _) => fileName == NetshPath
                ? new ProcessResult(1, "The network connection does not exist.", string.Empty, TimedOut: false)
                : new ProcessResult(2, "Access is denied.", string.Empty, TimedOut: false),
        };

        var result = await CreateSwitcher(runner, catalog, new RecordingLog())
            .SetEnabledAsync(SwitchTarget.From(adapter.ToSnapshot()), enabled: true);

        Assert.Equal(SwitchOutcome.CommandFailed, result.Outcome);
        Assert.Equal(1, result.ExitCode);
        Assert.False(adapter.Enabled);
        Assert.Equal(2, runner.Calls.Count);
    }

    [Fact]
    public async Task DoesNotFallBackToPnpUtilWhenDisabling()
    {
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Ethernet", enabled: true);
        var runner = new FakeProcessRunner(catalog)
        {
            Result = new ProcessResult(1, "rejected", string.Empty, TimedOut: false),
            AppliesStateChange = false,
        };

        var result = await CreateSwitcher(runner, catalog, new RecordingLog())
            .SetEnabledAsync(SwitchTarget.From(adapter.ToSnapshot()), enabled: false);

        Assert.Equal(SwitchOutcome.CommandFailed, result.Outcome);
        Assert.Single(runner.Calls);
        Assert.True(adapter.Enabled);
    }

    [Fact]
    public async Task DoesNotFallBackWhenTheLiveSnapshotHasNoPnpDeviceId()
    {
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Ethernet", enabled: false, pnpDeviceId: string.Empty);
        var target = new SwitchTarget(adapter.InterfaceId, adapter.ConnectionName, @"PCI\VEN_STALE");
        var runner = new FakeProcessRunner(catalog)
        {
            Result = new ProcessResult(1, "The network connection does not exist.", string.Empty, TimedOut: false),
            AppliesStateChange = false,
        };

        var result = await CreateSwitcher(runner, catalog, new RecordingLog())
            .SetEnabledAsync(target, enabled: true);

        Assert.Equal(SwitchOutcome.CommandFailed, result.Outcome);
        Assert.Single(runner.Calls);
        Assert.Equal(NetshPath, runner.Calls[0].FileName);
    }

    [Fact]
    public async Task FallsBackToTheLiveSnapshotPnpIdWhenTheTargetCarriesADifferentOne()
    {
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Ethernet", enabled: false);
        var target = new SwitchTarget(adapter.InterfaceId, adapter.ConnectionName, @"PCI\VEN_STALE");
        var runner = new FakeProcessRunner(catalog)
        {
            Behaviour = (fileName, _) =>
            {
                if (fileName == NetshPath)
                {
                    return new ProcessResult(1, "The network connection does not exist.", string.Empty, TimedOut: false);
                }

                adapter.Enabled = true;
                return new ProcessResult(0, string.Empty, string.Empty, TimedOut: false);
            },
        };

        var result = await CreateSwitcher(runner, catalog, new RecordingLog())
            .SetEnabledAsync(target, enabled: true);

        Assert.Equal(SwitchOutcome.Succeeded, result.Outcome);
        Assert.Equal(2, runner.Calls.Count);
        Assert.Equal(PnpUtilPath, runner.Calls[1].FileName);
        Assert.Equal(["/enable-device", adapter.PnpDeviceId], runner.Calls[1].Arguments);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DoesNotActOnAnIncompleteObservation(bool enabled)
    {
        var catalog = new FakeCatalog
        {
            Completeness = AdapterEnumerationCompleteness.InterfacesOnly,
            EnumerationError = "InvalidOperationException",
        };
        var adapter = catalog.Add("Ethernet", enabled: !enabled);
        var runner = new FakeProcessRunner(catalog);
        var log = new RecordingLog();

        var result = await CreateSwitcher(runner, catalog, log)
            .SetEnabledAsync(SwitchTarget.From(adapter.ToSnapshot()), enabled);

        Assert.Equal(SwitchOutcome.StateNotObserved, result.Outcome);
        Assert.Equal("observation_incomplete", result.Detail);
        Assert.Empty(runner.Calls);
        Assert.Equal(!enabled, adapter.Enabled);
        Assert.True(log.Contains("adapter.observation_incomplete"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DoesNotActOnOrReportAlreadyInDesiredStateForAnUnknownState(bool enabled)
    {
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Ethernet", enabled: !enabled);
        adapter.EnabledState = AdapterEnabledState.Unknown;
        var runner = new FakeProcessRunner(catalog);
        var log = new RecordingLog();

        var result = await CreateSwitcher(runner, catalog, log)
            .SetEnabledAsync(SwitchTarget.From(adapter.ToSnapshot()), enabled);

        Assert.Equal(SwitchOutcome.StateNotObserved, result.Outcome);
        Assert.Equal("state_unknown", result.Detail);
        Assert.Empty(runner.Calls);
        Assert.Equal(AdapterEnabledState.Unknown, adapter.EnabledState);
        Assert.True(log.Contains("adapter.state_unknown"));
    }

    [Fact]
    public async Task DoesNotTreatAnUnknownStateAsObservedAfterTheCommand()
    {
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Ethernet", enabled: true);
        var runner = new FakeProcessRunner(catalog)
        {
            AppliesStateChange = false,
            Behaviour = (_, _) =>
            {
                adapter.EnabledState = AdapterEnabledState.Unknown;
                return new ProcessResult(0, string.Empty, string.Empty, TimedOut: false);
            },
        };
        var switcher = new NetshAdapterSwitcher(
            runner,
            catalog,
            new RecordingLog(),
            TimeSpan.FromMilliseconds(80),
            TimeSpan.FromMilliseconds(10));

        var result = await switcher.SetEnabledAsync(SwitchTarget.From(adapter.ToSnapshot()), enabled: false);

        Assert.Equal(SwitchOutcome.StateNotObserved, result.Outcome);
        Assert.Equal("state_unknown", result.Detail);
        Assert.Single(runner.Calls);
    }

    [Fact]
    public async Task DoesNotTreatAnIncompleteObservationAsObservedAfterTheCommand()
    {
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Ethernet", enabled: true);
        var runner = new FakeProcessRunner(catalog)
        {
            AppliesStateChange = false,
            Behaviour = (_, _) =>
            {
                adapter.EnabledState = AdapterEnabledState.Disabled;
                catalog.Completeness = AdapterEnumerationCompleteness.InterfacesOnly;
                catalog.EnumerationError = "InvalidOperationException";
                return new ProcessResult(0, string.Empty, string.Empty, TimedOut: false);
            },
        };
        var switcher = new NetshAdapterSwitcher(
            runner,
            catalog,
            new RecordingLog(),
            TimeSpan.FromMilliseconds(80),
            TimeSpan.FromMilliseconds(10));

        var result = await switcher.SetEnabledAsync(SwitchTarget.From(adapter.ToSnapshot()), enabled: false);

        Assert.Equal(SwitchOutcome.StateNotObserved, result.Outcome);
        Assert.Equal("observation_incomplete", result.Detail);
        Assert.Single(runner.Calls);
    }

    [Fact]
    public async Task ReportsNoDetailWhenTheStateStaysKnownButUnchanged()
    {
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Ethernet", enabled: true);
        var runner = new FakeProcessRunner(catalog)
        {
            AppliesStateChange = false,
        };
        var switcher = new NetshAdapterSwitcher(
            runner,
            catalog,
            new RecordingLog(),
            TimeSpan.FromMilliseconds(80),
            TimeSpan.FromMilliseconds(10));

        var result = await switcher.SetEnabledAsync(SwitchTarget.From(adapter.ToSnapshot()), enabled: false);

        Assert.Equal(SwitchOutcome.StateNotObserved, result.Outcome);
        Assert.Null(result.Detail);
        Assert.Single(runner.Calls);
        Assert.True(adapter.Enabled);
    }

    [Fact]
    public async Task ClassifiesAnIncompleteObservationAfterTheFallbackToo()
    {
        var catalog = new FakeCatalog();
        var adapter = catalog.Add("Ethernet", enabled: false);
        var runner = new FakeProcessRunner(catalog)
        {
            AppliesStateChange = false,
            Behaviour = (fileName, _) =>
            {
                if (fileName == NetshPath)
                {
                    return new ProcessResult(0, string.Empty, string.Empty, TimedOut: false);
                }

                catalog.Completeness = AdapterEnumerationCompleteness.InterfacesOnly;
                catalog.EnumerationError = "InvalidOperationException";
                return new ProcessResult(0, string.Empty, string.Empty, TimedOut: false);
            },
        };
        var log = new RecordingLog();
        var switcher = new NetshAdapterSwitcher(
            runner,
            catalog,
            log,
            TimeSpan.FromMilliseconds(80),
            TimeSpan.FromMilliseconds(10));

        var result = await switcher.SetEnabledAsync(SwitchTarget.From(adapter.ToSnapshot()), enabled: true);

        // Both attempts fail to observe the new state; the netsh result is the
        // one reported, and the fallback wait still classified its own timeout
        // from the incomplete observation rather than a bare null.
        Assert.Equal(SwitchOutcome.StateNotObserved, result.Outcome);
        Assert.Null(result.Detail);
        Assert.Equal(2, runner.Calls.Count);
        Assert.True(log.Contains("adapter.state_not_observed"));
        Assert.True(log.Contains("adapter.fallback_state_not_observed"));
    }

    private static NetshAdapterSwitcher CreateSwitcher(
        IProcessRunner runner,
        IAdapterCatalog catalog,
        RecordingLog log) => new(runner, catalog, log);
}
