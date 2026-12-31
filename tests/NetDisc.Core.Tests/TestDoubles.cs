// SPDX-License-Identifier: Apache-2.0

using System.Net.NetworkInformation;
using NetDisc.Core.Adapters;
using NetDisc.Core.Logging;
using NetDisc.Core.Processes;
using NetDisc.Core.Storage;
using NetDisc.Core.Switching;

namespace NetDisc.Core.Tests;

/// <summary>An adapter whose state the test can change.</summary>
internal sealed class MutableAdapter
{
    public MutableAdapter(string connectionName, bool enabled, string? pnpDeviceId = null)
    {
        ConnectionName = connectionName;
        EnabledState = enabled ? AdapterEnabledState.Enabled : AdapterEnabledState.Disabled;
        PnpDeviceId = pnpDeviceId
            ?? "PCI\\VEN_8086&DEV_" + connectionName.Length.ToString("X4", System.Globalization.CultureInfo.InvariantCulture);
        InterfaceId = "{" + Guid.NewGuid().ToString().ToUpperInvariant() + "}";
    }

    public string ConnectionName { get; }

    public string InterfaceId { get; }

    public string PnpDeviceId { get; }

    public AdapterEnabledState EnabledState { get; set; }

    public bool Enabled
    {
        get => EnabledState == AdapterEnabledState.Enabled;
        set => EnabledState = value ? AdapterEnabledState.Enabled : AdapterEnabledState.Disabled;
    }

    public AdapterClassification Classification { get; set; } = AdapterClassification.Keep(AdapterConfidence.High);

    public AdapterSnapshot ToSnapshot() => new(
        new AdapterFacts(
            InterfaceId,
            ConnectionName,
            "Test adapter " + ConnectionName,
            NetworkInterfaceType.Ethernet,
            PnpDeviceId,
            PhysicalAdapter: true,
            HasMacAddress: true),
        EnabledState,
        Classification);
}

/// <summary>Catalog backed by a mutable list, so a switch is visible on the next read.</summary>
internal sealed class FakeCatalog : IAdapterCatalog
{
    public List<MutableAdapter> Adapters { get; } = new();

    public int EnumerateCount { get; private set; }

    public AdapterEnumerationCompleteness Completeness { get; set; } = AdapterEnumerationCompleteness.Complete;

    public string? EnumerationError { get; set; }

    public Exception? EnumerateError { get; set; }

    /// <summary>
    /// Optional asynchronous handler; when set it replaces the default read and
    /// lets a test hold an enumeration open while other work runs.
    /// </summary>
    public Func<CancellationToken, ValueTask<AdapterEnumeration>>? Handler { get; set; }

    public MutableAdapter Add(string connectionName, bool enabled, string? pnpDeviceId = null)
    {
        var adapter = new MutableAdapter(connectionName, enabled, pnpDeviceId);
        Adapters.Add(adapter);
        return adapter;
    }

    /// <summary>Builds the enumeration of the current adapter list.</summary>
    public AdapterEnumeration Snapshot()
    {
        var snapshots = new List<AdapterSnapshot>(Adapters.Count);

        foreach (var adapter in Adapters)
        {
            snapshots.Add(adapter.ToSnapshot());
        }

        return new AdapterEnumeration(snapshots, Completeness, EnumerationError);
    }

    public ValueTask<AdapterEnumeration> EnumerateAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnumerateCount++;

        if (Handler is not null)
        {
            return Handler(cancellationToken);
        }

        if (EnumerateError is not null)
        {
            throw EnumerateError;
        }

        return ValueTask.FromResult(Snapshot());
    }
}

/// <summary>A clock whose time advances only when the test advances it.</summary>
internal sealed class ManualTimeProvider : TimeProvider
{
    private long _ticks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => Interlocked.Read(ref _ticks);

    public void Advance(TimeSpan by)
    {
        Interlocked.Add(ref _ticks, by.Ticks);
    }
}

/// <summary>
/// Switcher that records each request, applies it to the matching adapter and
/// leaves the outcome to a pluggable behaviour.
/// </summary>
internal sealed class FakeSwitcher : IAdapterSwitcher
{
    private readonly FakeCatalog _catalog;

    public FakeSwitcher(FakeCatalog catalog) => _catalog = catalog;

    public List<(string ConnectionName, bool Enabled)> Calls { get; } = new();

    /// <summary>Return value for the next call; succeed and apply the change when null.</summary>
    public Func<SwitchTarget, bool, SwitchResult>? Behaviour { get; set; }

    /// <summary>
    /// When true, a successful result is applied to the catalog. Set to false to
    /// model a command that reports success and changes nothing, or one whose
    /// effect the test applies itself inside <see cref="Behaviour"/>.
    /// </summary>
    public bool AppliesOnSuccess { get; set; } = true;

    /// <summary>Optional gate the call awaits after it has been recorded.</summary>
    public Task? Delay { get; set; }

