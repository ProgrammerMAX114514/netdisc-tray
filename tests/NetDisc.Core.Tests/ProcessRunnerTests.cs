// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NetDisc.Core.Processes;
using Xunit;

namespace NetDisc.Core.Tests;

/// <summary>
/// Covers the child process wrapper: exit code and stream capture, the hard
/// timeout that kills the process, cancellation, and the output bound. Only
/// system binaries are started; nothing here changes network state.
/// </summary>
/// <remarks>
/// <para>
/// Arguments are passed one per token rather than as a single command string.
/// A shell keeps the quotes around a single string and then reports 9009, which
/// is why every case here spells each token out.
/// </para>
/// <para>
/// <c>/d</c> disables the per-user AutoRun hook. Without it, a machine whose
/// <c>Command Processor</c> AutoRun value starts by calling a tool that is not on
/// the path returns that tool's failure code instead of the command's, and the
/// test measures the host's shell configuration rather than this wrapper.
/// </para>
/// </remarks>
public sealed class ProcessRunnerTests
{
    private static readonly TimeSpan ShortTimeout = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task CapturesStandardOutputAndExitCode()
    {
        var result = await RunAsync([SystemBinary("cmd.exe"), "/d", "/c", "echo", "hello"]);

        Assert.False(result.TimedOut);
        Assert.Equal(
            0,
            result.ExitCode);
        Assert.True(result.Succeeded);
        Assert.Contains("hello", result.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReportsANonZeroExitCodeWithoutTreatingItAsATimeout()
    {
        var result = await RunAsync([SystemBinary("cmd.exe"), "/d", "/c", "exit", "7"]);

        Assert.False(result.TimedOut);
        Assert.Equal(7, result.ExitCode);
        Assert.False(result.Succeeded);
    }

    [Fact]
    public async Task CapturesStandardError()
    {
        var result = await RunAsync([SystemBinary("cmd.exe"), "/d", "/c", "echo", "oops", "1>&2"]);

        Assert.Contains("oops", result.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task KillsTheProcessWhenTheTimeoutExpires()
    {
        var result = await RunAsync(
            [SystemBinary("ping.exe"), "-n", "10", "127.0.0.1"],
            TimeSpan.FromMilliseconds(700));

        Assert.True(result.TimedOut);
        Assert.Equal(-1, result.ExitCode);
        Assert.False(result.Succeeded);
    }

    [Fact]
    public async Task HonoursCancellationInsteadOfReportingATimeout()
    {
        using var source = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await RunAsync(
                [SystemBinary("ping.exe"), "-n", "10", "127.0.0.1"],
                ShortTimeout,
                source.Token));
    }

    [Fact]
    public async Task TruncatesOutputAtTheCapturedCharacterLimit()
    {
        using var directory = new TemporaryDirectory();
        var file = Path.Combine(directory.Path, "payload.txt");
        File.WriteAllText(file, new string('x', 5000));

        var result = await RunAsync([SystemBinary("cmd.exe"), "/d", "/c", "type", file]);

        Assert.Equal(ProcessRunner.MaxCapturedCharacters, result.StandardOutput.Length);
    }

    [Fact]
    public async Task StartsTheChildInTheSystemDirectory()
    {
        var result = await RunAsync([SystemBinary("cmd.exe"), "/d", "/c", "cd"]);

        Assert.True(result.Succeeded);
        Assert.Equal(Environment.SystemDirectory, result.StandardOutput.Trim(), ignoreCase: true);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task RejectsAnEmptyFileName(string fileName)
    {
        var runner = new ProcessRunner();

        await Assert.ThrowsAnyAsync<ArgumentException>(async () =>
            await runner.RunAsync(fileName, [], ShortTimeout));
    }

    [Theory]
    [InlineData("cmd.exe")]
    [InlineData(@".\cmd.exe")]
    [InlineData("C:cmd.exe")]
    public async Task RejectsANonFullyQualifiedFileName(string fileName)
    {
        var runner = new ProcessRunner();

        await Assert.ThrowsAnyAsync<ArgumentException>(async () =>
            await runner.RunAsync(fileName, ["/d", "/c", "exit", "0"], ShortTimeout));
    }

    [Fact]
    public async Task StreamsLargeOutputAndKeepsOnlyTheCapturedPrefix()
    {
        var payload = new byte[2 * 1024 * 1024];
        Array.Fill(payload, (byte)'x');
        using var output = new MemoryStream(payload, writable: false);
        using var error = new MemoryStream();
        var fake = new FakeChildProcess(output, error, _ => Task.CompletedTask);
        var runner = new ProcessRunner(_ => fake, TimeSpan.FromMilliseconds(200));

        var result = await runner.RunAsync(FakeExecutable, [], ShortTimeout);

        Assert.True(result.Succeeded);
        Assert.Equal(ProcessRunner.MaxCapturedCharacters, result.StandardOutput.Length);
        Assert.All(result.StandardOutput, character => Assert.Equal('x', character));
        Assert.Equal(output.Length, output.Position);
    }

    [Fact]
    public async Task TimesOutAndStopsReadingWhenTheKilledChildKeepsTheStreamsOpen()
    {
        using var output = new BlockingStream("partial");
        using var error = new BlockingStream(string.Empty);
        var fake = new FakeChildProcess(output, error, WaitUntilCancelled, hasExited: false)
        {
            OnKill = child => child.HasExited = true,
        };
        var runner = new ProcessRunner(_ => fake, TimeSpan.FromMilliseconds(150));
        var stopwatch = Stopwatch.StartNew();

        var result = await runner.RunAsync(FakeExecutable, [], TimeSpan.FromMilliseconds(100)).WaitAsync(TimeSpan.FromSeconds(10));

        stopwatch.Stop();
        Assert.True(result.TimedOut);
        Assert.Equal(-1, result.ExitCode);
        Assert.Equal("partial", result.StandardOutput);
        Assert.Equal(1, fake.KillCalls);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(3));
        Assert.True(output.IsDisposed);
        Assert.True(error.IsDisposed);
    }

    [Fact]
    public async Task ReturnsTimedOutWhenKillFailsAndTheStreamsStayOpen()
    {
        using var output = new BlockingStream("partial");
        using var error = new BlockingStream(string.Empty);
        var fake = new FakeChildProcess(output, error, WaitUntilCancelled, hasExited: false)
        {
            KillError = new Win32Exception(5),
        };
        var runner = new ProcessRunner(_ => fake, TimeSpan.FromMilliseconds(150));
        var stopwatch = Stopwatch.StartNew();

        var result = await runner.RunAsync(FakeExecutable, [], TimeSpan.FromMilliseconds(100)).WaitAsync(TimeSpan.FromSeconds(10));

        stopwatch.Stop();
        Assert.True(result.TimedOut);
        Assert.Equal(1, fake.KillCalls);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(3));
        Assert.True(output.IsDisposed);
        Assert.True(error.IsDisposed);
    }

    [Fact]
    public async Task DoesNotKillAChildThatAlreadyExitedBeforeTheTimeoutFired()
    {
        using var output = new BlockingStream(string.Empty);
        using var error = new BlockingStream(string.Empty);
        var fake = new FakeChildProcess(output, error, WaitUntilCancelled, hasExited: true);
        var runner = new ProcessRunner(_ => fake, TimeSpan.FromMilliseconds(150));

        var result = await runner.RunAsync(FakeExecutable, [], TimeSpan.FromMilliseconds(100)).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(result.TimedOut);
        Assert.Equal(0, fake.KillCalls);
        Assert.True(output.IsDisposed);
        Assert.True(error.IsDisposed);
    }

    [Fact]
    public async Task SwallowsStreamIoFailuresAndKeepsTheCapturedPrefix()
    {
        using var output = new BlockingStream("data", throwOnTail: true);
        using var error = new BlockingStream(string.Empty, throwOnTail: true);
        var fake = new FakeChildProcess(output, error, _ => Task.CompletedTask);
        var runner = new ProcessRunner(_ => fake, TimeSpan.FromMilliseconds(200));

        var result = await runner.RunAsync(FakeExecutable, [], ShortTimeout);

        Assert.Equal(0, result.ExitCode);
        Assert.False(result.TimedOut);
        Assert.Equal("data", result.StandardOutput);
        Assert.Equal(string.Empty, result.StandardError);
    }

    [Fact]
    public async Task CancellationDuringDrainClosesStreamsAndRethrows()
    {
        using var output = new BlockingStream(string.Empty);
        using var error = new BlockingStream(string.Empty);
        var fake = new FakeChildProcess(output, error, _ => Task.CompletedTask, hasExited: true);
        var runner = new ProcessRunner(_ => fake, TimeSpan.FromMilliseconds(150));
        using var source = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        var stopwatch = Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await runner.RunAsync(FakeExecutable, [], TimeSpan.FromSeconds(30), source.Token).WaitAsync(TimeSpan.FromSeconds(10)));

        stopwatch.Stop();
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(3));
        Assert.True(output.IsDisposed);
        Assert.True(error.IsDisposed);
    }

