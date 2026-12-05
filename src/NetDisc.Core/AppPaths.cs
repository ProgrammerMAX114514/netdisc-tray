// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;

namespace NetDisc.Core;

/// <summary>
/// Well known local paths used by the tray application and the selftest tool.
/// All paths live under the current user's local application data folder.
/// </summary>
public static class AppPaths
{
    private const string DirectoryName = "NetDiscTray";

    /// <summary>Directory that holds state and logs.</summary>
    public static string RootDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), DirectoryName);

    /// <summary>Directory that holds rolling log files.</summary>
    public static string LogDirectory => Path.Combine(RootDirectory, "logs");

    /// <summary>Path of the write-ahead state document.</summary>
    public static string StateFile => Path.Combine(RootDirectory, "state.json");

    /// <summary>Creates the directory tree if it does not exist yet.</summary>
    public static void EnsureCreated()
    {
        Directory.CreateDirectory(LogDirectory);
    }
}
