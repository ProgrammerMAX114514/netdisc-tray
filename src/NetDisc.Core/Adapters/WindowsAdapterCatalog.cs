// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Management;
using System.Net.NetworkInformation;
using System.Threading;
using NetDisc.Core.Logging;

namespace NetDisc.Core.Adapters;

/// <summary>
/// Enumerates adapters by merging the operating system view
/// (<see cref="NetworkInterface"/>) with the device view (WMI
/// <c>Win32_NetworkAdapter</c>). The merge is needed because only WMI exposes
/// the PnP device id, the <c>PhysicalAdapter</c> flag and the device enable
/// state, while only <see cref="NetworkInterface"/> exposes the live interface
/// type.
/// </summary>
public sealed class WindowsAdapterCatalog : IAdapterCatalog
{
    private const string AdapterQuery =
        "SELECT GUID, NetConnectionID, Name, PNPDeviceID, PhysicalAdapter, NetEnabled FROM Win32_NetworkAdapter " +
        "WHERE NetConnectionID IS NOT NULL";

    /// <summary>Upper bound for the WMI query, so a stuck provider cannot hang a refresh.</summary>
    internal static readonly TimeSpan WmiQueryTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Minimum spacing between two failure warnings of the same view.</summary>
    internal static readonly TimeSpan AlertInterval = TimeSpan.FromMinutes(5);

    private readonly IAppLog? _log;
    private readonly AlertThrottle _interfaceFailureAlert;
    private readonly AlertThrottle _deviceFailureAlert;

    /// <summary>Creates a catalog; <paramref name="log"/> receives view read failures.</summary>
    /// <param name="log">Application log, or null to discard failures.</param>
    /// <param name="timeProvider">Clock for the failure alerts; system clock by default.</param>
    public WindowsAdapterCatalog(IAppLog? log = null, TimeProvider? timeProvider = null)
    {
        _log = log;
        var time = timeProvider ?? TimeProvider.System;
        _interfaceFailureAlert = new AlertThrottle(AlertInterval, time);
        _deviceFailureAlert = new AlertThrottle(AlertInterval, time);
    }

