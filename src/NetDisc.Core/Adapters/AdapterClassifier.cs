// SPDX-License-Identifier: Apache-2.0

using System;
using System.Net.NetworkInformation;

namespace NetDisc.Core.Adapters;

/// <summary>
/// Decides which adapters take part in switching. The classifier is a pure
/// function so that the whole decision table is unit testable without touching
/// the network stack.
/// </summary>
/// <remarks>
/// Rules are evaluated in order and exclusion wins. When the evidence is
/// ambiguous the adapter is excluded: wrongly disabling a virtual adapter breaks
/// VPN and container networking, whereas missing a rarely used physical adapter
/// is visible through the <c>--list-adapters</c> diagnostic.
/// </remarks>
public static class AdapterClassifier
{
    private static readonly string[] VirtualDescriptionMarkers =
    [
        "virtual",
        "hyper-v",
        "vethernet",
        "vmware",
        "vmxnet",
        "virtualbox",
        "virtio",
        "tap-",
        "tap adapter",
        "wintun",
        "wireguard",
        "tailscale",
        "zerotier",
        "openvpn",
        "anyconnect",
        "sangfor",
        "fortinet",
        "npcap",
        "loopback",
        "bluetooth",
        "personal area network",
        "wi-fi direct",
        "docker",
        "wsl",
        "container",
        "teredo",
        "isatap",
        "6to4",
        "vpn",
        "wan miniport",
    ];

    private static readonly string[] PhysicalEnumerators = ["PCI", "USB", "SD"];

    /// <summary>Classifies one adapter.</summary>
    public static AdapterClassification Classify(in AdapterFacts facts)
    {
        if (string.IsNullOrWhiteSpace(facts.ConnectionName))
        {
            return AdapterClassification.Exclude(ExclusionReason.NoConnectionName);
        }

        if (facts.InterfaceType == NetworkInterfaceType.Loopback)
        {
            return AdapterClassification.Exclude(ExclusionReason.Loopback);
        }

        if (facts.InterfaceType == NetworkInterfaceType.Tunnel)
        {
            return AdapterClassification.Exclude(ExclusionReason.Tunnel);
        }

        if (HasVirtualMarker(facts.Description))
        {
            return AdapterClassification.Exclude(ExclusionReason.VirtualDescription);
        }

        if (string.IsNullOrWhiteSpace(facts.PnpDeviceId))
        {
            return AdapterClassification.Exclude(ExclusionReason.NoPnpDevice);
        }

        if (!HasPhysicalEnumerator(facts.PnpDeviceId))
        {
            return AdapterClassification.Exclude(ExclusionReason.NonPhysicalEnumerator);
        }

        if (facts.PhysicalAdapter == false)
        {
            return AdapterClassification.Exclude(ExclusionReason.NotPhysicalAdapter);
        }

        if (facts.PhysicalAdapter is null)
        {
            // WMI did not answer, so fall back to the weaker evidence chain:
            // physical enumerator, no virtual marker, and a hardware address.
            return facts.HasMacAddress
                ? AdapterClassification.Keep(AdapterConfidence.Medium)
                : AdapterClassification.Exclude(ExclusionReason.NoMacAddress);
        }

        return AdapterClassification.Keep(AdapterConfidence.High);
    }

    private static bool HasVirtualMarker(string description)
    {
        if (string.IsNullOrEmpty(description))
        {
            return false;
        }

        foreach (var marker in VirtualDescriptionMarkers)
        {
            if (description.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasPhysicalEnumerator(string pnpDeviceId)
    {
        var separator = pnpDeviceId.IndexOf('\\', StringComparison.Ordinal);
        var enumerator = separator < 0 ? pnpDeviceId.AsSpan() : pnpDeviceId.AsSpan(0, separator);

        foreach (var candidate in PhysicalEnumerators)
        {
            if (enumerator.Equals(candidate, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
