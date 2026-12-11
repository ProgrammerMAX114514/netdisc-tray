// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Management;
using System.Net.NetworkInformation;
using System.Threading;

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

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<AdapterSnapshot>> EnumerateAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Enumerate());
    }

    internal static IReadOnlyList<AdapterSnapshot> Enumerate() => Merge(ReadInterfaces(), ReadDevices());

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

            snapshots.Add(new AdapterSnapshot(facts, IsEnabledByDevice(device?.NetEnabled), AdapterClassifier.Classify(facts)));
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

            snapshots.Add(new AdapterSnapshot(facts, IsEnabledByDevice(device.NetEnabled), AdapterClassifier.Classify(facts)));
        }

        return snapshots;
    }

    /// <summary>
    /// Whether the device is enabled, as reported by WMI rather than inferred
    /// from the presence of a network interface.
    /// </summary>
    /// <remarks>
    /// Presence is not evidence of enablement. Windows keeps returning an
    /// interface for a device it has just disabled, with the media state down,
    /// and that is exactly the state a switch has to observe. A device the WMI
    /// view does not know falls back to enabled, which matches the behaviour of
    /// a machine where WMI is unavailable.
    /// </remarks>
    private static bool IsEnabledByDevice(bool? netEnabled) => netEnabled ?? true;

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

    private static Dictionary<string, DeviceRow> ReadDevices()
    {
        var devices = new Dictionary<string, DeviceRow>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using var searcher = new ManagementObjectSearcher(AdapterQuery);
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
        }
        catch (ManagementException)
        {
            // WMI is unavailable or the query failed. Classification degrades to
            // the weaker evidence chain instead of failing the whole operation.
        }
        catch (UnauthorizedAccessException)
        {
        }
        catch (PlatformNotSupportedException)
        {
        }

        return devices;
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
}