    /// <inheritdoc />
    public async ValueTask<AdapterEnumeration> EnumerateAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // The WMI query and the network-stack walk block their calling thread.
        // Running them on the thread pool keeps the UI thread responsive; the
        // query itself is bounded by WmiQueryTimeout.
        return await Task.Run(
                () => Enumerate(
                    ReadInterfaces,
                    ReadDevicesWithError,
                    _log,
                    _interfaceFailureAlert,
                    _deviceFailureAlert,
                    cancellationToken),
                cancellationToken)
            .ConfigureAwait(false);
    }

    internal AdapterEnumeration Enumerate() => Enumerate(
        ReadInterfaces,
        ReadDevicesWithError,
        _log,
        _interfaceFailureAlert,
        _deviceFailureAlert,
        CancellationToken.None);

    /// <summary>
    /// Runs the blocking enumeration for <paramref name="readInterfaces"/> and
    /// <paramref name="readDevices"/> off the calling thread. The test hook lets
    /// the non-blocking and cancellation behaviour be observed without WMI.
    /// </summary>
    internal static ValueTask<AdapterEnumeration> EnumerateAsync(
        Func<IReadOnlyList<InterfaceRow>> readInterfaces,
        Func<DeviceReadResult> readDevices,
        IAppLog? log,
        AlertThrottle? interfaceFailureAlert,
        AlertThrottle? deviceFailureAlert,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        return new ValueTask<AdapterEnumeration>(
            Task.Run(
                () => Enumerate(
                    readInterfaces,
                    readDevices,
                    log,
                    interfaceFailureAlert,
                    deviceFailureAlert,
                    cancellationToken),
                cancellationToken));
    }

    /// <summary>
    /// Reads both views and reports which of them succeeded. A failed view never
    /// turns into an assertion that an adapter is enabled: the affected adapters
    /// carry <see cref="AdapterEnabledState.Unknown"/> and the enumeration is
    /// marked incomplete.
    /// </summary>
    internal static AdapterEnumeration Enumerate(
        Func<IReadOnlyList<InterfaceRow>> readInterfaces,
        Func<DeviceReadResult> readDevices,
        IAppLog? log = null) =>
        Enumerate(readInterfaces, readDevices, log, interfaceFailureAlert: null, deviceFailureAlert: null, CancellationToken.None);

    /// <summary>
    /// Reads both views, reporting each failed view at most as often as its
    /// throttle allows. A null throttle reports every failure.
    /// </summary>
    internal static AdapterEnumeration Enumerate(
        Func<IReadOnlyList<InterfaceRow>> readInterfaces,
        Func<DeviceReadResult> readDevices,
        IAppLog? log,
        AlertThrottle? interfaceFailureAlert,
        AlertThrottle? deviceFailureAlert,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        IReadOnlyList<InterfaceRow>? interfaces = null;
        Exception? interfaceError = null;

        try
        {
            interfaces = readInterfaces();
            interfaceFailureAlert?.Reset();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Any other failure is an unavailable view, not a reason to guess:
            // callers fail closed on the incomplete observation, and only the
            // exception type name is logged so no device identifier can leak
            // through a message. Out of memory is not a view failure.
            interfaceError = exception;

            if (interfaceFailureAlert?.TryEmit() ?? true)
            {
                log?.LogWarning("catalog.interfaces_failed", ("error", exception.GetType().Name));
            }
        }

        cancellationToken.ThrowIfCancellationRequested();

        DeviceReadResult devices;

        try
        {
            devices = readDevices();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            devices = new DeviceReadResult(new Dictionary<string, DeviceRow>(StringComparer.OrdinalIgnoreCase), exception);
        }

        if (devices.Error is not null)
        {
            if (deviceFailureAlert?.TryEmit() ?? true)
            {
                log?.LogWarning("catalog.wmi_failed", ("error", devices.Error.GetType().Name));
            }
        }
        else
        {
            deviceFailureAlert?.Reset();
        }

        if (interfaces is null)
        {
            return devices.Error is null
                ? new AdapterEnumeration(
                    Merge(Array.Empty<InterfaceRow>(), devices.Devices),
                    AdapterEnumerationCompleteness.DevicesOnly,
                    interfaceError?.GetType().Name)
                : new AdapterEnumeration(
                    Array.Empty<AdapterSnapshot>(),
                    AdapterEnumerationCompleteness.Failed,
                    CombineErrors(interfaceError, devices.Error));
        }

        if (devices.Error is not null)
        {
            // A partial or failed WMI read cannot tell which device rows are
            // trustworthy, so none of them are used; every interface becomes
            // Unknown until a complete observation succeeds.
            return new AdapterEnumeration(
                Merge(interfaces, EmptyDevices()),
                AdapterEnumerationCompleteness.InterfacesOnly,
                devices.Error.GetType().Name);
        }

        return new AdapterEnumeration(
            Merge(interfaces, devices.Devices),
            AdapterEnumerationCompleteness.Complete);
    }

    private static string CombineErrors(Exception? interfaceError, Exception deviceError) =>
        interfaceError is null
            ? deviceError.GetType().Name
            : $"{interfaceError.GetType().Name}; {deviceError.GetType().Name}";

    /// <summary>
    /// Combines the two views into one classified list. Split from the WMI and
    /// network-stack reads so that the merge, which decides whether a device is
    /// enabled, can be tested without either.
    /// </summary>
    internal static IReadOnlyList<AdapterSnapshot> Merge(
        IReadOnlyList<InterfaceRow> interfaces,
        IReadOnlyDictionary<string, DeviceRow> devices)
    {
        var snapshots = new List<AdapterSnapshot>(interfaces.Count + devices.Count);
        var matched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var nic in interfaces)
        {
            var key = NormalizeGuid(nic.InterfaceId);
            if (key.Length == 0)
            {
                continue;
            }

            devices.TryGetValue(key, out var device);
            matched.Add(key);

            var facts = new AdapterFacts(
                nic.InterfaceId,
                string.IsNullOrWhiteSpace(device?.ConnectionName) ? nic.ConnectionName : device!.ConnectionName,
                string.IsNullOrWhiteSpace(device?.Description) ? nic.Description : device!.Description,
                nic.Type,
                device?.PnpDeviceId,
                device?.PhysicalAdapter,
                nic.HasMacAddress);

            snapshots.Add(new AdapterSnapshot(facts, EnabledState(device?.NetEnabled), AdapterClassifier.Classify(facts)));
        }

        // Adapters that exist as devices but are not reported by the network
        // stack are listed too. A disabled device is exactly the one recovery
        // has to find, so it must not disappear from the snapshot.
        foreach (var (key, device) in devices)
        {
            if (matched.Contains(key))
            {
                continue;
            }

            var facts = new AdapterFacts(
                "{" + key + "}",
                device.ConnectionName,
                device.Description,
                NetworkInterfaceType.Unknown,
                device.PnpDeviceId,
                device.PhysicalAdapter,
                HasMacAddress: false);

            snapshots.Add(new AdapterSnapshot(facts, EnabledState(device.NetEnabled), AdapterClassifier.Classify(facts)));
        }

        return snapshots;
    }

    /// <summary>
    /// Whether the device is enabled, as reported by WMI rather than inferred
    /// from the presence of a network interface. Presence and absence of a
    /// usable WMI value are both Unknown: only a value read from a successful
    /// device query is a fact the switch may act on.
    /// </summary>
    private static AdapterEnabledState EnabledState(bool? netEnabled) => netEnabled switch
    {
        true => AdapterEnabledState.Enabled,
        false => AdapterEnabledState.Disabled,
        null => AdapterEnabledState.Unknown,
    };

    private static Dictionary<string, DeviceRow> EmptyDevices() =>
        new Dictionary<string, DeviceRow>(StringComparer.OrdinalIgnoreCase);

    private static List<InterfaceRow> ReadInterfaces()
    {
        var rows = new List<InterfaceRow>();

        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            rows.Add(new InterfaceRow(
                nic.Id,
                nic.Name,
                nic.Description,
                nic.NetworkInterfaceType,
                nic.GetPhysicalAddress().GetAddressBytes().Length > 0));
        }

        return rows;
    }

    /// <summary>The WMI enumeration options; the timeout bounds the query.</summary>
    internal static System.Management.EnumerationOptions CreateEnumerationOptions() => new()
    {
        Timeout = WmiQueryTimeout,
        ReturnImmediately = false,
    };

    /// <summary>
    /// Connection options for the local WMI scope. Without an explicit timeout
    /// the connection default is unbounded, so a wedged provider could hold the
    /// worker thread inside ConnectServer forever.
    /// </summary>
    internal static System.Management.ConnectionOptions CreateConnectionOptions() => new()
    {
        Timeout = WmiQueryTimeout,
    };

    private static System.Management.ManagementScope CreateScope() =>
        new(@"root\CIMV2", CreateConnectionOptions());

    private static DeviceReadResult ReadDevicesWithError()
    {
        var devices = new Dictionary<string, DeviceRow>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using var searcher = new ManagementObjectSearcher(
                CreateScope(),
                new ObjectQuery(AdapterQuery),
                CreateEnumerationOptions());
            using var results = searcher.Get();

            foreach (var entry in results)
            {
                if (entry is not ManagementObject item)
                {
                    continue;
                }

                using (item)
                {
                    var key = NormalizeGuid(item["GUID"] as string);
                    if (key.Length == 0)
                    {
                        continue;
                    }

                    devices[key] = new DeviceRow(
                        item["NetConnectionID"] as string ?? string.Empty,
                        item["Name"] as string ?? string.Empty,
                        item["PNPDeviceID"] as string,
                        item["PhysicalAdapter"] as bool?,
                        item["NetEnabled"] as bool?);
                }
            }

            return new DeviceReadResult(devices, Error: null);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The caller receives the failure and marks the observation
            // incomplete; a partial dictionary is discarded so no half-read
            // device row can be mistaken for a fact. Only the exception type
            // name is kept or logged, never the message.
            return new DeviceReadResult(EmptyDevices(), exception);
        }
    }

    private static string NormalizeGuid(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        return value.Trim().Trim('{', '}').ToUpperInvariant();
    }

    /// <summary>One interface as the operating system network stack reports it.</summary>
    internal sealed record InterfaceRow(
        string InterfaceId,
        string ConnectionName,
        string Description,
        NetworkInterfaceType Type,
        bool HasMacAddress);

    /// <summary>One adapter as the WMI device view reports it.</summary>
    internal sealed record DeviceRow(
        string ConnectionName,
        string Description,
        string? PnpDeviceId,
        bool? PhysicalAdapter,
        bool? NetEnabled);

    /// <summary>Result of reading the WMI device view, including a failure.</summary>
    /// <param name="Devices">Device rows; empty when the read failed.</param>
    /// <param name="Error">Failure that stopped the read, or null.</param>
    internal sealed record DeviceReadResult(IReadOnlyDictionary<string, DeviceRow> Devices, Exception? Error);
}
