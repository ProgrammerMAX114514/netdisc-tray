// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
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
/// <para>
/// The output is captured for diagnostics only. Nothing parses it: localized
/// console text is not a contract, and the caller decides success from the exit
/// code and from re-reading the device state. The executable must be a fully
/// qualified path and the child always starts in the system directory, so
/// neither the working directory nor the search path can redirect it.
/// </para>
/// <para>
/// Both streams are read incrementally into a bounded buffer: a child that
/// writes without limit is drained so it cannot block on a full pipe, but only
/// the first <see cref="MaxCapturedCharacters"/> characters are retained per
/// stream. One deadline covers starting the child, waiting for it, killing it
/// and draining the pipes. On a timeout or cancellation the process tree is
/// killed and the pipes get a short, separate drain window; if a descendant
/// still holds a pipe open (or the kill failed), the readers are cancelled, the
/// streams are closed and the call returns instead of waiting forever.
/// </para>
/// </remarks>
public sealed class ProcessRunner : IProcessRunner
{
    /// <summary>Characters kept from each stream, to bound a log line.</summary>
    public const int MaxCapturedCharacters = 4096;

    private const int StreamBufferCharacters = 1024;
    private static readonly TimeSpan DefaultKillDrainTimeout = TimeSpan.FromSeconds(2);

    private readonly Func<ProcessStartInfo, IChildProcess> _startProcess;
    private readonly TimeSpan _killDrainTimeout;

    /// <summary>Creates a runner that starts real child processes.</summary>
    public ProcessRunner()
        : this(static startInfo => new ChildProcess(startInfo), DefaultKillDrainTimeout)
    {
    }

    /// <summary>
    /// Creates a runner over a process factory. The seam exists so tests can
    /// simulate a kill that fails, a process that exits during the kill and
    /// streams that stay open after the timeout.
    /// </summary>
    internal ProcessRunner(Func<ProcessStartInfo, IChildProcess> startProcess, TimeSpan killDrainTimeout)
    {
        _startProcess = startProcess ?? throw new ArgumentNullException(nameof(startProcess));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(killDrainTimeout, TimeSpan.Zero);
        _killDrainTimeout = killDrainTimeout;
    }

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

        cancellationToken.ThrowIfCancellationRequested();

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

        using var readSource = new CancellationTokenSource();
        using var process = _startProcess(startInfo);
        var stopwatch = Stopwatch.StartNew();

        if (!process.Start())
        {
            throw new InvalidOperationException($"The process {fileName} could not be started.");
        }

        var outputCapture = new BoundedCapture(MaxCapturedCharacters);
        var errorCapture = new BoundedCapture(MaxCapturedCharacters);
        var outputTask = ReadBoundedAsync(process.StandardOutput, outputCapture, readSource.Token);
        var errorTask = ReadBoundedAsync(process.StandardError, errorCapture, readSource.Token);

        var timedOut = false;

