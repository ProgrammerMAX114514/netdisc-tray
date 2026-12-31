// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using NetDisc.Core.Logging;
using NetDisc.Core.Storage;

namespace NetDisc.Core.State;

/// <summary>Result of reading the journal.</summary>
public enum JournalStatus
{
    /// <summary>No journal exists, so there is no unfinished operation.</summary>
    Missing = 0,

    /// <summary>A valid document was read.</summary>
    Loaded,

    /// <summary>A file exists but cannot be used.</summary>
    Unreadable,
}

/// <summary>Outcome of a journal read.</summary>
/// <param name="Status">What was found.</param>
/// <param name="Document">The document when <paramref name="Status"/> is <see cref="JournalStatus.Loaded"/>.</param>
/// <param name="Reason">Validation failure token, or the exception type name for an I/O failure.</param>
public readonly record struct JournalReadResult(JournalStatus Status, StateDocument? Document, string? Reason = null);

/// <summary>
/// Persists the write-ahead journal that records which adapters the tool is
/// about to disable.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Write"/> throws on failure, unlike <see cref="IAppLog"/>. The
/// journal is the only record of which adapters this tool disabled, so a
/// journal that cannot be written must stop the operation before any adapter is
/// touched. A log line, by contrast, may be dropped.
/// </para>
/// <para>
/// That same ordering is what makes <see cref="JournalStatus.Unreadable"/> safe
/// to treat as "do nothing": the file is written before the first adapter
/// change, so a file that exists but does not parse indicates a crash before the
/// switch, not a half-finished switch.
/// </para>
/// <para>
/// <see cref="Read"/> validates the document against the schema before using it
/// and moves an invalid file aside so the next start is not blocked by it.
/// <see cref="Inspect"/> applies the same validation with side-effect freedom:
/// it never creates, logs, renames or deletes anything, which is what read-only
/// diagnostics use.
/// </para>
/// </remarks>
public sealed class StateJournal
{
    /// <summary>Largest journal file accepted for reading, in bytes.</summary>
    internal const int MaxDocumentBytes = 1024 * 1024;

    /// <summary>Largest number of entries accepted in a journal document.</summary>
    internal const int MaxEntries = 1024;

    /// <summary>Largest PnP device id accepted in a journal entry, in characters.</summary>
    internal const int MaxPnpDeviceIdLength = 512;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly string _path;
    private readonly IAppLog _log;

