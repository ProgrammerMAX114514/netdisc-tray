// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NetDisc.Core.Logging;
using NetDisc.Core.Processes;

namespace NetDisc.Core.Autostart;

/// <summary>What an autostart request achieved.</summary>
public enum AutostartOutcome
{
    /// <summary>The task was registered or removed.</summary>
    Completed = 0,

    /// <summary>The task was already in the requested state.</summary>
    AlreadyInDesiredState,

    /// <summary>The executable path is not allowed in a highest-privilege task.</summary>
    PathRejected,

    /// <summary>schtasks failed or the resulting state did not read back.</summary>
    CommandFailed,

    /// <summary>The request failed unexpectedly.</summary>
    UnexpectedFailure,
}

/// <summary>Result of an autostart request.</summary>
/// <param name="Outcome">What the request achieved.</param>
/// <param name="Detail">Machine readable reason, for logs and dialogs.</param>
public sealed record AutostartResult(AutostartOutcome Outcome, string? Detail)
{
    /// <summary>True when the requested state was reached.</summary>
    public bool Succeeded => Outcome is AutostartOutcome.Completed or AutostartOutcome.AlreadyInDesiredState;
}

/// <summary>
/// Registers, queries and removes the logon task through <c>schtasks.exe</c>.
/// </summary>
/// <remarks>
/// The task XML is written to a temporary file next to the state file and
/// deleted in the same call; the log records event names and outcomes only.
/// The task is only ever pointed at an executable that
/// <see cref="ExecutablePathPolicy"/> accepts, and every change is confirmed by
/// reading the task back instead of trusting the exit code alone.
/// </remarks>
public sealed class AutostartManager
{
    /// <summary>Name of the logon task in Task Scheduler.</summary>
    public const string TaskName = "NetDiscTray";

    private const string SchtasksExecutable = "schtasks.exe";
    private const string TemporaryFileName = "autostart-task.xml";
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(15);

    private readonly IProcessRunner _runner;
    private readonly IAppLog _log;
    private readonly string _taskDirectory;
    private readonly IReadOnlyList<string> _allowedRoots;
    private readonly Func<string?> _sidProvider;

