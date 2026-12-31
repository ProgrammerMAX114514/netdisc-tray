// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;

namespace NetDisc.Core.Storage;

/// <summary>One access control entry as reported for a protected directory.</summary>
/// <param name="IdentitySid">Security identifier of the trustee.</param>
/// <param name="Rights">Access mask.</param>
/// <param name="IsAllow">True for an allow entry, false for a deny entry.</param>
/// <param name="IsInherited">True when the entry is inherited rather than explicit.</param>
/// <param name="ContainerInherit">True when the entry applies to child containers.</param>
/// <param name="ObjectInherit">True when the entry applies to leaf objects.</param>
/// <param name="InheritOnly">True when the entry does not apply to the directory itself.</param>
/// <param name="NoPropagateInherit">True when inheritance stops one level below.</param>
public sealed record StorageAccessRule(
    string IdentitySid,
    uint Rights,
    bool IsAllow,
    bool IsInherited,
    bool ContainerInherit,
    bool ObjectInherit,
    bool InheritOnly,
    bool NoPropagateInherit);

/// <summary>Observed state of a directory that must satisfy the protected layout.</summary>
public sealed record StorageDirectorySnapshot(
    bool Exists,
    bool IsDirectory,
    bool IsReparsePoint,
    string? FinalPath,
    string? OwnerSid,
    bool AccessRulesProtected,
    IReadOnlyList<StorageAccessRule> AccessRules,
    string? IntegritySddl);

/// <summary>Result of preparing or validating one protected directory.</summary>
/// <param name="Succeeded">True when the directory exists and matches the policy.</param>
/// <param name="Detail">Failure token when <paramref name="Succeeded"/> is false.</param>
public sealed record StorageSetupResult(bool Succeeded, string? Detail);

/// <summary>Operating system calls needed to create and inspect protected directories.</summary>
public interface IStorageSecurity
{
    /// <summary>
    /// Inspects <paramref name="path"/> without modifying it. Returns an entry
    /// with <see cref="StorageDirectorySnapshot.Exists"/> false when the path
    /// does not exist. A non-directory or reparse point is reported, not followed.
    /// </summary>
    StorageDirectorySnapshot Inspect(string path);

    /// <summary>
    /// Creates <paramref name="path"/> with the fixed protected security
    /// descriptor. Returns false when the path already exists (including a
    /// directory created concurrently), so an existing directory is never
    /// taken over or rewritten.
    /// </summary>
    bool TryCreateDirectory(string path);
}

/// <summary>Fixed policy for the state and log directories.</summary>
public static class ProtectedStorageLayout
{
    /// <summary>NT AUTHORITY\SYSTEM.</summary>
    public const string SystemSid = "S-1-5-18";

    /// <summary>BUILTIN\Administrators.</summary>
    public const string AdministratorsSid = "S-1-5-32-544";

    /// <summary>BUILTIN\Users.</summary>
    public const string UsersSid = "S-1-5-32-545";

    /// <summary>Full control access mask (FILE_ALL_ACCESS).</summary>
    public const uint FullControlRights = 0x001F01FF;

    /// <summary>Read and execute access mask (FILE_GENERIC_READ | FILE_GENERIC_EXECUTE).</summary>
    public const uint ReadAndExecuteRights = 0x001200A9;

    /// <summary>Canonical SDDL for the mandatory label: High integrity, no write up, inheritable.</summary>
    public const string ExpectedIntegritySddl = "S:(ML;OICI;NW;;;HI)";

    /// <summary>
    /// Full SDDL used when the directory is created: owner Administrators,
    /// protected DACL with SYSTEM and Administrators full control and Users
    /// read/execute, plus the High/no-write-up mandatory label.
    /// </summary>
    public const string ExpectedSecuritySddl =
        "O:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1200a9;;;BU)"
        + "S:(ML;OICI;NW;;;HI)";