        try
        {
            timedOut = !await WaitForExitAsync(process, stopwatch, timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            TryKill(process);
            await AbortReadersAsync(process, readSource, outputTask, errorTask).ConfigureAwait(false);
            throw;
        }

        if (timedOut)
        {
            TryKill(process);
        }

        // A timed-out child gets its own short drain window after the kill. A
        // child that exited normally is drained inside the overall deadline, so
        // a descendant holding the pipe open cannot keep the call alive either.
        var drainBudget = timedOut ? _killDrainTimeout : Remaining(timeout, stopwatch);
        bool drained;

        try
        {
            drained = await WaitForReadersAsync(outputTask, errorTask, drainBudget, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            await AbortReadersAsync(process, readSource, outputTask, errorTask).ConfigureAwait(false);
            throw;
        }

        if (!drained)
        {
            await AbortReadersAsync(process, readSource, outputTask, errorTask).ConfigureAwait(false);
            return new ProcessResult(-1, outputCapture.Snapshot(), errorCapture.Snapshot(), true);
        }

        await outputTask.ConfigureAwait(false);
        await errorTask.ConfigureAwait(false);

        return new ProcessResult(
            timedOut ? -1 : ReadExitCode(process),
            outputCapture.Snapshot(),
            errorCapture.Snapshot(),
            timedOut);
    }

    private static TimeSpan Remaining(TimeSpan timeout, Stopwatch stopwatch)
    {
        var remaining = timeout - stopwatch.Elapsed;
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    private static async Task<bool> WaitForExitAsync(
        IChildProcess process,
        Stopwatch stopwatch,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var remaining = Remaining(timeout, stopwatch);
        if (remaining <= TimeSpan.Zero)
        {
            return false;
        }

        using var timeoutSource = new CancellationTokenSource(remaining);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token);

        try
        {
            await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (timeoutSource.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private static async Task ReadBoundedAsync(
        StreamReader reader,
        BoundedCapture capture,
        CancellationToken cancellationToken)
    {
        var buffer = new char[StreamBufferCharacters];

        try
        {
            while (true)
            {
                var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    return;
                }

                capture.Append(buffer, read);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A cancelled or closed stream is expected while tearing down after
            // a timeout or a cancellation. The partial output stays captured.
        }
    }

    private static async Task<bool> WaitForReadersAsync(
        Task outputTask,
        Task errorTask,
        TimeSpan budget,
        CancellationToken cancellationToken)
    {
        var both = Task.WhenAll(outputTask, errorTask);
        if (both.IsCompleted)
        {
            return true;
        }

        if (budget <= TimeSpan.Zero)
        {
            return false;
        }

        using var delaySource = new CancellationTokenSource();
        var delay = Task.Delay(budget, delaySource.Token);

        try
        {
            var finished = await Task.WhenAny(both, delay).WaitAsync(cancellationToken).ConfigureAwait(false);
            return finished == both;
        }
        finally
        {
            delaySource.Cancel();
        }
    }

    private async Task AbortReadersAsync(
        IChildProcess process,
        CancellationTokenSource readSource,
        Task outputTask,
        Task errorTask)
    {
        readSource.Cancel();
        CloseStream(process.StandardOutput);
        CloseStream(process.StandardError);

        // The readers are bounded and swallow their I/O failures, so this wait
        // only gives them a chance to finish; it never waits without a limit.
        await WaitForReadersAsync(outputTask, errorTask, _killDrainTimeout, CancellationToken.None).ConfigureAwait(false);
    }

    private static void CloseStream(StreamReader reader)
    {
        try
        {
            reader.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (IOException)
        {
        }
    }

    private static int ReadExitCode(IChildProcess process)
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

    private static void TryKill(IChildProcess process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill();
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

    private sealed class BoundedCapture
    {
        private readonly StringBuilder _builder;
        private readonly int _limit;
        private readonly object _gate = new();

        public BoundedCapture(int limit)
        {
            _limit = limit;
            _builder = new StringBuilder(Math.Min(limit, StreamBufferCharacters));
        }

        public void Append(char[] buffer, int count)
        {
            lock (_gate)
            {
                var room = _limit - _builder.Length;
                if (room <= 0)
                {
                    return;
                }

                _builder.Append(buffer, 0, Math.Min(count, room));
            }
        }

        public string Snapshot()
        {
            lock (_gate)
            {
                return _builder.ToString();
            }
        }
    }
}

/// <summary>Child process operations used by <see cref="ProcessRunner"/>.</summary>
internal interface IChildProcess : IDisposable
{
    StreamReader StandardOutput { get; }

    StreamReader StandardError { get; }

    bool HasExited { get; }

    int ExitCode { get; }

    bool Start();

    Task WaitForExitAsync(CancellationToken cancellationToken);

    void Kill();
}

/// <summary>Real child process behind <see cref="IChildProcess"/>.</summary>
internal sealed class ChildProcess : IChildProcess
{
    private readonly Process _process;

    public ChildProcess(ProcessStartInfo startInfo)
    {
        _process = new Process { StartInfo = startInfo };
    }

    public StreamReader StandardOutput => _process.StandardOutput;

    public StreamReader StandardError => _process.StandardError;

    public bool HasExited => _process.HasExited;

    public int ExitCode => _process.ExitCode;

    public bool Start() => _process.Start();

    public Task WaitForExitAsync(CancellationToken cancellationToken) => _process.WaitForExitAsync(cancellationToken);

    public void Kill() => _process.Kill(entireProcessTree: true);

    public void Dispose() => _process.Dispose();
}