    /// <summary>Creates a manager.</summary>
    /// <param name="runner">Process runner used for <c>schtasks.exe</c>.</param>
    /// <param name="log">Application log.</param>
    /// <param name="taskDirectory">Directory for the temporary task XML file.</param>
    /// <param name="allowedRoots">Allowed executable roots; defaults to the Program Files folders.</param>
    /// <param name="sidProvider">Provides the current user SID; defaults to the Windows identity.</param>
    public AutostartManager(
        IProcessRunner runner,
        IAppLog log,
        string taskDirectory,
        IReadOnlyList<string>? allowedRoots = null,
        Func<string?>? sidProvider = null)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _taskDirectory = taskDirectory ?? throw new ArgumentNullException(nameof(taskDirectory));
        _allowedRoots = allowedRoots ?? ExecutablePathPolicy.DefaultRoots();
        _sidProvider = sidProvider ?? DefaultSid;
    }

    /// <summary>True when the logon task exists.</summary>
    public async Task<bool> IsEnabledAsync(CancellationToken cancellationToken = default)
    {
        var result = await RunAsync(
            new[] { "/Query", "/TN", TaskName },
            cancellationToken).ConfigureAwait(false);

        return result?.Succeeded == true;
    }

    /// <summary>Registers or removes the logon task.</summary>
    /// <param name="enabled">True to register, false to remove.</param>
    /// <param name="executablePath">Path the task must run; ignored when removing.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<AutostartResult> SetEnabledAsync(
        bool enabled,
        string? executablePath,
        CancellationToken cancellationToken = default)
    {
        var alreadyEnabled = await IsEnabledAsync(cancellationToken).ConfigureAwait(false);

        if (alreadyEnabled == enabled)
        {
            return new AutostartResult(AutostartOutcome.AlreadyInDesiredState, null);
        }

        return enabled
            ? await EnableAsync(executablePath, cancellationToken).ConfigureAwait(false)
            : await DisableAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<AutostartResult> EnableAsync(string? executablePath, CancellationToken cancellationToken)
    {
        var validation = ExecutablePathPolicy.Validate(executablePath, _allowedRoots);

        if (!validation.IsAllowed)
        {
            _log.LogWarning("autostart.path_rejected", ("reason", validation.Reason));
            return new AutostartResult(AutostartOutcome.PathRejected, validation.Reason);
        }

        var fullPath = Path.GetFullPath(executablePath!);

        if (!File.Exists(fullPath))
        {
            _log.LogWarning("autostart.path_rejected", ("reason", "file_missing"));
            return new AutostartResult(AutostartOutcome.PathRejected, "file_missing");
        }

        var sid = _sidProvider();

        if (string.IsNullOrWhiteSpace(sid))
        {
            _log.LogError("autostart.identity_unavailable", null);
            return new AutostartResult(AutostartOutcome.UnexpectedFailure, "identity_unavailable");
        }

        var xmlPath = Path.Combine(_taskDirectory, TemporaryFileName);

        try
        {
            Directory.CreateDirectory(_taskDirectory);
            await File.WriteAllTextAsync(
                xmlPath,
                LogonTaskXml.Build(fullPath, sid),
                new UnicodeEncoding(bigEndian: false, byteOrderMark: true),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _log.LogError("autostart.xml_write_failed", exception);
            return new AutostartResult(AutostartOutcome.UnexpectedFailure, exception.GetType().Name);
        }

        ProcessResult? created;

        try
        {
            created = await RunAsync(
                new[] { "/Create", "/TN", TaskName, "/XML", xmlPath, "/F" },
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            TryDelete(xmlPath);
        }

        if (created is null || !created.Succeeded)
        {
            var detail = created is null ? "exception" : created.ExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture);
            _log.LogWarning("autostart.enable_failed", ("exit", detail));
            return new AutostartResult(AutostartOutcome.CommandFailed, "register_" + detail);
        }

        if (!await IsEnabledAsync(cancellationToken).ConfigureAwait(false))
        {
            _log.LogWarning("autostart.enable_unverified");
            return new AutostartResult(AutostartOutcome.CommandFailed, "verify");
        }

        _log.LogInfo("autostart.enabled", ("task", TaskName));
        return new AutostartResult(AutostartOutcome.Completed, null);
    }

    private async Task<AutostartResult> DisableAsync(CancellationToken cancellationToken)
    {
        var deleted = await RunAsync(
            new[] { "/Delete", "/TN", TaskName, "/F" },
            cancellationToken).ConfigureAwait(false);

        if (deleted is null || !deleted.Succeeded)
        {
            var detail = deleted is null ? "exception" : deleted.ExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture);
            _log.LogWarning("autostart.disable_failed", ("exit", detail));
            return new AutostartResult(AutostartOutcome.CommandFailed, "delete_" + detail);
        }

        if (await IsEnabledAsync(cancellationToken).ConfigureAwait(false))
        {
            _log.LogWarning("autostart.disable_unverified");
            return new AutostartResult(AutostartOutcome.CommandFailed, "verify");
        }

        _log.LogInfo("autostart.disabled", ("task", TaskName));
        return new AutostartResult(AutostartOutcome.Completed, null);
    }

    private async Task<ProcessResult?> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        try
        {
            return await _runner
                .RunAsync(SchtasksExecutable, arguments, CommandTimeout, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Win32Exception exception)
        {
            _log.LogError("autostart.command_failed", exception);
            return null;
        }
    }

    private static string? DefaultSid()
    {
        try
        {
            return System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return null;
        }
    }

    private void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException exception)
        {
            _log.LogWarning("autostart.cleanup_failed", ("detail", exception.GetType().Name));
        }
        catch (UnauthorizedAccessException exception)
        {
            _log.LogWarning("autostart.cleanup_failed", ("detail", exception.GetType().Name));
        }
    }
}
