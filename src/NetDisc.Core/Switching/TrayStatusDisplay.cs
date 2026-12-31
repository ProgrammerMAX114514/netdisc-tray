// SPDX-License-Identifier: Apache-2.0

namespace NetDisc.Core.Switching;

/// <summary>What the tray should present for the current state.</summary>
public enum TrayDisplayKind
{
    /// <summary>Connected, with a complete observation of the adapters.</summary>
    Connected = 0,

    /// <summary>Disconnected, as far as the coordinator state and journal tell.</summary>
    Disconnected,

    /// <summary>A disconnect request is running.</summary>
    BusyDisconnecting,

    /// <summary>A reconnect, recovery or forced enable is running.</summary>
    BusyReconnecting,

    /// <summary>The last operation did not finish cleanly.</summary>
    Faulted,

    /// <summary>
    /// Connected in the coordinator state, but the adapter observation is missing
    /// or not trustworthy: the tray must not show a green connected state.
    /// </summary>
    QueryFailed,
}

/// <summary>
/// Decides the tray presentation from the coordinator state and whether the
/// observation is trustworthy. Kept out of the WinForms context so the rule that
/// an unknown or incomplete observation is never shown as connected is unit
/// tested without a UI.
/// </summary>
public static class TrayStatusDisplay
{
    /// <summary>
    /// Returns the presentation for <paramref name="state"/>. A connected state
    /// becomes <see cref="TrayDisplayKind.QueryFailed"/> unless the observation
    /// used to paint it was complete and carried no unknown included adapter.
    /// </summary>
    public static TrayDisplayKind Decide(ToggleState state, bool observationComplete) => state switch
    {
        ToggleState.Disconnected => TrayDisplayKind.Disconnected,
        ToggleState.Disconnecting => TrayDisplayKind.BusyDisconnecting,
        ToggleState.Reconnecting => TrayDisplayKind.BusyReconnecting,
        ToggleState.Faulted => TrayDisplayKind.Faulted,
        _ => observationComplete ? TrayDisplayKind.Connected : TrayDisplayKind.QueryFailed,
    };
}
