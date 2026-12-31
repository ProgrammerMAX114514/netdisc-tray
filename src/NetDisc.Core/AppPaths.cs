// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;

namespace NetDisc.Core;

/// <summary>
/// Well known paths used by the tray application and the selftest tool. State
/// and logs live under the machine-wide ProgramData folder with a protected
/// security descriptor; the legacy LocalAppData path is kept only as the
/// source of a pre-existing journal for a one-time import.
/// </summary>
public static class AppPaths
{
    private const string DirectoryName = "NetDiscTray";

    /// <summary>Directory that holds state and logs, under ProgramData.</summary>
    public static string RootDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), DirectoryName);

    /// <summary>Directory that holds rolling log files.</summary>
    public static string LogDirectory => Path.Combine(RootDirectory, "logs");

    /// <summary>Path of the write-ahead state document.</summary>
    public static string StateFile => Path.Combine(RootDirectory, "state.json");

    /// <summary>Protected directory for backups created while importing a legacy journal.</summary>
    public static string LegacyBackupDirectory => Path.Combine(RootDirectory, "legacy");

    /// <summary>
    /// Previous per-user directory. Only read once to import a legacy journal;
    /// it is never created or written by the application.
    /// </summary>
    public static string LegacyRootDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), DirectoryName);

    /// <summary>Previous per-user journal path.</summary>
    public static string LegacyStateFile => Path.Combine(LegacyRootDirectory, "state.json");
}
