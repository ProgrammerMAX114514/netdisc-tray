// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NetDisc.Core.Logging;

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

    /// <summary>The scheduler failed, a same-named task conflicts, or the read-back did not match.</summary>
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
/// Registers, reads back and removes the logon task through
/// <see cref="ITaskScheduler"/>.
/// </summary>
/// <remarks>
/// The task definition stays in memory; no XML or other task file is written.
/// Registration uses create-only semantics, so an existing task with the same
/// name is never overwritten: a matching definition reports the desired state
/// and a different one is reported as a conflict. The task is only ever
/// pointed at an executable that <see cref="ExecutablePathPolicy"/> accepts,
/// and every change is confirmed by reading the definition back instead of
/// trusting the call alone. The log records event names and outcomes only.
/// </remarks>
public sealed class AutostartManager
{
    /// <summary>Name of the logon task in Task Scheduler.</summary>
    public const string TaskName = "NetDiscTray";

    /// <summary>Argument the logon task passes to the executable.</summary>
    public const string AutostartArgument = "--autostart";

    private readonly ITaskScheduler _scheduler;
    private readonly IAppLog _log;
    private readonly IReadOnlyList<string> _allowedRoots;
    private readonly Func<string?> _sidProvider;

    /// <summary>Creates a manager.</summary>
    /// <param name="scheduler">Task Scheduler operations.</param>
    /// <param name="log">Application log.</param>
    /// <param name="allowedRoots">Allowed executable roots; defaults to the Program Files folders.</param>
    /// <param name="sidProvider">Provides the current user SID; defaults to the Windows identity.</param>
    public AutostartManager(
        ITaskScheduler scheduler,
        IAppLog log,
        IReadOnlyList<string>? allowedRoots = null,
        Func<string?>? sidProvider = null)
    {
        _scheduler = scheduler ?? throw new ArgumentNullException(nameof(scheduler));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _allowedRoots = allowedRoots ?? ExecutablePathPolicy.DefaultRoots();
        _sidProvider = sidProvider ?? DefaultSid;
    }

    /// <summary>True when the logon task exists.</summary>
    public Task<bool> IsEnabledAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(TryFind(out _) is not null);
    }

    /// <summary>Registers or removes the logon task.</summary>
    /// <param name="enabled">True to register, false to remove.</param>
    /// <param name="executablePath">Path the task must run; ignored when removing.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public Task<AutostartResult> SetEnabledAsync(
        bool enabled,
        string? executablePath,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(enabled ? Enable(executablePath) : Disable());
    }

    private AutostartResult Enable(string? executablePath)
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

        var spec = new ScheduledTaskSpec(fullPath, AutostartArgument, sid);

        var existing = TryFind(out var queryFailure);

        if (queryFailure is not null)
        {
            return new AutostartResult(AutostartOutcome.CommandFailed, "query_failed");
        }

        if (existing is not null)
        {
            if (MatchesDefinition(existing, spec))
            {
                return new AutostartResult(AutostartOutcome.AlreadyInDesiredState, null);
            }

            _log.LogWarning("autostart.task_conflict", ("task", TaskName));
            return new AutostartResult(AutostartOutcome.CommandFailed, "task_conflict");
        }

        try
        {
            _scheduler.Register(TaskName, spec);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _log.LogError("autostart.enable_failed", exception);
            return new AutostartResult(AutostartOutcome.CommandFailed, "exception");
        }

        var readback = TryFind(out var readbackFailure);

        if (readbackFailure is not null || readback is null || !MatchesDefinition(readback, spec))
        {
            _log.LogWarning("autostart.enable_unverified");
            return TryRemoveVerified()
                ? new AutostartResult(AutostartOutcome.CommandFailed, "verify")
                : new AutostartResult(AutostartOutcome.CommandFailed, "verify_cleanup_failed");
        }

        _log.LogInfo("autostart.enabled", ("task", TaskName));
        return new AutostartResult(AutostartOutcome.Completed, null);
    }

    private AutostartResult Disable()
    {
        var existing = TryFind(out var queryFailure);

        if (queryFailure is not null)
        {
            return new AutostartResult(AutostartOutcome.CommandFailed, "query_failed");
        }

        if (existing is null)
        {
            return new AutostartResult(AutostartOutcome.AlreadyInDesiredState, null);
        }

        var sid = _sidProvider();

        if (string.IsNullOrWhiteSpace(sid))
        {
            _log.LogError("autostart.identity_unavailable", null);
            return new AutostartResult(AutostartOutcome.UnexpectedFailure, "identity_unavailable");
        }

        if (!HasOwnedShape(existing, sid))
        {
            _log.LogWarning("autostart.task_conflict", ("task", TaskName));
            return new AutostartResult(AutostartOutcome.CommandFailed, "task_conflict");
        }

        try
        {
            _scheduler.Delete(TaskName);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _log.LogError("autostart.disable_failed", exception);
            return new AutostartResult(AutostartOutcome.CommandFailed, "exception");
        }

        try
        {
            if (_scheduler.Find(TaskName) is not null)
            {
                _log.LogWarning("autostart.disable_unverified");
                return new AutostartResult(AutostartOutcome.CommandFailed, "verify");
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _log.LogError("autostart.query_failed", exception);
            return new AutostartResult(AutostartOutcome.CommandFailed, "verify");
        }

        _log.LogInfo("autostart.disabled", ("task", TaskName));
        return new AutostartResult(AutostartOutcome.Completed, null);
    }

    private ScheduledTaskInfo? TryFind(out Exception? failure)
    {
        failure = null;

        try
        {
            return _scheduler.Find(TaskName);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            failure = exception;
            _log.LogError("autostart.query_failed", exception);
            return null;
        }
    }

    private bool TryRemoveVerified()
    {
        try
        {
            _scheduler.Delete(TaskName);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _log.LogWarning("autostart.cleanup_failed", ("detail", exception.GetType().Name));
            return false;
        }

        try
        {
            if (_scheduler.Find(TaskName) is not null)
            {
                _log.LogWarning("autostart.cleanup_failed", ("detail", "still_present"));
                return false;
            }

            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _log.LogWarning("autostart.cleanup_failed", ("detail", exception.GetType().Name));
            return false;
        }
    }

    private bool MatchesDefinition(ScheduledTaskInfo info, ScheduledTaskSpec spec) =>
        HasOwnedShape(info, spec.UserId)
        && string.Equals(info.Path, spec.ExecutablePath, StringComparison.OrdinalIgnoreCase)
        && string.Equals(info.Arguments, spec.Arguments, StringComparison.Ordinal);

    private bool HasOwnedShape(ScheduledTaskInfo info, string sid) =>
        info.ActionCount == 1
        && info.TriggerCount == 1
        && info.TriggerType == ScheduledTaskContract.LogonTriggerType
        && info.RunLevel == ScheduledTaskContract.RunLevelHighest
        && info.LogonType == ScheduledTaskContract.LogonTypeInteractiveToken
        && string.Equals(info.UserId, sid, StringComparison.OrdinalIgnoreCase)
        && string.Equals(info.Arguments, AutostartArgument, StringComparison.Ordinal)
        && ExecutablePathPolicy.Validate(info.Path, _allowedRoots).IsAllowed;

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
}
