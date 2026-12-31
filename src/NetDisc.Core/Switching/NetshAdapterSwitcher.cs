// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NetDisc.Core.Adapters;
using NetDisc.Core.Logging;
using NetDisc.Core.Processes;

namespace NetDisc.Core.Switching;

/// <summary>
/// Switches adapters with <c>netsh interface set interface name=... admin=...</c>
/// and verifies the outcome by reading the device state again. An enable that
/// netsh rejects or does not achieve falls back to <c>pnputil /enable-device</c>.
/// </summary>
/// <remarks>
/// The exit code is not treated as the result. A command can report success while
/// the device stays in its previous state, and it can report failure after the
/// change already happened. The adapter is first resolved again by PnP device id,
/// so a connection renamed since the target was chosen is still found. An
/// adapter whose enablement state is unknown, or an observation that could not
/// read the WMI device view, is never turned into success: the call returns
/// <see cref="SwitchOutcome.StateNotObserved"/> without running a command.
/// </remarks>
public sealed class NetshAdapterSwitcher : IAdapterSwitcher
{
    /// <summary>Detail used when the device view was not complete enough to act on.</summary>
    internal const string ObservationIncompleteDetail = "observation_incomplete";

    /// <summary>Detail used when the target adapter's enablement state is unknown.</summary>
    internal const string StateUnknownDetail = "state_unknown";

    private static readonly string NetshExecutable =
        Path.Combine(Environment.SystemDirectory, "netsh.exe");

    private static readonly string PnpUtilExecutable =
        Path.Combine(Environment.SystemDirectory, "pnputil.exe");
    private const int MaxDetailLength = 200;

    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan DefaultObservationTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DefaultObservationInterval = TimeSpan.FromMilliseconds(500);

    private readonly IProcessRunner _runner;
    private readonly IAdapterCatalog _catalog;
    private readonly IAppLog _log;
    private readonly TimeSpan _observationTimeout;
    private readonly TimeSpan _observationInterval;

    /// <summary>Creates a switcher that runs commands through <paramref name="runner"/>.</summary>
    public NetshAdapterSwitcher(IProcessRunner runner, IAdapterCatalog catalog, IAppLog log)
        : this(runner, catalog, log, DefaultObservationTimeout, DefaultObservationInterval)
    {
    }

    internal NetshAdapterSwitcher(
        IProcessRunner runner,
        IAdapterCatalog catalog,
        IAppLog log,
        TimeSpan observationTimeout,
        TimeSpan observationInterval)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _log = log ?? throw new ArgumentNullException(nameof(log));

        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(observationTimeout, TimeSpan.Zero, nameof(observationTimeout));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(observationInterval, TimeSpan.Zero, nameof(observationInterval));

