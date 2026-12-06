// SPDX-License-Identifier: Apache-2.0

using System.Globalization;

namespace NetDisc.App;

/// <summary>
/// All user visible text. Keeping the strings in one place makes a later move
/// to satellite resources a mechanical change rather than a source rewrite.
/// </summary>
internal static class Strings
{
    public const string AppName = "NetDisc Tray";

    public const string StatusStarting = "Status: starting";

    public const string TooltipStarting = "NetDisc: starting";

    public const string StatusQueryFailed = "Status: adapter query failed";

    public const string TooltipQueryFailed = "NetDisc: adapter query failed";

    public const string MenuOpenLogFolder = "Open log folder";

    public const string MenuExit = "Exit";

    public const string AlreadyRunning = "NetDisc Tray is already running.";

    public const string StartupFailed = "NetDisc Tray could not start. See the log folder for details.";

    public static string StatusReady(int adapters) =>
        string.Create(CultureInfo.InvariantCulture, $"Status: ready ({adapters} adapters)");

    public static string TooltipReady(int adapters) =>
        string.Create(CultureInfo.InvariantCulture, $"NetDisc: ready, {adapters} adapters");
}
