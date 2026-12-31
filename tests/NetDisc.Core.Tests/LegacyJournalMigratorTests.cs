// SPDX-License-Identifier: Apache-2.0

using System.Security.Cryptography;
using System.Text;
using NetDisc.Core.State;
using NetDisc.Core.Storage;

namespace NetDisc.Core.Tests;

public sealed class LegacyJournalMigratorTests
{
    private const string Timestamp = "2026-12-06T00:00:00.000Z";

    [Fact]
    public void MigratesAValidLegacyJournalBacksItUpAndRemovesTheOldFile()
    {
        using var directory = new TemporaryDirectory();
        var legacyDirectory = Path.Combine(directory.Path, "local");
        var controlledDirectory = Path.Combine(directory.Path, "programdata");
        var backupDirectory = Path.Combine(directory.Path, "programdata", "legacy");
        Directory.CreateDirectory(legacyDirectory);
        Directory.CreateDirectory(controlledDirectory);
        Directory.CreateDirectory(backupDirectory);
        var legacyPath = Path.Combine(legacyDirectory, "state.json");
        var controlledPath = Path.Combine(controlledDirectory, "state.json");
        var log = new RecordingLog();
        var original = new StateJournal(legacyPath, log);
        original.Write(
            StateDocument.CreateDisconnected(
                Timestamp,
                [
                    new JournalEntry(@"PCI\VEN_8086&DEV_15F3", "{1A2B}", "Ethernet", WasEnabled: true),
                ]));
        var originalBytes = File.ReadAllBytes(legacyPath);

        var result = LegacyJournalMigrator.Migrate(
            legacyPath,
            controlledPath,
            backupDirectory,
            new AcceptBackupStorage(),
            log);

        Assert.Equal(LegacyMigrationOutcome.Migrated, result.Outcome);
        Assert.False(File.Exists(legacyPath));
        Assert.True(File.Exists(controlledPath));
        var migrated = new StateJournal(controlledPath, log).Inspect();
        Assert.Equal(JournalStatus.Loaded, migrated.Status);
        Assert.Equal("Ethernet", migrated.Document!.Entries[0].ConnectionName);
        Assert.True(log.Contains("state.legacy_migrated"));

        var backup = Assert.Single(Directory.GetFiles(backupDirectory, "state.json.*.bak"));
        Assert.Equal(originalBytes, File.ReadAllBytes(backup));

        var checksumPath = backup + ".sha256";
        Assert.True(File.Exists(checksumPath));
        var expectedHash = Convert.ToHexString(SHA256.HashData(originalBytes)).ToLowerInvariant();
        Assert.Equal(expectedHash + "\n", File.ReadAllText(checksumPath, Encoding.UTF8));
    }

    [Fact]
    public void QuarantinesAnInvalidLegacyJournalWithoutImportingIt()
    {
        using var directory = new TemporaryDirectory();
        var legacyDirectory = Path.Combine(directory.Path, "local");
        var controlledDirectory = Path.Combine(directory.Path, "programdata");
        var backupDirectory = Path.Combine(directory.Path, "programdata", "legacy");
        Directory.CreateDirectory(legacyDirectory);
        Directory.CreateDirectory(controlledDirectory);
        Directory.CreateDirectory(backupDirectory);
        var legacyPath = Path.Combine(legacyDirectory, "state.json");
        var controlledPath = Path.Combine(controlledDirectory, "state.json");
        const string Invalid = "{ not a journal";
        File.WriteAllText(legacyPath, Invalid);
        var log = new RecordingLog();

        var result = LegacyJournalMigrator.Migrate(
            legacyPath,
            controlledPath,
            backupDirectory,
            new AcceptBackupStorage(),
            log);

        Assert.Equal(LegacyMigrationOutcome.InvalidQuarantined, result.Outcome);
        Assert.Equal("invalid_json", result.Detail);
        Assert.False(File.Exists(controlledPath));
        Assert.False(File.Exists(legacyPath));
        var quarantined = Assert.Single(Directory.GetFiles(legacyDirectory, "state.json.legacy-invalid-*"));
        Assert.Equal(Invalid, File.ReadAllText(quarantined));
        Assert.True(log.Contains("state.legacy_invalid"));
        Assert.False(log.Contains("state.legacy_migrated"));
    }

