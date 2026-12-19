// SPDX-License-Identifier: Apache-2.0

namespace NetDisc.Core.Switching;

/// <summary>State the tray exposes to the user.</summary>
public enum ToggleState
{
    /// <summary>At least one physical adapter is enabled.</summary>
    Connected = 0,

    /// <summary>A disconnect is running.</summary>
    Disconnecting,

    /// <summary>The tool disabled the adapters recorded in the journal.</summary>
    Disconnected,

    /// <summary>A reconnect is running.</summary>
    Reconnecting,

    /// <summary>The last operation did not finish cleanly; the journal decides the next step.</summary>
    Faulted,
}

/// <summary>What a toggle request achieved.</summary>
public enum ToggleOutcome
{
    /// <summary>Every adapter reached the requested state.</summary>
    Completed = 0,

    /// <summary>There was nothing to change.</summary>
    NothingToDo,

    /// <summary>Another operation was already running.</summary>
    Busy,

    /// <summary>The journal could not be written, so nothing was touched.</summary>
    JournalWriteFailed,

    /// <summary>An explicit reconnect found no journal, so nothing was touched.</summary>
    JournalMissing,

    /// <summary>The operation failed and the adapters already changed were restored.</summary>
    RolledBack,

    /// <summary>The operation failed and at least one adapter kept the new state.</summary>
    PartialFailure,

    /// <summary>Disconnect was refused because the process runs in a remote session.</summary>
    RemoteSessionBlocked,

    /// <summary>Enumeration or another step failed unexpectedly.</summary>
    UnexpectedFailure,
}

/// <summary>Result of a toggle request.</summary>
/// <param name="State">State after the request.</param>
/// <param name="Outcome">What the request achieved.</param>
/// <param name="Detail">Short machine readable reason, for logs and diagnostics.</param>
public sealed record ToggleResult(ToggleState State, ToggleOutcome Outcome, string? Detail)
{
    /// <summary>True when the requested state was reached.</summary>
    public bool Succeeded => Outcome is ToggleOutcome.Completed or ToggleOutcome.NothingToDo;
}
