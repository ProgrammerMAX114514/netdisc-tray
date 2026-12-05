// SPDX-License-Identifier: Apache-2.0

using System.Net.NetworkInformation;

namespace NetDisc.Core.Adapters;

/// <summary>
/// Everything the classifier needs to know about one network interface, merged
/// from <see cref="NetworkInterface"/> and the WMI view of the same device.
/// </summary>
/// <param name="InterfaceId">Interface GUID as reported by <see cref="NetworkInterface.Id"/>.</param>
/// <param name="ConnectionName">Connection name shown in Windows, for example "Ethernet".</param>
/// <param name="Description">Driver description of the adapter.</param>
/// <param name="InterfaceType">Interface type reported by the operating system.</param>
/// <param name="PnpDeviceId">PnP device instance id, for example "PCI\VEN_8086...".</param>
/// <param name="PhysicalAdapter">WMI PhysicalAdapter flag, or null when WMI did not answer.</param>
/// <param name="HasMacAddress">True when the interface reports a hardware address.</param>
public readonly record struct AdapterFacts(
    string InterfaceId,
    string ConnectionName,
    string Description,
    NetworkInterfaceType InterfaceType,
    string? PnpDeviceId,
    bool? PhysicalAdapter,
    bool HasMacAddress);