    public async Task<SwitchResult> SetEnabledAsync(
        SwitchTarget target,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        Calls.Add((target.ConnectionName, enabled));

        if (Delay is not null)
        {
            await Delay.ConfigureAwait(false);
        }

        var result = Behaviour?.Invoke(target, enabled)
            ?? new SwitchResult(SwitchOutcome.Succeeded, 0, null);

        if (result.Succeeded && AppliesOnSuccess)
        {
            foreach (var adapter in _catalog.Adapters)
            {
                if (string.Equals(adapter.PnpDeviceId, target.PnpDeviceId, StringComparison.OrdinalIgnoreCase))
                {
                    adapter.Enabled = enabled;
                }
            }
        }

        return result;
    }
}

/// <summary>Snapshots that satisfy the protected storage policy, for tests.</summary>
internal static class StorageTestData
{
    public static IReadOnlyList<StorageAccessRule> ExpectedRules() =>
    [
        new StorageAccessRule(
            ProtectedStorageLayout.SystemSid,
            ProtectedStorageLayout.FullControlRights,
            IsAllow: true,
            IsInherited: false,
            ContainerInherit: true,
            ObjectInherit: true,
            InheritOnly: false,
            NoPropagateInherit: false),
        new StorageAccessRule(
            ProtectedStorageLayout.AdministratorsSid,
            ProtectedStorageLayout.FullControlRights,
            IsAllow: true,
            IsInherited: false,
            ContainerInherit: true,
            ObjectInherit: true,
            InheritOnly: false,
            NoPropagateInherit: false),
        new StorageAccessRule(
            ProtectedStorageLayout.UsersSid,
            ProtectedStorageLayout.ReadAndExecuteRights,
            IsAllow: true,
            IsInherited: false,
            ContainerInherit: true,
            ObjectInherit: true,
            InheritOnly: false,
            NoPropagateInherit: false),
    ];

    public static StorageDirectorySnapshot Missing() => new(
        Exists: false,
        IsDirectory: false,
        IsReparsePoint: false,
        FinalPath: null,
        OwnerSid: null,
        AccessRulesProtected: false,
        AccessRules: Array.Empty<StorageAccessRule>(),
        IntegritySddl: null);

    public static StorageDirectorySnapshot Valid(string path) => new(
        Exists: true,
        IsDirectory: true,
        IsReparsePoint: false,
        FinalPath: @"\\?\" + Path.GetFullPath(path),
        OwnerSid: ProtectedStorageLayout.AdministratorsSid,
        AccessRulesProtected: true,
        AccessRules: ExpectedRules(),
        IntegritySddl: ProtectedStorageLayout.ExpectedIntegritySddl);
}

/// <summary>Log that stores what was written, so a test can assert on events.</summary>
internal sealed class RecordingLog : IAppLog
{
    public List<string> Events { get; } = new();

    public void LogInfo(string eventName, params (string Key, object? Value)[] fields) => Add(eventName);

    public void LogWarning(string eventName, params (string Key, object? Value)[] fields) => Add(eventName);

    public void LogError(string eventName, Exception? exception, params (string Key, object? Value)[] fields) => Add(eventName);

    public bool Contains(string eventName) => Events.Contains(eventName);

    private void Add(string eventName) => Events.Add(eventName);
}

/// <summary>Disposable directory used as the journal location.</summary>
internal sealed class TemporaryDirectory : IDisposable
{
    public TemporaryDirectory()
    {
        Path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "netdisc-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>
/// Process runner that records the command line it was given and can apply the
/// requested change to the fake catalog, so the switcher's state re-read sees it.
/// </summary>
internal sealed class FakeProcessRunner : IProcessRunner
{
    private readonly FakeCatalog _catalog;

    public FakeProcessRunner(FakeCatalog catalog) => _catalog = catalog;

    public List<(string FileName, string[] Arguments)> Calls { get; } = new();

    /// <summary>Result returned for every call.</summary>
    public ProcessResult Result { get; set; } = new(0, string.Empty, string.Empty, TimedOut: false);

    /// <summary>
    /// Optional per-call result, chosen by the executable name. When null the
    /// fixed <see cref="Result"/> is returned for every call.
    /// </summary>
    public Func<string, string[], ProcessResult>? Behaviour { get; set; }

    /// <summary>When true, a successful call applies the requested state to the catalog.</summary>
    public bool AppliesStateChange { get; set; } = true;

    public Task<ProcessResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var args = System.Linq.Enumerable.ToArray(arguments);
        Calls.Add((fileName, args));

        var result = Behaviour is not null ? Behaviour(fileName, args) : Result;

        if (AppliesStateChange && result.Succeeded)
        {
            Apply(args);
        }

        return Task.FromResult(result);
    }

    private void Apply(IReadOnlyList<string> arguments)
    {
        string? connectionName = null;
        bool? enabled = null;

        foreach (var argument in arguments)
        {
            if (argument.StartsWith("name=", StringComparison.Ordinal))
            {
                connectionName = argument["name=".Length..];
            }
            else if (string.Equals(argument, "admin=enabled", StringComparison.Ordinal))
            {
                enabled = true;
            }
            else if (string.Equals(argument, "admin=disabled", StringComparison.Ordinal))
            {
                enabled = false;
            }
        }

        if (connectionName is null || enabled is null)
        {
            return;
        }

        foreach (var adapter in _catalog.Adapters)
        {
            if (string.Equals(adapter.ConnectionName, connectionName, StringComparison.Ordinal))
            {
                adapter.Enabled = enabled.Value;
            }
        }
    }
}