        _observationTimeout = observationTimeout;
        _observationInterval = observationInterval;
    }

    /// <inheritdoc />
    public async Task<SwitchResult> SetEnabledAsync(
        SwitchTarget target,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);

        var observation = await _catalog.EnumerateAsync(cancellationToken).ConfigureAwait(false);

        if (!observation.IsComplete)
        {
            _log.LogWarning("adapter.observation_incomplete", ("name", target.ConnectionName));
            return new SwitchResult(SwitchOutcome.StateNotObserved, null, ObservationIncompleteDetail);
        }

        var snapshot = FindSnapshot(observation.Snapshots, target);

        if (snapshot is null)
        {
            return new SwitchResult(SwitchOutcome.AdapterNotFound, null, null);
        }

        if (snapshot.EnabledState == AdapterEnabledState.Unknown)
        {
            _log.LogWarning("adapter.state_unknown", ("name", target.ConnectionName));
            return new SwitchResult(SwitchOutcome.StateNotObserved, null, StateUnknownDetail);
        }

        if ((snapshot.EnabledState == AdapterEnabledState.Enabled) == enabled)
        {
            return new SwitchResult(SwitchOutcome.AlreadyInDesiredState, null, null);
        }

        var connectionName = snapshot.Facts.ConnectionName;

        if (!IsSafeConnectionName(connectionName))
        {
            return new SwitchResult(
                SwitchOutcome.NameRejected,
                null,
                "connection name is empty or contains a control character or a quote");
        }

        var pnpDeviceId = snapshot.Facts.PnpDeviceId;
        var netsh = await RunNetshAsync(target, connectionName, enabled, cancellationToken).ConfigureAwait(false);

        if (netsh.Succeeded || !enabled || string.IsNullOrWhiteSpace(pnpDeviceId))
        {
            return netsh;
        }

        // netsh addresses the connection as it appears in the network stack.
        // When a device has been disabled, the connection can disappear and
        // netsh answers that it does not exist, so the enable never reaches
        // the adapter. pnputil /enable-device acts on the device node instead
        // and works for a disabled device. Only an enable has this fallback:
        // an adapter that cannot be disabled stays as it is, and the journal
        // record of it is still accurate.
        _log.LogWarning(
            "adapter.enable_fallback",
            ("name", connectionName),
            ("outcome", netsh.Outcome.ToString()));

        var fallback = await EnableWithPnpUtilAsync(target, pnpDeviceId, cancellationToken).ConfigureAwait(false);

        return fallback.Succeeded ? fallback : netsh;
    }

    private async Task<SwitchResult> RunNetshAsync(
        SwitchTarget target,
        string connectionName,
        bool enabled,
        CancellationToken cancellationToken)
    {
        var arguments = new[]
        {
            "interface",
            "set",
            "interface",
            "name=" + connectionName,
            enabled ? "admin=enabled" : "admin=disabled",
        };

        _log.LogInfo("adapter.command", ("name", connectionName), ("enabled", enabled));

        ProcessResult result;

        try
        {
            result = await _runner
                .RunAsync(NetshExecutable, arguments, CommandTimeout, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Win32Exception exception)
        {
            _log.LogError("adapter.command_failed", exception, ("name", connectionName));
            return new SwitchResult(SwitchOutcome.CommandFailed, null, exception.GetType().Name);
        }

        if (result.TimedOut)
        {
            _log.LogWarning("adapter.timeout", ("name", connectionName), ("enabled", enabled));
            return new SwitchResult(SwitchOutcome.TimedOut, null, null);
        }

        if (result.ExitCode != 0)
        {
            var detail = FirstLine(result.StandardOutput, result.StandardError);
            _log.LogWarning(
                "adapter.rejected",
                ("name", connectionName),
                ("exit", result.ExitCode),
                ("detail", detail));
            return new SwitchResult(SwitchOutcome.CommandFailed, result.ExitCode, detail);
        }

        var wait = await WaitForStateAsync(target, enabled, cancellationToken).ConfigureAwait(false);

        if (wait != WaitOutcome.Observed)
        {
            var detail = DetailFor(wait);
            _log.LogWarning(
                "adapter.state_not_observed",
                ("name", connectionName),
                ("enabled", enabled),
                ("detail", detail));
            return new SwitchResult(SwitchOutcome.StateNotObserved, result.ExitCode, detail);
        }

        _log.LogInfo("adapter.switched", ("name", connectionName), ("enabled", enabled));
        return new SwitchResult(SwitchOutcome.Succeeded, result.ExitCode, null);
    }

    private async Task<SwitchResult> EnableWithPnpUtilAsync(
        SwitchTarget target,
        string pnpDeviceId,
        CancellationToken cancellationToken)
    {
        var connectionName = target.ConnectionName;
        var arguments = new[] { "/enable-device", pnpDeviceId };

        _log.LogInfo("adapter.fallback_command", ("name", connectionName));

        ProcessResult result;

        try
        {
            result = await _runner
                .RunAsync(PnpUtilExecutable, arguments, CommandTimeout, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Win32Exception exception)
        {
            _log.LogError("adapter.fallback_failed", exception, ("name", connectionName));
            return new SwitchResult(SwitchOutcome.CommandFailed, null, exception.GetType().Name);
        }

        if (result.TimedOut)
        {
            _log.LogWarning("adapter.fallback_timeout", ("name", connectionName));
            return new SwitchResult(SwitchOutcome.TimedOut, null, null);
        }

        if (result.ExitCode != 0)
        {
            var detail = FirstLine(result.StandardOutput, result.StandardError);
            _log.LogWarning(
                "adapter.fallback_rejected",
                ("name", connectionName),
                ("exit", result.ExitCode),
                ("detail", detail));
            return new SwitchResult(SwitchOutcome.CommandFailed, result.ExitCode, detail);
        }

        var wait = await WaitForStateAsync(target, enabled: true, cancellationToken).ConfigureAwait(false);

        if (wait != WaitOutcome.Observed)
        {
            var detail = DetailFor(wait);
            _log.LogWarning(
                "adapter.fallback_state_not_observed",
                ("name", connectionName),
                ("detail", detail));
            return new SwitchResult(SwitchOutcome.StateNotObserved, result.ExitCode, detail);
        }

        _log.LogInfo("adapter.switched", ("name", connectionName), ("enabled", true));
        return new SwitchResult(SwitchOutcome.Succeeded, result.ExitCode, null);
    }

    private static AdapterSnapshot? FindSnapshot(IReadOnlyList<AdapterSnapshot> snapshots, SwitchTarget target)
    {
        AdapterSnapshot? byInterfaceId = null;

        foreach (var snapshot in snapshots)
        {
            var facts = snapshot.Facts;

            if (!string.IsNullOrWhiteSpace(target.PnpDeviceId)
                && !string.IsNullOrWhiteSpace(facts.PnpDeviceId)
                && string.Equals(facts.PnpDeviceId, target.PnpDeviceId, StringComparison.OrdinalIgnoreCase))
            {
                return snapshot;
            }

            if (byInterfaceId is null
                && !string.IsNullOrWhiteSpace(target.InterfaceId)
                && string.Equals(
                    NormalizeId(facts.InterfaceId),
                    NormalizeId(target.InterfaceId),
                    StringComparison.OrdinalIgnoreCase))
            {
                byInterfaceId = snapshot;
            }
        }

        return byInterfaceId;
    }

    private static string? DetailFor(WaitOutcome outcome) => outcome switch
    {
        WaitOutcome.ObservationIncomplete => ObservationIncompleteDetail,
        WaitOutcome.StateUnknown => StateUnknownDetail,
        _ => null,
    };

    private async Task<WaitOutcome> WaitForStateAsync(SwitchTarget target, bool enabled, CancellationToken cancellationToken)
    {
        var desired = enabled ? AdapterEnabledState.Enabled : AdapterEnabledState.Disabled;

        // A monotonic clock: a wall-clock adjustment during the wait must not
        // end it early or extend it, and each enumeration is bounded by the
        // catalog's own timeout.
        var elapsed = Stopwatch.StartNew();
        var outcome = WaitOutcome.TimedOut;

        while (elapsed.Elapsed < _observationTimeout)
        {
            var observation = await _catalog.EnumerateAsync(cancellationToken).ConfigureAwait(false);

            if (!observation.IsComplete)
            {
                outcome = WaitOutcome.ObservationIncomplete;
            }
            else
            {
                var snapshot = FindSnapshot(observation.Snapshots, target);

                if (snapshot is not null && snapshot.EnabledState == desired)
                {
                    return WaitOutcome.Observed;
                }

                outcome = snapshot is not null && snapshot.EnabledState == AdapterEnabledState.Unknown
                    ? WaitOutcome.StateUnknown
                    : WaitOutcome.TimedOut;
            }

            await Task.Delay(_observationInterval, cancellationToken).ConfigureAwait(false);
        }

        return outcome;
    }

    private enum WaitOutcome
    {
        Observed,
        TimedOut,
        ObservationIncomplete,
        StateUnknown,
    }

    private static bool IsSafeConnectionName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        foreach (var character in name)
        {
            if (char.IsControl(character) || character == '"')
            {
                return false;
            }
        }

        return true;
    }

    private static string NormalizeId(string? value) =>
        string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim().Trim('{', '}');

    private static string? FirstLine(string standardOutput, string standardError)
    {
        var text = string.IsNullOrWhiteSpace(standardOutput) ? standardError : standardOutput;

        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var newline = text.IndexOfAny(['\r', '\n']);
        var line = (newline < 0 ? text : text[..newline]).Trim();

        return line.Length <= MaxDetailLength ? line : line[..MaxDetailLength];
    }
}
