// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using NetDisc.Core.Logging;
using NetDisc.Core.State;
using NetDisc.Core.Storage;

namespace NetDisc.Core.State;

/// <summary>Outcome of importing a journal from the old per-user directory.</summary>
public enum LegacyMigrationOutcome
{
    /// <summary>No legacy journal was present.</summary>
    None = 0,

    /// <summary>The valid legacy journal was imported, backed up and removed.</summary>
    Migrated,

    /// <summary>The invalid legacy file was renamed aside and not imported.</summary>
    InvalidQuarantined,

    /// <summary>The invalid legacy file could not be renamed; it was not imported.</summary>
    InvalidQuarantineFailed,

    /// <summary>A journal already exists in the protected directory; migration was skipped.</summary>
    SkippedControlledExists,

    /// <summary>Migration failed before the legacy file could be removed.</summary>
    Failed,
}

/// <summary>Result of one migration attempt.</summary>
/// <param name="Outcome">What happened.</param>
/// <param name="Detail">Short reason or error token, never a path or user name.</param>
public sealed record LegacyMigrationResult(LegacyMigrationOutcome Outcome, string? Detail = null);

/// <summary>
/// Imports the journal written by earlier builds under
/// <c>%LOCALAPPDATA%\NetDiscTray</c> into the protected ProgramData directory.
/// The old file is treated as untrusted input: it is validated read-only first,
/// copied into a protected backup with a SHA-256 checksum, and removed only
/// after the protected copy has been verified. An invalid file is never used
/// for recovery; it is renamed aside in the old directory.
/// </summary>
public static class LegacyJournalMigrator
{
    private const string BackupSuffix = ".sha256";

