// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;

namespace NetDisc.Core.Storage;

/// <summary>
/// Checks that no component of a path is a reparse point. Used before state and
/// log files are opened so a junction or symlink swapped into a parent directory
/// cannot redirect an elevated read or write.
/// </summary>
internal static class PathSafety
{
    /// <summary>
    /// True when any existing component of <paramref name="path"/> (including
    /// the final entry) has the reparse point attribute. A missing component
    /// stops the walk because nothing below it exists yet.
    /// </summary>
    internal static bool HasReparsePointInPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full);

        if (string.IsNullOrEmpty(root))
        {
            return false;
        }

        if (IsReparsePoint(root))
        {
            return true;
        }

        var current = root;
        var remainder = full[root.Length..];

        foreach (var segment in remainder.Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);

            if (IsReparsePoint(current))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            return (attributes & FileAttributes.ReparsePoint) != 0;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
    }
}
