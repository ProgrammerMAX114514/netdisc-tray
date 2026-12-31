// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using NetDisc.Core;
using NetDisc.Core.Adapters;
using NetDisc.Core.Diagnostics;
using NetDisc.Core.Logging;
using NetDisc.Core.State;

var jsonPath = ReadOption(args, "--json");
var requirePhysical = HasFlag(args, "--require-physical");
var plan = HasFlag(args, "--plan");
var status = HasFlag(args, "--status");

// The full listing is the default output. A plan or a status line answers one
// question, so the listing is printed only when it was asked for as well.
var listAdapters = HasFlag(args, "--list-adapters") || (!plan && !status);

try
{
    var report = await SelfTestRunner.RunAsync(new WindowsAdapterCatalog()).ConfigureAwait(false);

    if (listAdapters || jsonPath is not null)
    {
        SelfTestRunner.Write(report, listAdapters ? Console.Out : TextWriter.Null, jsonPath);
    }

    if (plan)
    {
        WritePlan(report);
    }

    if (status)
    {
        WriteStatus(report);
    }

    if (requirePhysical && !report.Adapters.Any(adapter => adapter.Include && adapter.Confidence == "High"))
    {
        Console.Error.WriteLine("no physical adapter with high confidence was found");
        return (int)SelfTestExitCode.NoPhysicalAdapter;
    }

    return (int)SelfTestExitCode.Success;
}
catch (Exception exception) when (exception is not OutOfMemoryException)
{
    Console.Error.WriteLine($"selftest failed: {exception.GetType().Name}: {exception.Message}");
    return (int)SelfTestExitCode.UnexpectedFailure;
}

// Prints what a disconnect would act on and what the next start would restore.
// It reads the journal directly instead of through StateJournal.Read, because
// that method moves an unusable file aside: a planning command must not change
// anything, not even a file in the state directory.
static void WritePlan(SelfTestReport report)
{
    var disable = report.Adapters.Where(adapter => adapter.Include && adapter.IsEnabled == true).ToList();
    var journal = ReadJournal();

    Console.Out.WriteLine(
        string.Create(
            CultureInfo.InvariantCulture,
            $"plan would_disable={disable.Count} would_restore={journal.Restorable.Count} journal={journal.Status} observation={report.Observation}"));

    foreach (var adapter in disable)
    {
        Console.Out.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"  disable name=\"{adapter.ConnectionName}\" pnp=\"{adapter.PnpDeviceId}\""));
    }

    foreach (var entry in journal.Restorable)
    {
        Console.Out.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"  restore name=\"{entry.ConnectionName}\" pnp=\"{entry.PnpDeviceId}\""));
    }
}

static void WriteStatus(SelfTestReport report)
{
    var journal = ReadJournal();
    var state = journal.Status switch
    {
        "loaded" => "disconnected",
        "unreadable" => "faulted",
        _ => "connected",
    };

    Console.Out.WriteLine(
        string.Create(
            CultureInfo.InvariantCulture,
            $"state={state} journal={journal.Status} observation={report.Observation}"));
}

static (string Status, List<JournalEntry> Restorable) ReadJournal()
{
    // Inspect is the strict, side-effect-free read path: it validates the
    // journal without creating, renaming, deleting or logging anything, so
    // --status and --plan leave the state directory exactly as they found it.
    var journal = new StateJournal(AppPaths.StateFile, SilentLog.Instance);
    var result = journal.Inspect();

    var status = result.Status switch
    {
        JournalStatus.Loaded => "loaded",
        JournalStatus.Unreadable => "unreadable",
        _ => "missing",
    };

    var restorable = result.Status == JournalStatus.Loaded && result.Document is not null
        ? result.Document.Entries.Where(entry => entry.WasEnabled).ToList()
        : new List<JournalEntry>();

    return (status, restorable);
}

static bool HasFlag(string[] arguments, string name) =>
    Array.Exists(arguments, argument => string.Equals(argument, name, StringComparison.OrdinalIgnoreCase));

static string? ReadOption(string[] arguments, string name)
{
    for (var index = 0; index < arguments.Length; index++)
    {
        if (string.Equals(arguments[index], name, StringComparison.OrdinalIgnoreCase)
            && index + 1 < arguments.Length)
        {
            return arguments[index + 1];
        }
    }

    return null;
}

sealed class SilentLog : IAppLog
{
    public static SilentLog Instance { get; } = new();

    public void LogInfo(string eventName, params (string Key, object? Value)[] fields)
    {
    }

    public void LogWarning(string eventName, params (string Key, object? Value)[] fields)
    {
    }

    public void LogError(string eventName, Exception? exception, params (string Key, object? Value)[] fields)
    {
    }
}
