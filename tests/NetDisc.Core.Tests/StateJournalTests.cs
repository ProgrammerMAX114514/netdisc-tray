// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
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

    [Fact]
    public void QuarantinesANullEntry()
    {
        AssertQuarantined(DocumentWithEntries("[null]"), "invalid_entry");
    }

    [Theory]
    [MemberData(nameof(InvalidEntries))]
    public void QuarantinesAnInvalidEntry(string entryJson)
    {
        AssertQuarantined(DocumentWithEntries("[" + entryJson + "]"), "invalid_entry");
    }

    [Fact]
    public void QuarantinesAnEntryWithAnOverlongPnpDeviceId()
    {
        var pnp = new string('x', StateJournal.MaxPnpDeviceIdLength + 1);
        var entry = "{\"pnp_device_id\":\"" + pnp
            + "\",\"interface_id\":\"{1A2B}\",\"connection_name\":\"Ethernet\",\"was_enabled\":true}";

        AssertQuarantined(DocumentWithEntries("[" + entry + "]"), "invalid_entry");
    }

    [Theory]
    [MemberData(nameof(MalformedDocuments))]
    public void QuarantinesAMalformedDocument(string json, string expectedReason)
    {
        AssertQuarantined(json, expectedReason);
    }

    [Fact]
    public void QuarantinesADocumentWithTooManyEntries()
    {
        var entries = string.Join(",", Enumerable.Repeat(ValidEntryJson, StateJournal.MaxEntries + 1));

        AssertQuarantined(DocumentWithEntries("[" + entries + "]"), "too_many_entries");
    }

    [Fact]
    public void QuarantinesAnOversizedDocument()
    {
        var json = new string(' ', StateJournal.MaxDocumentBytes + 1);

        AssertQuarantined(json, "oversized");
    }

    [Fact]
    public void InspectReportsMissingWithoutCreatingTheDirectoryOrLogging()
    {
        using var directory = new TemporaryDirectory();
        var nested = Path.Combine(directory.Path, "nested");
        var log = new RecordingLog();
        var journal = new StateJournal(Path.Combine(nested, "state.json"), log);

        var result = journal.Inspect();

        Assert.Equal(JournalStatus.Missing, result.Status);
        Assert.Null(result.Document);
        Assert.Null(result.Reason);
        Assert.False(Directory.Exists(nested));
        Assert.Empty(log.Events);
    }

    [Fact]
    public void InspectLeavesAValidDocumentUntouchedAndLogsNothing()
    {
        using var directory = new TemporaryDirectory();
        var journal = CreateJournal(directory, out var log);
        var path = Path.Combine(directory.Path, "state.json");

        journal.Write(StateDocument.CreateDisconnected(Timestamp, [Entry("Ethernet")]));
        var before = File.ReadAllBytes(path);

        var result = journal.Inspect();

        Assert.Equal(JournalStatus.Loaded, result.Status);
        Assert.Equal("Ethernet", result.Document!.Entries[0].ConnectionName);
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Single(Directory.GetFiles(directory.Path));
        Assert.Empty(log.Events);
    }

    [Fact]
    public void InspectLeavesAnInvalidDocumentInPlaceWithoutLogging()
    {
        using var directory = new TemporaryDirectory();
        var journal = CreateJournal(directory, out var log);
        var path = Path.Combine(directory.Path, "state.json");
        const string InvalidJson = "{ this is not json";
        File.WriteAllText(path, InvalidJson);

        var result = journal.Inspect();

        Assert.Equal(JournalStatus.Unreadable, result.Status);
        Assert.Equal("invalid_json", result.Reason);
        Assert.Equal(InvalidJson, File.ReadAllText(path));
        Assert.Single(Directory.GetFiles(directory.Path));
        Assert.Empty(log.Events);
    }

    [Fact]
    public void InspectReportsAnInvalidEntryWithoutMovingTheFile()
    {
        using var directory = new TemporaryDirectory();
        var journal = CreateJournal(directory, out var log);
        var path = Path.Combine(directory.Path, "state.json");
        var json = DocumentWithEntries("[null]");
        File.WriteAllText(path, json);

        var result = journal.Inspect();

        Assert.Equal(JournalStatus.Unreadable, result.Status);
        Assert.Equal("invalid_entry", result.Reason);
        Assert.Equal(json, File.ReadAllText(path));
        Assert.Single(Directory.GetFiles(directory.Path));
        Assert.Empty(log.Events);
    }

    public static TheoryData<string> InvalidEntries => new()
    {
        """{"pnp_device_id":null,"interface_id":null,"connection_name":"Ethernet","was_enabled":true}""",
        """{"pnp_device_id":null,"interface_id":"   ","connection_name":"Ethernet","was_enabled":true}""",
        """{"pnp_device_id":null,"interface_id":"{}","connection_name":"Ethernet","was_enabled":true}""",
        """{"pnp_device_id":null,"interface_id":" { } ","connection_name":"Ethernet","was_enabled":true}""",
        """{"pnp_device_id":null,"connection_name":"Ethernet","was_enabled":true}""",
        """{"pnp_device_id":null,"interface_id":"{1A2B}","connection_name":null,"was_enabled":true}""",
        """{"pnp_device_id":null,"interface_id":"{1A2B}","connection_name":"   ","was_enabled":true}""",
        """{"pnp_device_id":null,"interface_id":"{1A2B}","was_enabled":true}""",
        """{"pnp_device_id":5,"interface_id":"{1A2B}","connection_name":"Ethernet","was_enabled":true}""",
        """{"pnp_device_id":"PCI\tVEN","interface_id":"{1A2B}","connection_name":"Ethernet","was_enabled":true}""",
        """{"pnp_device_id":"PCI\\VEN","interface_id":"{1A2B}","connection_name":"Ethernet"}""",
        """{"pnp_device_id":"PCI\\VEN","interface_id":"{1A2B}","connection_name":"Ethernet","was_enabled":"true"}""",
        """{"pnp_device_id":"PCI\\VEN","interface_id":"{1A2B}","connection_name":"Ethernet","was_enabled":null}""",
        "[]",
    };

    public static TheoryData<string, string> MalformedDocuments
    {
        get
        {
            var data = new TheoryData<string, string>
            {
                { "[]", "invalid_document" },
                { "null", "invalid_document" },
                { DocumentWithEntries("{}"), "missing_entries" },
                { DocumentWithEntries("[]"), "empty_entries" },
                { RawDocument(version: "2"), "unsupported_version" },
                { RawDocument(version: "\"1\""), "unsupported_version" },
                { RawDocument(mode: "\"other\""), "invalid_mode" },
                { RawDocument(mode: "null"), "invalid_mode" },
                { RawDocument(updatedUtc: "\" \""), "invalid_updated_utc" },
                { RawDocument(updatedUtc: "null"), "invalid_updated_utc" },
                { "{\"mode\":\"disconnected\",\"updated_utc\":\"" + Timestamp + "\",\"entries\":[" + ValidEntryJson + "]}", "unsupported_version" },
                { "{\"version\":1,\"updated_utc\":\"" + Timestamp + "\",\"entries\":[" + ValidEntryJson + "]}", "invalid_mode" },
                { "{\"version\":1,\"mode\":\"disconnected\",\"entries\":[" + ValidEntryJson + "]}", "invalid_updated_utc" },
                { "{\"version\":1,\"mode\":\"disconnected\",\"updated_utc\":\"" + Timestamp + "\"}", "missing_entries" },
            };

            return data;
        }
    }

    private const string ValidEntryJson = "{\"pnp_device_id\":\"PCI\\\\VEN_8086\",\"interface_id\":\"{1A2B}\",\"connection_name\":\"Ethernet\",\"was_enabled\":true}";

    private static string RawDocument(
        string version = "1",
        string mode = "\"disconnected\"",
        string updatedUtc = "\"" + Timestamp + "\"",
        string entries = "[" + ValidEntryJson + "]") =>
        "{\"version\":" + version
        + ",\"mode\":" + mode
        + ",\"updated_utc\":" + updatedUtc
        + ",\"entries\":" + entries
        + "}";

    private static string DocumentWithEntries(string entries) => RawDocument(entries: entries);

    private static void AssertQuarantined(string json, string expectedReason)
    {
        using var directory = new TemporaryDirectory();
        var journal = CreateJournal(directory, out var log);
        var path = Path.Combine(directory.Path, "state.json");
        File.WriteAllText(path, json);

        var read = journal.Read();

        Assert.Equal(JournalStatus.Unreadable, read.Status);
        Assert.Equal(expectedReason, read.Reason);
        Assert.Null(read.Document);
        Assert.False(File.Exists(path));
        Assert.Single(Directory.GetFiles(directory.Path, "state.json.corrupt-*"));
        Assert.True(log.Contains("state.quarantined"));
    }

    private static StateJournal CreateJournal(TemporaryDirectory directory, out RecordingLog log)
    {
        log = new RecordingLog();
        return new StateJournal(Path.Combine(directory.Path, "state.json"), log);
    }

    private static JournalEntry Entry(string name) =>
        new(@"PCI\VEN_8086&DEV_0001", "{0000-0000}", name, WasEnabled: true);
}