    [Fact]
    public async Task CancellationBeforeStartDoesNotStartTheChild()
    {
        using var output = new MemoryStream();
        using var error = new MemoryStream();
        var fake = new FakeChildProcess(output, error, _ => Task.CompletedTask);
        var runner = new ProcessRunner(_ => fake, TimeSpan.FromMilliseconds(200));
        using var source = new CancellationTokenSource();
        source.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await runner.RunAsync(FakeExecutable, [], ShortTimeout, source.Token));

        Assert.False(fake.Started);
    }

    [Fact]
    public async Task TimeoutWithUnclosedStreamsLeavesNoUnobservedTaskException()
    {
        var observed = new List<Exception>();
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs args)
        {
            lock (observed)
            {
                observed.Add(args.Exception);
            }

            args.SetObserved();
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;

        try
        {
            using var output = new BlockingStream("partial");
            using var error = new BlockingStream(string.Empty);
            var fake = new FakeChildProcess(output, error, WaitUntilCancelled, hasExited: false)
            {
                KillError = new Win32Exception(5),
            };
            var runner = new ProcessRunner(_ => fake, TimeSpan.FromMilliseconds(100));

            var result = await runner.RunAsync(FakeExecutable, [], TimeSpan.FromMilliseconds(80)).WaitAsync(TimeSpan.FromSeconds(10));

            Assert.True(result.TimedOut);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(50);
            lock (observed)
            {
                Assert.Empty(observed);
            }
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }
    }

    /// <summary>
    /// Absolute path of a system binary. The child inherits this process's PATH,
    /// which is not guaranteed to contain System32 in a hosted or sandboxed test
    /// run, so an external program is started by path rather than by name.
    /// </summary>
    private static string SystemBinary(string fileName) =>
        Path.Combine(Environment.SystemDirectory, fileName);

    private static string FakeExecutable => Path.Combine(Environment.SystemDirectory, "fake.exe");

    private static Task WaitUntilCancelled(CancellationToken cancellationToken) =>
        Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);

    private static Task<ProcessResult> RunAsync(string[] command, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<string> args = command[1..];
        return new ProcessRunner().RunAsync(command[0], args, timeout ?? ShortTimeout, cancellationToken);
    }

    private sealed class FakeChildProcess : IChildProcess
    {
        private readonly Func<CancellationToken, Task> _wait;

        public FakeChildProcess(Stream output, Stream error, Func<CancellationToken, Task> wait, bool hasExited = true)
        {
            StandardOutput = new StreamReader(output, Encoding.UTF8);
            StandardError = new StreamReader(error, Encoding.UTF8);
            _wait = wait;
            HasExited = hasExited;
        }

        public StreamReader StandardOutput { get; }

        public StreamReader StandardError { get; }

        public bool HasExited { get; set; }

        public int ExitCode { get; set; }

        public int KillCalls { get; private set; }

        public Exception? KillError { get; init; }

        public Action<FakeChildProcess>? OnKill { get; init; }

        public bool Started { get; private set; }

        public bool Start()
        {
            Started = true;
            return true;
        }

        public Task WaitForExitAsync(CancellationToken cancellationToken) => _wait(cancellationToken);

        public void Kill()
        {
            KillCalls++;
            if (KillError is not null)
            {
                throw KillError;
            }

            OnKill?.Invoke(this);
        }

        public void Dispose()
        {
        }
    }

    private sealed class BlockingStream : Stream
    {
        private readonly byte[] _prefix;
        private readonly bool _throwOnTail;
        private int _offset;
        private bool _disposed;

        public BlockingStream(string prefix, bool throwOnTail = false)
        {
            _prefix = Encoding.UTF8.GetBytes(prefix);
            _throwOnTail = throwOnTail;
        }

        public bool IsDisposed => _disposed;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_offset < _prefix.Length)
            {
                var count = Math.Min(buffer.Length, _prefix.Length - _offset);
                _prefix.AsMemory(_offset, count).CopyTo(buffer);
                _offset += count;
                return count;
            }

            if (_throwOnTail)
            {
                throw new IOException("simulated stream failure");
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return 0;
        }

        protected override void Dispose(bool disposing)
        {
            _disposed = true;
            base.Dispose(disposing);
        }
    }
}
