// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using System.IO;
using System.Text;
using NetDisc.Core.Storage;

namespace NetDisc.Core.Logging;

/// <summary>
/// Append-only log with daily files, size based rotation and a retention
/// window. Every failure is swallowed: the tray application must keep working
/// when the log directory is read-only or the disk is full.
/// </summary>
public sealed class FileAppLog : IAppLog, IDisposable
{
    private const long MaxBytesPerFile = 1024 * 1024;
    private const int RetentionDays = 7;
    private const string FilePrefix = "netdisc-";
    private const string ArchiveSuffix = ".1.log";

    private static readonly UTF8Encoding Utf8WithoutBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly object _gate = new();
    private readonly string _directory;
    private StreamWriter? _writer;
    private string? _currentPath;
    private DateOnly _currentDate;
    private long _bytesWritten;
    private bool _disposed;

    /// <summary>Creates a log that writes into <paramref name="directory"/>.</summary>
    public FileAppLog(string directory)
    {
        _directory = directory ?? throw new ArgumentNullException(nameof(directory));
        TryDeleteExpiredFiles();
    }

    /// <inheritdoc />
    public void LogInfo(string eventName, params (string Key, object? Value)[] fields) =>
        Write("INFO", eventName, null, fields);

    /// <inheritdoc />
    public void LogWarning(string eventName, params (string Key, object? Value)[] fields) =>
        Write("WARN", eventName, null, fields);

    /// <inheritdoc />
    public void LogError(string eventName, Exception? exception, params (string Key, object? Value)[] fields) =>
        Write("ERROR", eventName, exception, fields);

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        lock (_gate)
        {
            CloseWriter();
        }

        GC.SuppressFinalize(this);
    }

    private void Write(string level, string eventName, Exception? exception, (string Key, object? Value)[] fields)
    {
        if (_disposed)
        {
            return;
        }

        var line = BuildLine(level, eventName, exception, fields);

        lock (_gate)
        {
            try
            {
                EnsureWriter();
                _writer!.WriteLine(line);
                _writer.Flush();
                _bytesWritten += Utf8WithoutBom.GetByteCount(line) + Utf8WithoutBom.GetByteCount(_writer.NewLine);
            }
            catch (IOException)
            {
                CloseWriter();
            }
            catch (UnauthorizedAccessException)
            {
                CloseWriter();
            }
        }
    }

    private static string BuildLine(
        string level,
        string eventName,
        Exception? exception,
        (string Key, object? Value)[] fields)
    {
        var builder = new StringBuilder(160);
        builder.Append(DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture));
        builder.Append(' ').Append(level);
        builder.Append(' ').Append(Sanitize(eventName));

        foreach (var (key, value) in fields)
        {
            builder.Append(' ').Append(Sanitize(key)).Append('=').Append(Sanitize(FormatValue(value)));
        }

        if (exception is not null)
        {
            // Exception messages routinely embed absolute paths, and a path can
            // contain the user name. Record the code-defined type name and the
            // HRESULT only; the free-form message stays out of the log.
            builder.Append(" exception=").Append(Sanitize(exception.GetType().Name));
            builder.Append(" hresult=0x").Append(exception.HResult.ToString("X8", CultureInfo.InvariantCulture));
        }

        return builder.ToString();
    }

    private static string FormatValue(object? value) => value switch
    {
        null => "null",
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        bool flag => flag ? "true" : "false",
        _ => value.ToString() ?? "null",
    };

    /// <summary>
    /// Keeps a field value inside a single <c>key=value</c> token. Whitespace,
    /// control and format characters (including CR, LF and TAB), <c>=</c> and
    /// both quote characters become <c>_</c>, so field content can neither
    /// forge another field nor start a new line. Non-ASCII letters in a
    /// connection name are kept as they are.
    /// </summary>
    private static string Sanitize(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "-";
        }

        var builder = new StringBuilder(value.Length);
        foreach (var character in value)
        {
            builder.Append(IsUnsafe(character) ? '_' : character);
        }

        return builder.ToString();
    }

    private static bool IsUnsafe(char character) =>
        char.IsControl(character)
        || char.IsWhiteSpace(character)
        || character is '=' or '"' or '\''
        || CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.Format;

    private void EnsureWriter()
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var path = Path.Combine(
            _directory,
            string.Create(CultureInfo.InvariantCulture, $"{FilePrefix}{today:yyyyMMdd}.log"));

        if (_writer is not null && _currentDate == today && string.Equals(_currentPath, path, StringComparison.Ordinal))
        {
            if (_bytesWritten < MaxBytesPerFile)
            {
                return;
            }

            // Earlier versions reopened the same path here, so the file grew
            // without limit. Move the full file aside before opening a new one.
            CloseWriter();
            TryArchiveCurrentFile(path);
        }
        else
        {
            CloseWriter();
        }

        if (PathSafety.HasReparsePointInPath(_directory) || PathSafety.HasReparsePointInPath(path))
        {
            throw new IOException("The log path contains a reparse point.");
        }

        Directory.CreateDirectory(_directory);

        if (PathSafety.HasReparsePointInPath(path))
        {
            throw new IOException("The log path contains a reparse point.");
        }

        var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        _bytesWritten = stream.Length;
        _currentPath = path;
        _currentDate = today;
        _writer = new StreamWriter(stream, Utf8WithoutBom)
        {
            AutoFlush = false,
        };
    }

    /// <summary>
    /// Moves the current daily file to <c>netdisc-yyyyMMdd.1.log</c>, replacing a
    /// previous archive of the same name. Only one archive per day is kept, so a
    /// day of logging is bounded at two files instead of growing forever. A
    /// failure leaves the file in place; logging continues to it rather than
    /// dropping records.
    /// </summary>
    private static void TryArchiveCurrentFile(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return;
            }

            var archive = Path.ChangeExtension(path, ArchiveSuffix);

            if (PathSafety.HasReparsePointInPath(path) || PathSafety.HasReparsePointInPath(archive))
            {
                return;
            }

            File.Move(path, archive, overwrite: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private void CloseWriter()
    {
        if (_writer is null)
        {
            return;
        }

        try
        {
            _writer.Dispose();
        }
        catch (IOException)
        {
        }

        _writer = null;
    }

    private void TryDeleteExpiredFiles()
    {
        try
        {
            if (!Directory.Exists(_directory))
            {
                return;
            }

            var threshold = DateTime.UtcNow.AddDays(-RetentionDays);

            foreach (var path in Directory.EnumerateFiles(_directory, FilePrefix + "*"))
            {
                if (File.GetLastWriteTimeUtc(path) < threshold && !PathSafety.HasReparsePointInPath(path))
                {
                    File.Delete(path);
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
