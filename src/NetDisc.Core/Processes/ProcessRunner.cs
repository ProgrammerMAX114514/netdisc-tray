// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace NetDisc.Core.Processes;

/// <summary>Outcome of a child process run.</summary>
/// <param name="ExitCode">Exit code, or -1 when the process was killed.</param>
/// <param name="StandardOutput">Captured standard output, truncated.</param>
/// <param name="StandardError">Captured standard error, truncated.</param>
/// <param name="TimedOut">True when the timeout expired and the process was killed.</param>
public sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError, bool TimedOut)
{
    /// <summary>True when the process exited with code 0 before the timeout.</summary>
    public bool Succeeded => !TimedOut && ExitCode == 0;
}

/// <summary>Runs a child process without going through a command shell.</summary>
public interface IProcessRunner
{
    /// <summary>Runs <paramref name="fileName"/> with the given arguments.</summary>
    Task<ProcessResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Runs a child process using <see cref="ProcessStartInfo.ArgumentList"/>, so an
/// argument is never pasted into a command line by hand.
/// </summary>
/// <remarks>
/// The output is captured for diagnostics only. Nothing parses it: localized
/// console text is not a contract, and the caller decides success from the exit
/// code and from re-reading the device state. The executable must be a fully
/// qualified path and the child always starts in the system directory, so
/// neither the working directory nor the search path can redirect it.
/// </remarks>
public sealed class ProcessRunner : IProcessRunner
{
    /// <summary>Characters kept from each stream, to bound a log line.</summary>
    public const int MaxCapturedCharacters = 4096;

    /// <inheritdoc />
    public async Task<ProcessResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(arguments);

        if (!Path.IsPathFullyQualified(fileName))
        {
            // A bare name would be resolved through the caller's working
            // directory and search path, which an unelevated process can
            // influence. Elevated tools only start an absolute path.
            throw new ArgumentException("The child process must be started by a fully qualified path.", nameof(fileName));
        }

        var startInfo = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Environment.SystemDirectory,
        };

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };

        if (!process.Start())
        {
            throw new InvalidOperationException($"The process {fileName} could not be started.");
        }

        // Cancellation is expressed by killing the process, not by cancelling
        // the read: after a kill both streams still have to be drained so the
        // pipes close and the process object can be released.
        var outputTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var errorTask = process.StandardError.ReadToEndAsync(CancellationToken.None);

        using var timeoutSource = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token);

        var timedOut = false;

        try
        {
            await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutSource.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            timedOut = true;
            TryKill(process);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            throw;
        }

        // Drain both streams even after a kill: an undrained pipe keeps the
        // process object alive and can block the next call.
        var standardOutput = await outputTask.ConfigureAwait(false);
        var standardError = await errorTask.ConfigureAwait(false);

        return new ProcessResult(
            timedOut ? -1 : ReadExitCode(process),
            Truncate(standardOutput),
            Truncate(standardError),
            timedOut);
    }

    private static int ReadExitCode(Process process)
    {
        try
        {
            return process.HasExited ? process.ExitCode : -1;
        }
        catch (InvalidOperationException)
        {
            return -1;
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // The process exited between the check and the kill.
        }
        catch (NotSupportedException)
        {
        }
        catch (Win32Exception)
        {
        }
    }

    private static string Truncate(string value) =>
        value.Length <= MaxCapturedCharacters ? value : value[..MaxCapturedCharacters];
}
