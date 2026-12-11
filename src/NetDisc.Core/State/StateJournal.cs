// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using NetDisc.Core.Logging;

namespace NetDisc.Core.State;

/// <summary>Result of reading the journal.</summary>
public enum JournalStatus
{
    /// <summary>No journal exists, so there is no unfinished operation.</summary>
    Missing = 0,

    /// <summary>A valid document was read.</summary>
    Loaded,

    /// <summary>A file exists but cannot be used. It has been moved aside.</summary>
    Unreadable,
}

/// <summary>Outcome of a journal read.</summary>
/// <param name="Status">What was found.</param>
/// <param name="Document">The document when <paramref name="Status"/> is <see cref="JournalStatus.Loaded"/>.</param>
public readonly record struct JournalReadResult(JournalStatus Status, StateDocument? Document);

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
/// </remarks>
public sealed class StateJournal
{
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
    /// Reads the journal. An unreadable file is moved aside so that the next
    /// start is not blocked by the same file again.
    /// </summary>
    public JournalReadResult Read()
    {
        if (!File.Exists(_path))
        {
            return new JournalReadResult(JournalStatus.Missing, null);
        }

        try
        {
            // The stream is closed before any decision is acted on. Quarantine
            // renames the file, and a rename fails while this handle is open, so
            // a document that is read but then rejected would be quarantined on
            // the next start instead of this one.
            StateDocument? document;

            using (var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                document = JsonSerializer.Deserialize<StateDocument>(stream, SerializerOptions);
            }

            if (document is null)
            {
                return Quarantine("empty_document");
            }

            if (document.Version != StateDocument.CurrentVersion)
            {
                return Quarantine("unsupported_version");
            }

            if (document.Entries is null)
            {
                return Quarantine("missing_entries");
            }

            return new JournalReadResult(JournalStatus.Loaded, document);
        }
        catch (JsonException)
        {
            return Quarantine("invalid_json");
        }
        catch (IOException exception)
        {
            return Unreadable(exception);
        }
        catch (UnauthorizedAccessException exception)
        {
            return Unreadable(exception);
        }
        catch (NotSupportedException)
        {
            return Quarantine("unsupported_document");
        }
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

        var directory = Path.GetDirectoryName(Path.GetFullPath(_path));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temporary = _path + ".tmp";

        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, document, SerializerOptions);
            stream.Flush(flushToDisk: true);
        }

        File.Move(temporary, _path, overwrite: true);
    }

    /// <summary>Removes the journal. A failure is harmless: the next start reconciles again.</summary>
    public void Clear()
    {
        try
        {
            File.Delete(_path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private JournalReadResult Unreadable(Exception exception)
    {
        // The file exists but could not be opened. That is not evidence of a
        // half-finished switch, so the document is left where it is and the
        // caller is told to do nothing rather than to start enabling adapters.
        _log.LogWarning("state.read_failed", ("reason", exception.GetType().Name));
        return new JournalReadResult(JournalStatus.Unreadable, null);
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

        return new JournalReadResult(JournalStatus.Unreadable, null);
    }
}
