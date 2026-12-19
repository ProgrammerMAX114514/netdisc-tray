// SPDX-License-Identifier: Apache-2.0

using System;
using System.ComponentModel;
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
/// so a connection renamed since the target was chosen is still found.
/// </remarks>
public sealed class NetshAdapterSwitcher : IAdapterSwitcher
{
    private const string NetshExecutable = "netsh.exe";
    private const string PnpUtilExecutable = "pnputil.exe";
    private const int MaxDetailLength = 200;

    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ObservationTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ObservationInterval = TimeSpan.FromMilliseconds(400);

    private readonly IProcessRunner _runner;
    private readonly IAdapterCatalog _catalog;
    private readonly IAppLog _log;

    /// <summary>Creates a switcher that runs commands through <paramref name="runner"/>.</summary>
    public NetshAdapterSwitcher(IProcessRunner runner, IAdapterCatalog catalog, IAppLog log)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    /// <inheritdoc />
    public async Task<SwitchResult> SetEnabledAsync(
        SwitchTarget target,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);

        var snapshot = await FindAsync(target, cancellationToken).ConfigureAwait(false);

        if (snapshot is null)
        {
            return new SwitchResult(SwitchOutcome.AdapterNotFound, null, null);
        }

        if (snapshot.IsEnabled == enabled)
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

        var netsh = await RunNetshAsync(target, connectionName, enabled, cancellationToken).ConfigureAwait(false);

        if (netsh.Succeeded || !enabled || string.IsNullOrWhiteSpace(target.PnpDeviceId))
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

        var fallback = await EnableWithPnpUtilAsync(target, target.PnpDeviceId, cancellationToken).ConfigureAwait(false);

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

        if (!await WaitForStateAsync(target, enabled, cancellationToken).ConfigureAwait(false))
        {
            _log.LogWarning("adapter.state_not_observed", ("name", connectionName), ("enabled", enabled));
            return new SwitchResult(SwitchOutcome.StateNotObserved, result.ExitCode, null);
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

        if (!await WaitForStateAsync(target, enabled: true, cancellationToken).ConfigureAwait(false))
        {
            _log.LogWarning("adapter.fallback_state_not_observed", ("name", connectionName));
            return new SwitchResult(SwitchOutcome.StateNotObserved, result.ExitCode, null);
        }

        _log.LogInfo("adapter.switched", ("name", connectionName), ("enabled", true));
        return new SwitchResult(SwitchOutcome.Succeeded, result.ExitCode, null);
    }

    private async Task<AdapterSnapshot?> FindAsync(SwitchTarget target, CancellationToken cancellationToken)
    {
        var snapshots = await _catalog.EnumerateAsync(cancellationToken).ConfigureAwait(false);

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

    private async Task<bool> WaitForStateAsync(SwitchTarget target, bool enabled, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + ObservationTimeout;

        while (DateTime.UtcNow < deadline)
        {
            var snapshot = await FindAsync(target, cancellationToken).ConfigureAwait(false);

            if (snapshot is not null && snapshot.IsEnabled == enabled)
            {
                return true;
            }

            await Task.Delay(ObservationInterval, cancellationToken).ConfigureAwait(false);
        }

        return false;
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

    private static string NormalizeId(string value) => value.Trim().Trim('{', '}');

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
