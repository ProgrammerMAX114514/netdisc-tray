// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Management;
using System.Net.NetworkInformation;
using System.Threading;

namespace NetDisc.Core.Adapters;

/// <summary>
/// Enumerates adapters by merging the operating system view
/// (<see cref="NetworkInterface"/>) with the device view (WMI
/// <c>Win32_NetworkAdapter</c>). The merge is needed because only WMI exposes
/// the PnP device id and the <c>PhysicalAdapter</c> flag, while only
/// <see cref="NetworkInterface"/> exposes the live interface type.
/// </summary>
public sealed class WindowsAdapterCatalog : IAdapterCatalog
{
    private const string AdapterQuery =
        "SELECT GUID, NetConnectionID, Name, PNPDeviceID, PhysicalAdapter FROM Win32_NetworkAdapter " +
        "WHERE NetConnectionID IS NOT NULL";

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<AdapterSnapshot>> EnumerateAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Enumerate());
    }

    internal static IReadOnlyList<AdapterSnapshot> Enumerate()
    {
        var devices = ReadDevices();
        var snapshots = new List<AdapterSnapshot>();
        var matched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            var key = NormalizeGuid(nic.Id);
            if (key.Length == 0)
            {
                continue;
            }

            devices.TryGetValue(key, out var device);
            matched.Add(key);

            var facts = new AdapterFacts(
                nic.Id,
                string.IsNullOrWhiteSpace(device?.ConnectionName) ? nic.Name : device!.ConnectionName,
                string.IsNullOrWhiteSpace(device?.Description) ? nic.Description : device!.Description,
                nic.NetworkInterfaceType,
                device?.PnpDeviceId,
                device?.PhysicalAdapter,
                nic.GetPhysicalAddress().GetAddressBytes().Length > 0);

            snapshots.Add(new AdapterSnapshot(facts, IsEnabled: true, AdapterClassifier.Classify(facts)));
        }

        // Adapters that exist as devices but are not reported by the network
        // stack are disabled. They are listed so that recovery can see them.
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

            snapshots.Add(new AdapterSnapshot(facts, IsEnabled: false, AdapterClassifier.Classify(facts)));
        }

        return snapshots;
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
                        item["PhysicalAdapter"] as bool?);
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

    private sealed record DeviceRow(
        string ConnectionName,
        string Description,
        string? PnpDeviceId,
        bool? PhysicalAdapter);
}
