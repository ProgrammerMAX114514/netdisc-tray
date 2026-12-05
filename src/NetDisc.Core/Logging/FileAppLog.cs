// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using System.IO;
using System.Text;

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

    private readonly object _gate = new();
    private readonly string _directory;
    private StreamWriter? _writer;
    private string? _currentPath;
    private DateOnly _currentDate;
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
            builder.Append(" exception=").Append(Sanitize(exception.GetType().Name));
            builder.Append(" message=").Append(Sanitize(exception.Message));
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

    private static string Sanitize(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "-";
        }

        var builder = new StringBuilder(value.Length);
        foreach (var character in value)
        {
            builder.Append(character switch
            {
                '\r' or '\n' => ' ',
                ' ' => '_',
                _ => character,
            });
        }

        return builder.ToString();
    }

    private void EnsureWriter()
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var path = Path.Combine(
            _directory,
            string.Create(CultureInfo.InvariantCulture, $"{FilePrefix}{today:yyyyMMdd}.log"));

        if (_writer is not null && _currentDate == today && string.Equals(_currentPath, path, StringComparison.Ordinal))
        {
            if (new FileInfo(path).Length < MaxBytesPerFile)
            {
                return;
            }

            CloseWriter();
        }
        else
        {
            CloseWriter();
        }

        Directory.CreateDirectory(_directory);
        _currentPath = path;
        _currentDate = today;
        _writer = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read), Encoding.UTF8)
        {
            AutoFlush = false,
        };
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
                if (File.GetLastWriteTimeUtc(path) < threshold)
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