    /// <summary>Runs the migration. Does not throw for file system or validation failures.</summary>
    public static LegacyMigrationResult Migrate(
        string legacyStatePath,
        string controlledStatePath,
        string backupDirectory,
        IStorageSecurity security,
        IAppLog log)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(legacyStatePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(controlledStatePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(backupDirectory);
        ArgumentNullException.ThrowIfNull(security);
        ArgumentNullException.ThrowIfNull(log);

        var legacyJournal = new StateJournal(legacyStatePath, log);
        var inspected = legacyJournal.Inspect();

        if (inspected.Status == JournalStatus.Missing)
        {
            return new LegacyMigrationResult(LegacyMigrationOutcome.None);
        }

        if (new StateJournal(controlledStatePath, log).Inspect().Status != JournalStatus.Missing)
        {
            log.LogWarning("state.legacy_skipped", ("reason", "controlled_journal_exists"));
            return new LegacyMigrationResult(LegacyMigrationOutcome.SkippedControlledExists);
        }

        if (inspected.Status != JournalStatus.Loaded || inspected.Document is null)
        {
            return QuarantineInvalidLegacy(legacyStatePath, inspected.Reason ?? "invalid", log);
        }

        if (!TryReadBounded(legacyStatePath, out var legacyBytes))
        {
            log.LogError("state.legacy_migration_failed", null, ("reason", "legacy_read_failed"));
            return new LegacyMigrationResult(LegacyMigrationOutcome.Failed, "legacy_read_failed");
        }

        var controlled = new StateJournal(controlledStatePath, log);

        try
        {
            controlled.Write(inspected.Document);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            log.LogError("state.legacy_migration_failed", null, ("reason", "write_failed"), ("error", exception.GetType().Name));
            return new LegacyMigrationResult(LegacyMigrationOutcome.Failed, "write_failed");
        }

        var verified = controlled.Inspect();

        if (verified.Status != JournalStatus.Loaded
            || verified.Document is null
            || !EntriesEqual(verified.Document, inspected.Document))
        {
            TryDelete(controlledStatePath);
            log.LogError("state.legacy_migration_failed", null, ("reason", "write_unverified"));
            return new LegacyMigrationResult(LegacyMigrationOutcome.Failed, "write_unverified");
        }

        var backupLayout = ProtectedStorageLayout.EnsureDirectory(security, backupDirectory);

        if (!backupLayout.Succeeded)
        {
            TryDelete(controlledStatePath);
            log.LogError(
                "state.legacy_migration_failed",
                null,
                ("reason", "backup_directory"),
                ("detail", backupLayout.Detail));
            return new LegacyMigrationResult(LegacyMigrationOutcome.Failed, "backup_directory");
        }

        if (!TryWriteBackup(backupDirectory, legacyBytes, log, out var backupDetail))
        {
            TryDelete(controlledStatePath);
            log.LogError("state.legacy_migration_failed", null, ("reason", backupDetail));
            return new LegacyMigrationResult(LegacyMigrationOutcome.Failed, backupDetail);
        }

        try
        {
            File.Delete(legacyStatePath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            log.LogWarning("state.legacy_delete_failed", ("error", exception.GetType().Name));
        }

        log.LogInfo("state.legacy_migrated", ("entries", inspected.Document.Entries.Count));
        return new LegacyMigrationResult(LegacyMigrationOutcome.Migrated);
    }

    private static LegacyMigrationResult QuarantineInvalidLegacy(string legacyStatePath, string reason, IAppLog log)
    {
        var stamp = DateTime.UtcNow.ToString("yyyyMMddTHHmmssfff", CultureInfo.InvariantCulture);
        var target = BuildUniquePath(legacyStatePath + ".legacy-invalid-" + stamp);

        try
        {
            File.Move(legacyStatePath, target, overwrite: false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            log.LogError(
                "state.legacy_isolation_failed",
                null,
                ("reason", reason),
                ("error", exception.GetType().Name));
            return new LegacyMigrationResult(LegacyMigrationOutcome.InvalidQuarantineFailed, reason);
        }

        log.LogWarning("state.legacy_invalid", ("reason", reason));
        return new LegacyMigrationResult(LegacyMigrationOutcome.InvalidQuarantined, reason);
    }

    private static bool TryReadBounded(string path, out byte[] bytes)
    {
        bytes = Array.Empty<byte>();

        if (PathSafety.HasReparsePointInPath(path))
        {
            return false;
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);

            if (stream.Length > StateJournal.MaxDocumentBytes)
            {
                return false;
            }

            var buffer = new byte[StateJournal.MaxDocumentBytes + 1];
            var total = 0;

            while (total < buffer.Length)
            {
                var read = stream.Read(buffer, total, buffer.Length - total);
                if (read == 0)
                {
                    break;
                }

                total += read;
            }

            if (total > StateJournal.MaxDocumentBytes)
            {
                return false;
            }

            bytes = buffer[..total];
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool TryWriteBackup(string backupDirectory, byte[] bytes, IAppLog log, out string detail)
    {
        detail = "backup_failed";

        var stamp = DateTime.UtcNow.ToString("yyyyMMddTHHmmssfff", CultureInfo.InvariantCulture);
        var backupPath = BuildUniquePath(Path.Combine(backupDirectory, "state.json." + stamp + ".bak"));
        var checksumPath = backupPath + BackupSuffix;

        try
        {
            using (var stream = new FileStream(backupPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            var readBack = File.ReadAllBytes(backupPath);

            if (!readBack.AsSpan().SequenceEqual(bytes)
                || !string.Equals(
                    Convert.ToHexString(SHA256.HashData(readBack)).ToLowerInvariant(),
                    hash,
                    StringComparison.Ordinal))
            {
                detail = "backup_unverified";
                TryDelete(backupPath);
                return false;
            }

            using (var checksum = new FileStream(checksumPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var line = hash + "\n";
                var text = System.Text.Encoding.UTF8.GetBytes(line);
                checksum.Write(text);
                checksum.Flush(flushToDisk: true);
            }

            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            TryDelete(backupPath);
            TryDelete(checksumPath);
            log.LogError("state.legacy_backup_failed", null, ("error", exception.GetType().Name));
            detail = "backup_" + exception.GetType().Name;
            return false;
        }
    }

    private static bool EntriesEqual(StateDocument left, StateDocument right)
    {
        if (left.Version != right.Version
            || left.Mode != right.Mode
            || left.Entries.Count != right.Entries.Count)
        {
            return false;
        }

        for (var index = 0; index < left.Entries.Count; index++)
        {
            var a = left.Entries[index];
            var b = right.Entries[index];

            if (!string.Equals(a.PnpDeviceId, b.PnpDeviceId, StringComparison.Ordinal)
                || !string.Equals(a.InterfaceId, b.InterfaceId, StringComparison.Ordinal)
                || !string.Equals(a.ConnectionName, b.ConnectionName, StringComparison.Ordinal)
                || a.WasEnabled != b.WasEnabled)
            {
                return false;
            }
        }

        return true;
    }

    private static string BuildUniquePath(string basePath)
    {
        if (!File.Exists(basePath))
        {
            return basePath;
        }

        for (var suffix = 1; suffix < 1000; suffix++)
        {
            var candidate = basePath + "-" + suffix.ToString(CultureInfo.InvariantCulture);

            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }

        return basePath + "-" + Guid.NewGuid().ToString("N");
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