    /// <summary>
    /// Ensures <paramref name="path"/> exists and matches the protected policy.
    /// An existing directory is validated and never repaired or taken over.
    /// </summary>
    public static StorageSetupResult EnsureDirectory(IStorageSecurity security, string path)
    {
        ArgumentNullException.ThrowIfNull(security);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        StorageDirectorySnapshot snapshot;

        try
        {
            snapshot = security.Inspect(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return new StorageSetupResult(false, "inspect_failed:" + exception.GetType().Name);
        }

        if (!snapshot.Exists)
        {
            try
            {
                _ = security.TryCreateDirectory(path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or Win32Exception)
            {
                return new StorageSetupResult(false, "create_failed:" + exception.GetType().Name);
            }

            try
            {
                snapshot = security.Inspect(path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or Win32Exception)
            {
                return new StorageSetupResult(false, "inspect_failed:" + exception.GetType().Name);
            }
        }

        var failure = ValidateSnapshot(snapshot, path);
        return failure is null
            ? new StorageSetupResult(true, null)
            : new StorageSetupResult(false, failure);
    }

    /// <summary>
    /// Checks one snapshot against the policy. Returns null when it matches,
    /// otherwise a short failure token.
    /// </summary>
    public static string? ValidateSnapshot(StorageDirectorySnapshot snapshot, string expectedPath)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedPath);

        if (!snapshot.Exists)
        {
            return "not_found";
        }

        if (!snapshot.IsDirectory)
        {
            return "not_a_directory";
        }

        if (snapshot.IsReparsePoint)
        {
            return "reparse_point";
        }

        var expected = NormalizePath(expectedPath);

        if (snapshot.FinalPath is null
            || !string.Equals(NormalizeFinalPath(snapshot.FinalPath), expected, StringComparison.OrdinalIgnoreCase))
        {
            return "final_path_mismatch";
        }

        if (snapshot.OwnerSid is null
            || (!string.Equals(snapshot.OwnerSid, SystemSid, StringComparison.Ordinal)
                && !string.Equals(snapshot.OwnerSid, AdministratorsSid, StringComparison.Ordinal)))
        {
            return "owner_not_protected";
        }

        if (!snapshot.AccessRulesProtected)
        {
            return "dacl_inherited";
        }

        if (snapshot.AccessRules is null || snapshot.AccessRules.Count != 3)
        {
            return "dacl_rule_count";
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var rule in snapshot.AccessRules)
        {
            if (!rule.IsAllow || rule.IsInherited)
            {
                return "dacl_rule_not_allowed";
            }

            if (!rule.ContainerInherit
                || !rule.ObjectInherit
                || rule.InheritOnly
                || rule.NoPropagateInherit)
            {
                return "dacl_inherit_flags";
            }

            uint expectedRights;

            if (string.Equals(rule.IdentitySid, SystemSid, StringComparison.Ordinal)
                || string.Equals(rule.IdentitySid, AdministratorsSid, StringComparison.Ordinal))
            {
                expectedRights = FullControlRights;
            }
            else if (string.Equals(rule.IdentitySid, UsersSid, StringComparison.Ordinal))
            {
                expectedRights = ReadAndExecuteRights;
            }
            else
            {
                return "dacl_identity";
            }

            if (rule.Rights != expectedRights)
            {
                return "dacl_rights";
            }

            if (!seen.Add(rule.IdentitySid))
            {
                return "dacl_duplicate";
            }
        }

        if (snapshot.IntegritySddl is null
            || !string.Equals(
                snapshot.IntegritySddl.Trim(),
                ExpectedIntegritySddl,
                StringComparison.OrdinalIgnoreCase))
        {
            return "integrity_label";
        }

        return null;
    }

    /// <summary>Normalizes a local path for comparison.</summary>
    public static string NormalizePath(string path)
    {
        var full = Path.GetFullPath(path);

        if (full.Length > 3)
        {
            full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        return full;
    }

    /// <summary>Removes the Win32 extended prefix from a final path.</summary>
    public static string NormalizeFinalPath(string path)
    {
        var value = path;

        if (value.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            value = @"\\" + value[8..];
        }
        else if (value.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            value = value[4..];
        }

        return NormalizePath(value);
    }
}
