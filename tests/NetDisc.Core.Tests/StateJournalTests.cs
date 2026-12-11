// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using NetDisc.Core.State;
using Xunit;

namespace NetDisc.Core.Tests;

/// <summary>
/// Covers the write-ahead journal: the round trip the next start relies on, the
/// quarantine of a file that cannot be used, and the guarantee that a write
/// leaves no half-written file behind.
/// </summary>
public sealed class StateJournalTests
{
    private const string Timestamp = "2026-12-06T00:00:00.000Z";

    [Fact]
    public void ReportsMissingWhenNoFileExists()
    {
        using var directory = new TemporaryDirectory();
        var journal = CreateJournal(directory, out var log);

        var read = journal.Read();

        Assert.Equal(JournalStatus.Missing, read.Status);
        Assert.Null(read.Document);
        Assert.False(journal.Exists);
        Assert.Empty(log.Events);
    }

    [Fact]
    public void RoundTripsEveryRecordedField()
    {
        using var directory = new TemporaryDirectory();
        var journal = CreateJournal(directory, out _);
        var entries = new List<JournalEntry>
        {
            new(@"PCI\VEN_8086&DEV_15F3", "{1A2B}", "Ethernet", WasEnabled: true),
            new(@"USB\VID_0BDA", "{3C4D}", "Ethernet 2", WasEnabled: false),
        };

        journal.Write(StateDocument.CreateDisconnected(Timestamp, entries));
        var read = journal.Read();

        Assert.Equal(JournalStatus.Loaded, read.Status);
        Assert.NotNull(read.Document);
        Assert.Equal(StateDocument.CurrentVersion, read.Document!.Version);
        Assert.Equal(JournalMode.Disconnected, read.Document.Mode);
        Assert.Equal(Timestamp, read.Document.UpdatedUtc);
        Assert.Equal(2, read.Document.Entries.Count);
        Assert.Equal(@"PCI\VEN_8086&DEV_15F3", read.Document.Entries[0].PnpDeviceId);
        Assert.Equal("{1A2B}", read.Document.Entries[0].InterfaceId);
        Assert.Equal("Ethernet", read.Document.Entries[0].ConnectionName);
        Assert.True(read.Document.Entries[0].WasEnabled);
        Assert.False(read.Document.Entries[1].WasEnabled);
    }

    [Fact]
    public void WriteReplacesThePreviousDocumentAndLeavesNoTemporaryFile()
    {
        using var directory = new TemporaryDirectory();
        var journal = CreateJournal(directory, out _);
        var path = Path.Combine(directory.Path, "state.json");

        journal.Write(StateDocument.CreateDisconnected(Timestamp, [Entry("first")]));
        journal.Write(StateDocument.CreateDisconnected(Timestamp, [Entry("second")]));

        var read = journal.Read();
        Assert.Equal("second", read.Document!.Entries[0].ConnectionName);
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public void WriteCreatesTheParentDirectory()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Path, "nested", "deeper", "state.json");
        var journal = new StateJournal(path, new RecordingLog());

        journal.Write(StateDocument.CreateDisconnected(Timestamp, [Entry("only")]));

        Assert.True(File.Exists(path));
    }

    [Fact]
    public void QuarantinesInvalidJsonAndLeavesNoJournal()
    {
        using var directory = new TemporaryDirectory();
        var journal = CreateJournal(directory, out var log);
        var path = Path.Combine(directory.Path, "state.json");
        File.WriteAllText(path, "{ this is not json");

        var read = journal.Read();

        Assert.Equal(JournalStatus.Unreadable, read.Status);
        Assert.Null(read.Document);
        Assert.False(File.Exists(path));
        Assert.True(log.Contains("state.quarantined"));
        Assert.Single(Directory.GetFiles(directory.Path, "state.json.corrupt-*"));
    }

    [Fact]
    public void QuarantinesAnUnsupportedVersion()
    {
        using var directory = new TemporaryDirectory();
        var journal = CreateJournal(directory, out var log);
        var path = Path.Combine(directory.Path, "state.json");
        File.WriteAllText(
            path,
            string.Create(
                CultureInfo.InvariantCulture,
                $"{{\"version\":2,\"mode\":\"disconnected\",\"updated_utc\":\"{Timestamp}\",\"entries\":[]}}"));

        var read = journal.Read();

        Assert.Equal(JournalStatus.Unreadable, read.Status);
        Assert.False(File.Exists(path));
        Assert.True(log.Contains("state.quarantined"));
    }

    [Fact]
    public void QuarantinesADocumentWithoutEntries()
    {
        using var directory = new TemporaryDirectory();
        var journal = CreateJournal(directory, out var log);
        var path = Path.Combine(directory.Path, "state.json");
        File.WriteAllText(
            path,
            string.Create(
                CultureInfo.InvariantCulture,
                $"{{\"version\":1,\"mode\":\"disconnected\",\"updated_utc\":\"{Timestamp}\",\"entries\":null}}"));

        var read = journal.Read();

        Assert.Equal(JournalStatus.Unreadable, read.Status);
        Assert.False(File.Exists(path));
        Assert.True(log.Contains("state.quarantined"));
    }

    [Fact]
    public void QuarantinesAnEmptyDocument()
    {
        using var directory = new TemporaryDirectory();
        var journal = CreateJournal(directory, out var log);
        var path = Path.Combine(directory.Path, "state.json");
        File.WriteAllText(path, "null");

        var read = journal.Read();

        Assert.Equal(JournalStatus.Unreadable, read.Status);
        Assert.False(File.Exists(path));
        Assert.True(log.Contains("state.quarantined"));
    }

    [Fact]
    public void ClearRemovesTheJournalAndIsIdempotent()
    {
        using var directory = new TemporaryDirectory();
        var journal = CreateJournal(directory, out _);

        journal.Write(StateDocument.CreateDisconnected(Timestamp, [Entry("only")]));
        Assert.True(journal.Exists);

        journal.Clear();
        journal.Clear();

        Assert.False(journal.Exists);
        Assert.Equal(JournalStatus.Missing, journal.Read().Status);
    }

    [Fact]
    public void WrittenDocumentIsReadableAsJsonWithSnakeCaseNames()
    {
        using var directory = new TemporaryDirectory();
        var journal = CreateJournal(directory, out _);

        journal.Write(StateDocument.CreateDisconnected(Timestamp, [Entry("only")]));
        var text = File.ReadAllText(Path.Combine(directory.Path, "state.json"));

        using var parsed = JsonDocument.Parse(text);
        var root = parsed.RootElement;

        Assert.Equal(1, root.GetProperty("version").GetInt32());
        Assert.Equal("disconnected", root.GetProperty("mode").GetString());
        Assert.Equal(Timestamp, root.GetProperty("updated_utc").GetString());

        var entry = root.GetProperty("entries")[0];
        Assert.True(entry.TryGetProperty("pnp_device_id", out _));
        Assert.True(entry.TryGetProperty("interface_id", out _));
        Assert.True(entry.TryGetProperty("connection_name", out _));
        Assert.True(entry.TryGetProperty("was_enabled", out _));
    }

    private static StateJournal CreateJournal(TemporaryDirectory directory, out RecordingLog log)
    {
        log = new RecordingLog();
        return new StateJournal(Path.Combine(directory.Path, "state.json"), log);
    }

    private static JournalEntry Entry(string name) =>
        new(@"PCI\VEN_8086&DEV_0001", "{0000-0000}", name, WasEnabled: true);
}
