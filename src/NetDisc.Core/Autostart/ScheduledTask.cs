// SPDX-License-Identifier: Apache-2.0

namespace NetDisc.Core.Autostart;

/// <summary>Task Scheduler values the logon task relies on.</summary>
public static class ScheduledTaskContract
{
    /// <summary><c>TASK_RUNLEVEL_HIGHEST</c>: highest privileges available to the user.</summary>
    public const int RunLevelHighest = 1;

    /// <summary><c>TASK_LOGON_INTERACTIVE_TOKEN</c>: run with the logged-on user's token.</summary>
    public const int LogonTypeInteractiveToken = 3;

    /// <summary><c>TASK_TRIGGER_LOGON</c>: the task starts at logon.</summary>
    public const int LogonTriggerType = 9;
}

/// <summary>The definition the tool expects the logon task to carry.</summary>
/// <param name="ExecutablePath">Fully qualified executable path.</param>
/// <param name="Arguments">Arguments passed to the executable.</param>
/// <param name="UserId">Current user SID.</param>
public sealed record ScheduledTaskSpec(string ExecutablePath, string Arguments, string UserId);

/// <summary>A task definition read back from Task Scheduler.</summary>
/// <param name="Path">Executable path of the first action.</param>
/// <param name="Arguments">Arguments of the first action.</param>
/// <param name="RunLevel">Run level value.</param>
/// <param name="LogonType">Logon type value.</param>
/// <param name="UserId">Principal user identifier.</param>
/// <param name="ActionCount">Number of actions in the definition.</param>
/// <param name="TriggerCount">Number of triggers in the definition.</param>
/// <param name="TriggerType">Type of the first trigger.</param>
public sealed record ScheduledTaskInfo(
    string Path,
    string Arguments,
    int RunLevel,
    int LogonType,
    string UserId,
    int ActionCount,
    int TriggerCount,
    int TriggerType);

/// <summary>Task Scheduler operations for the single logon task.</summary>
public interface ITaskScheduler
{
    /// <summary>Reads the named task, or returns null when it does not exist.</summary>
    ScheduledTaskInfo? Find(string taskName);

    /// <summary>
    /// Registers a new task. Must fail when a task with that name already
    /// exists so an existing definition is never overwritten.
    /// </summary>
    void Register(string taskName, ScheduledTaskSpec spec);

    /// <summary>Deletes the named task.</summary>
    void Delete(string taskName);
}
