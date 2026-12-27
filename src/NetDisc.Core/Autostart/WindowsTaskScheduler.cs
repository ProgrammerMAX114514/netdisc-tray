// SPDX-License-Identifier: Apache-2.0

using System;
using System.Runtime.InteropServices;
using Microsoft.CSharp.RuntimeBinder;

namespace NetDisc.Core.Autostart;

/// <summary>
/// Registers and removes the logon task in memory through the Task Scheduler
/// COM API (<c>Schedule.Service</c>), so no task definition is written to disk.
/// </summary>
/// <remarks>
/// The service is called late bound: the project references no COM interop
/// assemblies and needs no generated wrapper. Each method connects, performs
/// one operation and leaves the COM objects to the runtime. Callers read the
/// definition back after a change instead of trusting this call on its own.
/// </remarks>
public sealed class WindowsTaskScheduler : ITaskScheduler
{
    private const string ServiceProgId = "Schedule.Service";

    /// <summary><c>TASK_CREATE</c>: fail when a task with the name already exists.</summary>
    private const int TaskCreate = 2;

    /// <summary><c>TASK_ACTION_EXEC</c>.</summary>
    private const int TaskActionExec = 0;

    /// <summary><c>TASK_INSTANCES_IGNORE_NEW</c>.</summary>
    private const int MultipleInstancesIgnoreNew = 2;

    /// <inheritdoc />
    public ScheduledTaskInfo? Find(string taskName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskName);

        dynamic service = Connect();
        dynamic root = service.GetFolder("\\");
        dynamic? task = FindTask(root, taskName);

        return task is null ? null : ReadInfo(task);
    }

    /// <inheritdoc />
    public void Register(string taskName, ScheduledTaskSpec spec)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskName);
        ArgumentNullException.ThrowIfNull(spec);

        dynamic service = Connect();
        dynamic definition = service.NewTask(0);

        definition.RegistrationInfo.Description = "NetDisc Tray";

        dynamic principal = definition.Principal;
        principal.UserId = spec.UserId;
        principal.LogonType = ScheduledTaskContract.LogonTypeInteractiveToken;
        principal.RunLevel = ScheduledTaskContract.RunLevelHighest;

        dynamic trigger = definition.Triggers.Create(ScheduledTaskContract.LogonTriggerType);
        trigger.Enabled = true;

        dynamic settings = definition.Settings;
        settings.MultipleInstances = MultipleInstancesIgnoreNew;
        settings.DisallowStartIfOnBatteries = false;
        settings.StopIfGoingOnBatteries = false;
        settings.AllowHardTerminate = true;
        settings.StartWhenAvailable = false;
        settings.RunOnlyIfNetworkAvailable = false;
        settings.AllowDemandStart = true;
        settings.Enabled = true;
        settings.Hidden = false;
        settings.RunOnlyIfIdle = false;
        settings.WakeToRun = false;
        settings.ExecutionTimeLimit = "PT0S";
        settings.Priority = 7;

        dynamic idleSettings = settings.IdleSettings;
        idleSettings.StopOnIdleEnd = false;
        idleSettings.RestartOnIdle = false;

        dynamic action = definition.Actions.Create(TaskActionExec);
        action.Path = spec.ExecutablePath;
        action.Arguments = spec.Arguments;

        dynamic root = service.GetFolder("\\");
        root.RegisterTaskDefinition(
            taskName,
            definition,
            TaskCreate,
            null,
            null,
            ScheduledTaskContract.LogonTypeInteractiveToken,
            null);
    }

    /// <inheritdoc />
    public void Delete(string taskName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskName);

        dynamic service = Connect();
        dynamic root = service.GetFolder("\\");
        root.DeleteTask(taskName, 0);
    }

    private static dynamic Connect()
    {
        var serviceType = Type.GetTypeFromProgID(ServiceProgId)
            ?? throw new InvalidOperationException("The Task Scheduler COM service is not registered.");
        var instance = Activator.CreateInstance(serviceType)
            ?? throw new InvalidOperationException("The Task Scheduler COM service could not be created.");

        dynamic service = instance;
        service.Connect();
        return service;
    }

    private static object? FindTask(dynamic root, string taskName)
    {
        dynamic tasks = root.GetTasks(0);
        var count = ReadInt(tasks.Count);

        for (var index = 1; index <= count; index++)
        {
            dynamic task = tasks.Item(index);

            if (string.Equals(ReadString(task.Name), taskName, StringComparison.Ordinal))
            {
                return task;
            }
        }

        return null;
    }

    private static ScheduledTaskInfo ReadInfo(dynamic task)
    {
        try
        {
            dynamic definition = task.Definition;
            dynamic actions = definition.Actions;
            var actionCount = ReadInt(actions.Count);
            var path = string.Empty;
            var arguments = string.Empty;

            if (actionCount == 1)
            {
                dynamic action = actions.Item(1);
                path = ReadString(action.Path);
                arguments = ReadString(action.Arguments);
            }

            dynamic triggers = definition.Triggers;
            var triggerCount = ReadInt(triggers.Count);
            var triggerType = -1;

            if (triggerCount > 0)
            {
                dynamic trigger = triggers.Item(1);
                triggerType = ReadInt(trigger.Type);
            }

            dynamic principal = definition.Principal;

            return new ScheduledTaskInfo(
                path,
                arguments,
                ReadInt(principal.RunLevel),
                ReadInt(principal.LogonType),
                ReadString(principal.UserId),
                actionCount,
                triggerCount,
                triggerType);
        }
        catch (Exception exception) when (exception is COMException or RuntimeBinderException or InvalidCastException)
        {
            // The task exists but its definition cannot be read. Return a shape
            // that matches nothing so callers treat it as a conflict and leave it
            // alone instead of deleting or trusting it.
            return new ScheduledTaskInfo(string.Empty, string.Empty, -1, -1, string.Empty, -1, -1, -1);
        }
    }

    private static string ReadString(dynamic value) => value is string text ? text : string.Empty;

    private static int ReadInt(dynamic value) => value is int number ? number : -1;
}