    /// <summary>Creates a journal backed by <paramref name="path"/>.</summary>
    public StateJournal(string path, IAppLog log)
    {
        _path = path ?? throw new ArgumentNullException(nameof(path));
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    /// <summary>Absolute path of the journal file.</summary>
    public string FilePath => _path;

    /// <summary>True when a journal file is present.</summary>
    public bool Exists => File.Exists(_path);

    /// <summary>
    /// Reads the journal. An invalid file is moved aside so that the next start
    /// is not blocked by the same file again.
    /// </summary>
    public JournalReadResult Read() => Load(quarantine: true, logFailures: true);

    /// <summary>
    /// Validates the journal without changing anything: no directory or log is
    /// created, no file is renamed or deleted, and no log line is written. Used
    /// by read-only diagnostics.
    /// </summary>
    public JournalReadResult Inspect() => Load(quarantine: false, logFailures: false);

    private JournalReadResult Load(bool quarantine, bool logFailures)
    {
        if (PathSafety.HasReparsePointInPath(_path))
        {
            if (logFailures)
            {
                _log.LogWarning("state.reparse_point");
            }

            return new JournalReadResult(JournalStatus.Unreadable, null, "reparse_point");
        }

        if (!File.Exists(_path))
        {
            return new JournalReadResult(JournalStatus.Missing, null);
        }

        try
        {
            // Read at most MaxDocumentBytes + 1 bytes. Length is checked before
            // allocating or reading so an oversized file costs one metadata
            // call; the bounded read also covers a file that grows after that
            // check. The handle is closed before any quarantine so the rename
            // in Quarantine can succeed.
            byte[] buffer;
            var total = 0;
            var oversized = false;

            using (var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (stream.Length > MaxDocumentBytes)
                {
                    buffer = Array.Empty<byte>();
                    oversized = true;
                }
                else
                {
                    buffer = new byte[MaxDocumentBytes + 1];

                    while (total < buffer.Length)
                    {
                        var read = stream.Read(buffer, total, buffer.Length - total);
                        if (read == 0)
                        {
                            break;
                        }

                        total += read;
                    }

                    if (total > MaxDocumentBytes)
                    {
                        oversized = true;
                    }
                }
            }

            if (oversized)
            {
                return Invalid("oversized", quarantine);
            }

            using var document = JsonDocument.Parse(new ReadOnlyMemory<byte>(buffer, 0, total));
            if (!TryBuild(document.RootElement, out var state, out var reason))
            {
                return Invalid(reason, quarantine);
            }

            return new JournalReadResult(JournalStatus.Loaded, state);
        }
        catch (FileNotFoundException)
        {
            return new JournalReadResult(JournalStatus.Missing, null);
        }
        catch (DirectoryNotFoundException)
        {
            return new JournalReadResult(JournalStatus.Missing, null);
        }
        catch (JsonException)
        {
            return Invalid("invalid_json", quarantine);
        }
        catch (IOException exception)
        {
            return IoFailure(exception, logFailures);
        }
        catch (UnauthorizedAccessException exception)
        {
            return IoFailure(exception, logFailures);
        }
    }

    private static bool TryBuild(JsonElement root, out StateDocument? document, out string reason)
    {
        document = null;

        if (root.ValueKind != JsonValueKind.Object)
        {
            reason = "invalid_document";
            return false;
        }

        if (!root.TryGetProperty("version", out var versionElement)
            || versionElement.ValueKind != JsonValueKind.Number
            || !versionElement.TryGetInt32(out var version)
            || version != StateDocument.CurrentVersion)
        {
            reason = "unsupported_version";
            return false;
        }

        if (!root.TryGetProperty("mode", out var modeElement)
            || modeElement.ValueKind != JsonValueKind.String
            || !string.Equals(modeElement.GetString(), "disconnected", StringComparison.OrdinalIgnoreCase))
        {
            reason = "invalid_mode";
            return false;
        }

        if (!root.TryGetProperty("updated_utc", out var updatedElement)
            || updatedElement.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(updatedElement.GetString()))
        {
            reason = "invalid_updated_utc";
            return false;
        }

        if (!root.TryGetProperty("entries", out var entriesElement)
            || entriesElement.ValueKind != JsonValueKind.Array)
        {
            reason = "missing_entries";
            return false;
        }

        var count = entriesElement.GetArrayLength();

        if (count == 0)
        {
            reason = "empty_entries";
            return false;
        }

        if (count > MaxEntries)
        {
            reason = "too_many_entries";
            return false;
        }

        var entries = new List<JournalEntry>(count);

        foreach (var item in entriesElement.EnumerateArray())
        {
            if (!TryBuildEntry(item, out var entry))
            {
                reason = "invalid_entry";
                return false;
            }

            entries.Add(entry!);
        }

        document = new StateDocument(
            StateDocument.CurrentVersion,
            JournalMode.Disconnected,
            updatedElement.GetString()!,
            entries);
        reason = "ok";
        return true;
    }

    private static bool TryBuildEntry(JsonElement element, out JournalEntry? entry)
    {
        entry = null;

        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (!element.TryGetProperty("interface_id", out var idElement)
            || idElement.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var interfaceId = idElement.GetString();

        if (string.IsNullOrWhiteSpace(interfaceId)
            || string.IsNullOrWhiteSpace(interfaceId.Trim().Trim('{', '}')))
        {
            return false;
        }

        if (!element.TryGetProperty("connection_name", out var nameElement)
            || nameElement.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var connectionName = nameElement.GetString();

        if (string.IsNullOrWhiteSpace(connectionName))
        {
            return false;
        }

        if (!element.TryGetProperty("pnp_device_id", out var pnpElement))
        {
            return false;
        }

        string? pnpDeviceId;

        if (pnpElement.ValueKind == JsonValueKind.Null)
        {
            pnpDeviceId = null;
        }
        else if (pnpElement.ValueKind == JsonValueKind.String)
        {
            pnpDeviceId = pnpElement.GetString();

            if (pnpDeviceId is not null
                && (pnpDeviceId.Length > MaxPnpDeviceIdLength || ContainsControlCharacter(pnpDeviceId)))
            {
                return false;
            }
        }
        else
        {
            return false;
        }

        if (!element.TryGetProperty("was_enabled", out var wasEnabledElement)
            || (wasEnabledElement.ValueKind != JsonValueKind.True
                && wasEnabledElement.ValueKind != JsonValueKind.False))
        {
            return false;
        }

        entry = new JournalEntry(pnpDeviceId, interfaceId, connectionName, wasEnabledElement.GetBoolean());
        return true;
    }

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

    /// <summary>
    /// Writes the document atomically: the payload goes to a sibling file that
    /// is flushed to disk, then replaces the journal in one rename.
    /// </summary>
    /// <exception cref="IOException">The directory or the file could not be written.</exception>
    /// <exception cref="UnauthorizedAccessException">The process may not write the file.</exception>
    public void Write(StateDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        if (PathSafety.HasReparsePointInPath(_path))
        {
            throw new IOException("The journal path contains a reparse point.");
        }

        var directory = Path.GetDirectoryName(Path.GetFullPath(_path));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        if (PathSafety.HasReparsePointInPath(_path))
        {
            throw new IOException("The journal path contains a reparse point.");
        }

        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";

        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, document, SerializerOptions);
                stream.Flush(flushToDisk: true);
            }

            if (PathSafety.HasReparsePointInPath(_path))
            {
                throw new IOException("The journal path contains a reparse point.");
            }

            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            TryDeleteTemporary(temporary);
        }
    }

