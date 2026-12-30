// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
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

    /// <summary>
    /// Absolute path of a system binary. The child inherits this process's PATH,
    /// which is not guaranteed to contain System32 in a hosted or sandboxed test
    /// run, so an external program is started by path rather than by name.
    /// </summary>
    private static string SystemBinary(string fileName) =>
        Path.Combine(Environment.SystemDirectory, fileName);

    private static Task<ProcessResult> RunAsync(string[] command, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<string> args = command[1..];
        return new ProcessRunner().RunAsync(command[0], args, timeout ?? ShortTimeout, cancellationToken);
    }
}
