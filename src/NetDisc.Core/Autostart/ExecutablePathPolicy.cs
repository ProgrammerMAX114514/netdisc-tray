// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;

namespace NetDisc.Core.Autostart;

/// <summary>Result of checking an executable path against the logon task policy.</summary>
/// <param name="IsAllowed">True when the path may be registered.</param>
/// <param name="Reason">Machine readable reason when <paramref name="IsAllowed"/> is false.</param>
public sealed record PathValidation(bool IsAllowed, string Reason)
{
    /// <summary>The path may be registered.</summary>
    public static PathValidation Allowed { get; } = new(true, "allowed");

    /// <summary>Creates a rejection with a machine readable reason.</summary>
    public static PathValidation Rejected(string reason) => new(false, reason);
}

/// <summary>
/// Decides whether an executable path may be named by a logon task that runs
/// with highest privileges.
/// </summary>
/// <remarks>
/// A highest-privilege task whose target sits in a user-writable directory is a
/// privilege escalation: anything that can replace the file runs elevated at the
/// next logon. The rule is therefore allow-list only - the path must be strictly
/// inside one of the configured roots, which default to the two Program Files
/// folders. User profiles, temporary directories and removable drives are
/// excluded by never being on the list.
/// </remarks>
public static class ExecutablePathPolicy
{
    /// <summary>Validates against the default Program Files roots.</summary>
    public static PathValidation Validate(string? path) => Validate(path, DefaultRoots());

    /// <summary>Validates against an explicit set of allowed root directories.</summary>
    public static PathValidation Validate(string? path, IEnumerable<string> allowedRoots)
    {
        ArgumentNullException.ThrowIfNull(allowedRoots);

        if (string.IsNullOrWhiteSpace(path))
        {
            return PathValidation.Rejected("empty");
        }

        if (path.Contains('"', StringComparison.Ordinal) || ContainsControlCharacter(path))
        {
            return PathValidation.Rejected("invalid_characters");
        }

        if (!Path.IsPathFullyQualified(path))
        {
            return PathValidation.Rejected("not_fully_qualified");
        }

        string full;

        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return PathValidation.Rejected("invalid_path");
        }

        if (!string.Equals(Path.GetExtension(full), ".exe", StringComparison.OrdinalIgnoreCase))
        {
            return PathValidation.Rejected("not_an_executable");
        }

        foreach (var root in allowedRoots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
            {
                continue;
            }

            var normalizedRoot = TrimTrailingSeparators(Path.GetFullPath(root));
            var prefix = normalizedRoot + Path.DirectorySeparatorChar;

            if (full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && full.Length > prefix.Length)
            {
                return PathValidation.Allowed;
            }
        }

        return PathValidation.Rejected("outside_program_files");
    }

    /// <summary>The default roots: both Program Files folders on this machine.</summary>
    public static IReadOnlyList<string> DefaultRoots()
    {
        var roots = new List<string>(2);

        Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));

        return roots;

        void Add(string value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                roots.Add(value);
            }
        }
    }

    private static string TrimTrailingSeparators(string value) =>
        value.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static bool ContainsControlCharacter(string value)
    {
        foreach (var character in value)
        {
            if (char.IsControl(character))
            {
                return true;
            }
        }

        return false;
    }
}