    [Fact]
    public void DoesNotDeleteTheLegacyFileWhenTheBackupDirectoryIsRejected()
    {
        using var directory = new TemporaryDirectory();
        var legacyDirectory = Path.Combine(directory.Path, "local");
        var controlledDirectory = Path.Combine(directory.Path, "programdata");
        var backupDirectory = Path.Combine(directory.Path, "programdata", "legacy");
        Directory.CreateDirectory(legacyDirectory);
        Directory.CreateDirectory(controlledDirectory);
        var legacyPath = Path.Combine(legacyDirectory, "state.json");
        var controlledPath = Path.Combine(controlledDirectory, "state.json");
        var log = new RecordingLog();
        new StateJournal(legacyPath, log).Write(
            StateDocument.CreateDisconnected(
                Timestamp,
                [new JournalEntry(@"PCI\VEN_8086&DEV_0001", "{0000}", "Ethernet", WasEnabled: true)]));
        var originalBytes = File.ReadAllBytes(legacyPath);

        var storage = new AcceptBackupStorage { RejectPath = backupDirectory };

        var result = LegacyJournalMigrator.Migrate(legacyPath, controlledPath, backupDirectory, storage, log);

        Assert.Equal(LegacyMigrationOutcome.Failed, result.Outcome);
        Assert.Equal("backup_directory", result.Detail);
        Assert.True(File.Exists(legacyPath));
        Assert.Equal(originalBytes, File.ReadAllBytes(legacyPath));
        Assert.False(File.Exists(controlledPath));
        Assert.True(log.Contains("state.legacy_migration_failed"));
    }

    [Fact]
    public void SkipsMigrationWhenAProtectedJournalAlreadyExists()
    {
        using var directory = new TemporaryDirectory();
        var legacyDirectory = Path.Combine(directory.Path, "local");
        var controlledDirectory = Path.Combine(directory.Path, "programdata");
        var backupDirectory = Path.Combine(directory.Path, "programdata", "legacy");
        Directory.CreateDirectory(legacyDirectory);
        Directory.CreateDirectory(controlledDirectory);
        Directory.CreateDirectory(backupDirectory);
        var legacyPath = Path.Combine(legacyDirectory, "state.json");
        var controlledPath = Path.Combine(controlledDirectory, "state.json");
        var log = new RecordingLog();
        var legacyDoc = StateDocument.CreateDisconnected(
            Timestamp,
            [new JournalEntry(@"PCI\VEN_LEGACY", "{1111}", "Legacy", WasEnabled: true)]);
        var controlledDoc = StateDocument.CreateDisconnected(
            Timestamp,
            [new JournalEntry(@"PCI\VEN_CONTROLLED", "{2222}", "Controlled", WasEnabled: true)]);
        new StateJournal(legacyPath, log).Write(legacyDoc);
        new StateJournal(controlledPath, log).Write(controlledDoc);
        var legacyBytes = File.ReadAllBytes(legacyPath);
        var controlledBytes = File.ReadAllBytes(controlledPath);

        var result = LegacyJournalMigrator.Migrate(
            legacyPath,
            controlledPath,
            backupDirectory,
            new AcceptBackupStorage(),
            log);

        Assert.Equal(LegacyMigrationOutcome.SkippedControlledExists, result.Outcome);
        Assert.Equal(legacyBytes, File.ReadAllBytes(legacyPath));
        Assert.Equal(controlledBytes, File.ReadAllBytes(controlledPath));
        Assert.True(log.Contains("state.legacy_skipped"));
    }

    [Fact]
    public void ReturnsNoneWhenNoLegacyJournalExists()
    {
        using var directory = new TemporaryDirectory();
        var legacyPath = Path.Combine(directory.Path, "state.json");
        var controlledPath = Path.Combine(directory.Path, "programdata", "state.json");
        var backupDirectory = Path.Combine(directory.Path, "programdata", "legacy");
        var log = new RecordingLog();

        var result = LegacyJournalMigrator.Migrate(
            legacyPath,
            controlledPath,
            backupDirectory,
            new AcceptBackupStorage(),
            log);

        Assert.Equal(LegacyMigrationOutcome.None, result.Outcome);
        Assert.False(File.Exists(controlledPath));
        Assert.Empty(log.Events);
    }

    private sealed class AcceptBackupStorage : IStorageSecurity
    {
        public string? RejectPath { get; init; }

        public StorageDirectorySnapshot Inspect(string path) =>
            string.Equals(path, RejectPath, StringComparison.OrdinalIgnoreCase)
                ? StorageTestData.Valid(path) with { IsDirectory = false }
                : StorageTestData.Valid(path);

        public bool TryCreateDirectory(string path) => throw new InvalidOperationException("not expected");
    }
}