    /// <summary>Removes the journal. A failure is harmless: the next start reconciles again.</summary>
    public void Clear()
    {
        try
        {
            if (PathSafety.HasReparsePointInPath(_path))
            {
                return;
            }

            File.Delete(_path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void TryDeleteTemporary(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private JournalReadResult Invalid(string reason, bool quarantine) =>
        quarantine
            ? Quarantine(reason)
            : new JournalReadResult(JournalStatus.Unreadable, null, reason);

    private JournalReadResult IoFailure(Exception exception, bool logFailures)
    {
        var reason = exception.GetType().Name;

        if (logFailures)
        {
            // The file exists but could not be opened. That is not evidence of
            // a half-finished switch, so the document is left where it is and
            // the caller is told to do nothing rather than to start enabling
            // adapters.
            _log.LogWarning("state.read_failed", ("reason", reason));
        }

        return new JournalReadResult(JournalStatus.Unreadable, null, reason);
    }

    private JournalReadResult Quarantine(string reason)
    {
        var stamp = DateTime.UtcNow.ToString("yyyyMMddTHHmmssfff", CultureInfo.InvariantCulture);
        var target = _path + ".corrupt-" + stamp;

        try
        {
            File.Move(_path, target, overwrite: true);
            _log.LogWarning("state.quarantined", ("reason", reason), ("file", Path.GetFileName(target)));
        }
        catch (IOException exception)
        {
            _log.LogError("state.quarantine_failed", exception, ("reason", reason));
        }
        catch (UnauthorizedAccessException exception)
        {
            _log.LogError("state.quarantine_failed", exception, ("reason", reason));
        }

        return new JournalReadResult(JournalStatus.Unreadable, null, reason);
    }
}
