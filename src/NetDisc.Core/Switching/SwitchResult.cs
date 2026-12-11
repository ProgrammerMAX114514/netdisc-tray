// SPDX-License-Identifier: Apache-2.0

using System.Threading;
using System.Threading.Tasks;

namespace NetDisc.Core.Switching;

/// <summary>What one switch attempt achieved.</summary>
public enum SwitchOutcome
{
    /// <summary>The adapter reached the requested state and the state was observed.</summary>
    Succeeded = 0,

    /// <summary>The adapter was already in the requested state; nothing was run.</summary>
    AlreadyInDesiredState,

    /// <summary>The adapter could not be found by PnP device id or interface id.</summary>
    AdapterNotFound,

    /// <summary>The connection name contains a control character or a quote.</summary>
    NameRejected,

    /// <summary>The command reported success but the adapter state did not change.</summary>
    StateNotObserved,

    /// <summary>The command exceeded its timeout and was killed.</summary>
    TimedOut,

    /// <summary>The command exited with a non-zero code.</summary>
    CommandFailed,
}

/// <summary>Result of one switch attempt.</summary>
/// <param name="Outcome">What happened.</param>
/// <param name="ExitCode">Exit code of the child process when one ran.</param>
/// <param name="Detail">Localized output or a short reason, kept for the log only.</param>
public sealed record SwitchResult(SwitchOutcome Outcome, int? ExitCode, string? Detail)
{
    /// <summary>True when the adapter is in the requested state afterwards.</summary>
    public bool Succeeded => Outcome is SwitchOutcome.Succeeded or SwitchOutcome.AlreadyInDesiredState;
}

/// <summary>Changes the enabled state of a single adapter.</summary>
public interface IAdapterSwitcher
{
    /// <summary>
    /// Enables or disables <paramref name="target"/>, then verifies the result by
    /// reading the device state instead of trusting the command's exit code.
    /// </summary>
    Task<SwitchResult> SetEnabledAsync(
        SwitchTarget target,
        bool enabled,
        CancellationToken cancellationToken = default);
}
