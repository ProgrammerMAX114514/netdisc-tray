// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using NetDisc.Core.Switching;

namespace NetDisc.App;

/// <summary>
/// All user visible text. Keeping the strings in one place makes a later move
/// to satellite resources a mechanical change rather than a source rewrite.
/// </summary>
internal static class Strings
{
    public const string AppName = "NetDisc Tray";

    public const string StatusStarting = "Status: starting";

    public const string StatusQueryFailed = "Status: adapter query failed";

    public const string StatusDisconnecting = "Status: disconnecting";

    public const string StatusReconnecting = "Status: reconnecting";

    public const string StatusDisconnected = "Status: disconnected";

    public const string StatusFaulted = "Status: faulted, see the log";

    public const string StatusConnectedUnknown = "Status: connected";

    public const string TooltipStarting = "NetDisc: starting";

    public const string TooltipQueryFailed = "NetDisc: adapter query failed";

    public const string TooltipBusy = "NetDisc: working";

    public const string TooltipDisconnected = "NetDisc: disconnected";

    public const string TooltipFaulted = "NetDisc: faulted, see the log";

    public const string TooltipConnectedUnknown = "NetDisc: connected";

    public const string MenuDisconnect = "Disconnect";

    public const string MenuReconnect = "Reconnect";

    public const string MenuOpenLogFolder = "Open log folder";

    public const string MenuExit = "Exit";

    public const string AlreadyRunning = "NetDisc Tray is already running.";

    public const string ForceEnableAllNeedsExit =
        "NetDisc Tray is already running. Exit it from the tray menu, then run --force-enable-all again.";

    public const string StartupFailed = "NetDisc Tray could not start. See the log folder for details.";

    public static string StatusConnected(int adapters) =>
        adapters == 0
            ? "Status: connected (no adapters)"
            : string.Create(CultureInfo.InvariantCulture, $"Status: connected ({adapters} adapters)");

    public static string TooltipConnected(int adapters) =>
        adapters == 0
            ? "NetDisc: connected, no adapters"
            : string.Create(CultureInfo.InvariantCulture, $"NetDisc: connected, {adapters} adapters");

    /// <summary>
    /// Explains a failed switch in terms of what the machine is doing now, not
    /// in terms of internal outcome names.
    /// </summary>
    public static string ToggleFailedMessage(ToggleOutcome outcome, string? detail)
    {
        var text = outcome switch
        {
            ToggleOutcome.RolledBack =>
                "The switch did not finish. The adapters that had already changed were restored, so the machine is back in the state it was in before the request.",
            ToggleOutcome.PartialFailure =>
                "The switch did not finish and at least one adapter kept its new state. Reconnect from the menu. If that fails, exit the tray and run NetDiscTray.exe --force-enable-all from an elevated prompt, or enable the adapter from Windows settings. The next start also reconciles the state journal.",
            ToggleOutcome.JournalWriteFailed =>
                "The state journal could not be written, so no adapter was changed. The machine is still in the state it was in before the request.",
            ToggleOutcome.JournalMissing =>
                "There is no record of an earlier disconnect, so nothing was changed. The adapters may have been disabled outside this tool; enable them from Windows settings, or restart the application if a journal was left behind.",
            ToggleOutcome.RemoteSessionBlocked =>
                "Disconnect is disabled inside a Remote Desktop session, because it would end the session you are using. Nothing was changed. To allow it, exit the tray and start NetDiscTray.exe --allow-remote from an elevated prompt.",
            _ =>
                "The switch failed unexpectedly. The log folder has the details.",
        };

        return string.IsNullOrEmpty(detail)
            ? text
            : string.Create(CultureInfo.InvariantCulture, $"{text} ({detail})");
    }
}
