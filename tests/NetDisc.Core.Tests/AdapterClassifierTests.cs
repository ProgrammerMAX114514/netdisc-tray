// SPDX-License-Identifier: Apache-2.0

using System.Net.NetworkInformation;
using NetDisc.Core.Adapters;

namespace NetDisc.Core.Tests;

public sealed class AdapterClassifierTests
{
    private static AdapterFacts Facts(
        string description,
        string? pnpDeviceId,
        bool? physicalAdapter = true,
        NetworkInterfaceType type = NetworkInterfaceType.Ethernet,
        bool hasMac = true,
        string connectionName = "Ethernet")
        => new("{00000000-0000-0000-0000-000000000001}", connectionName, description, type, pnpDeviceId, physicalAdapter, hasMac);

    [Fact]
    public void KeepsPciEthernetAdapter()
    {
        var result = AdapterClassifier.Classify(Facts("Intel(R) Ethernet Connection I219-V", @"PCI\VEN_8086&DEV_15B8"));

        Assert.True(result.Include);
        Assert.Equal(ExclusionReason.None, result.Reason);
        Assert.Equal(AdapterConfidence.High, result.Confidence);
    }

    [Fact]
    public void KeepsUsbWirelessAdapter()
    {
        var result = AdapterClassifier.Classify(
            Facts("Realtek 8812AU Wireless LAN 802.11ac USB NIC", @"USB\VID_0BDA&PID_8812", type: NetworkInterfaceType.Wireless80211));

        Assert.True(result.Include);
        Assert.Equal(AdapterConfidence.High, result.Confidence);
    }

    [Fact]
    public void RejectsLoopbackInterface()
    {
        var result = AdapterClassifier.Classify(
            Facts("Software Loopback Interface 1", @"ROOT\NET\0000", type: NetworkInterfaceType.Loopback));

        Assert.False(result.Include);
        Assert.Equal(ExclusionReason.Loopback, result.Reason);
    }

    [Fact]
    public void RejectsTunnelInterface()
    {
        var result = AdapterClassifier.Classify(
            Facts("Teredo Tunneling Pseudo-Interface", @"ROOT\*TEREDO\0000", type: NetworkInterfaceType.Tunnel));

        Assert.False(result.Include);
        Assert.Equal(ExclusionReason.Tunnel, result.Reason);
    }

    [Fact]
    public void RejectsHyperVVirtualAdapter()
    {
        var result = AdapterClassifier.Classify(
            Facts("Hyper-V Virtual Ethernet Adapter", @"VMBUS\{2B4D0C9A}", physicalAdapter: false));

        Assert.False(result.Include);
        Assert.Equal(ExclusionReason.VirtualDescription, result.Reason);
    }

    [Fact]
    public void RejectsVmwareAdapter()
    {
        var result = AdapterClassifier.Classify(
            Facts("VMware Virtual Ethernet Adapter for VMnet8", @"ROOT\VMNET\0001", physicalAdapter: false));

        Assert.False(result.Include);
        Assert.Equal(ExclusionReason.VirtualDescription, result.Reason);
    }

    [Fact]
    public void RejectsVmxnet3Adapter()
    {
        // VMware's paravirtualised NIC sits on PCI and its description contains
        // neither "vmware" nor "virtual", so only the chip name identifies it.
        // WMI still reports it as physical, which is what made this a defect.
        var result = AdapterClassifier.Classify(
            Facts("vmxnet3 Ethernet Adapter", @"PCI\VEN_15AD&DEV_07B0", physicalAdapter: true));

        Assert.False(result.Include);
        Assert.Equal(ExclusionReason.VirtualDescription, result.Reason);
    }

    [Fact]
    public void RejectsVirtioAdapter()
    {
        var result = AdapterClassifier.Classify(
            Facts("Red Hat VirtIO Ethernet Adapter", @"PCI\VEN_1AF4&DEV_1000", physicalAdapter: true));

        Assert.False(result.Include);
        Assert.Equal(ExclusionReason.VirtualDescription, result.Reason);
    }

    [Fact]
    public void RejectsTapAdapter()
    {
        var result = AdapterClassifier.Classify(
            Facts("TAP-Windows Adapter V9", @"ROOT\NET\0002", physicalAdapter: false));

        Assert.False(result.Include);
        Assert.Equal(ExclusionReason.VirtualDescription, result.Reason);
    }

    [Fact]
    public void RejectsWintunAdapter()
    {
        var result = AdapterClassifier.Classify(
            Facts("WireGuard Tunnel", @"SWD\WINTUN\{1111}", physicalAdapter: false));

        Assert.False(result.Include);
        Assert.Equal(ExclusionReason.VirtualDescription, result.Reason);
    }

    [Fact]
    public void RejectsBluetoothPersonalAreaNetwork()
    {
        // Windows reports Bluetooth PAN as an Ethernet interface, so only the
        // description and the enumerator identify it.
        var result = AdapterClassifier.Classify(
            Facts("Bluetooth Device (Personal Area Network)", @"BTHENUM\{0000110B}", physicalAdapter: true));

        Assert.False(result.Include);
        Assert.Equal(ExclusionReason.VirtualDescription, result.Reason);
    }

    [Fact]
    public void RejectsWifiDirectVirtualAdapter()
    {
        var result = AdapterClassifier.Classify(
            Facts("Microsoft Wi-Fi Direct Virtual Adapter #2", @"SWD\MSRRAS\{2222}", physicalAdapter: false));

        Assert.False(result.Include);
        Assert.Equal(ExclusionReason.VirtualDescription, result.Reason);
    }

    [Fact]
    public void RejectsSoftwareAdapterWithRootEnumerator()
    {
        var result = AdapterClassifier.Classify(
            Facts("Microsoft Kernel Debug Network Adapter", @"ROOT\KDNIC\0000", physicalAdapter: true));

        Assert.False(result.Include);
        Assert.Equal(ExclusionReason.NonPhysicalEnumerator, result.Reason);
    }

    [Fact]
    public void RejectsAdapterWithoutPnpDeviceId()
    {
        var result = AdapterClassifier.Classify(Facts("Unknown NIC", pnpDeviceId: null));

        Assert.False(result.Include);
        Assert.Equal(ExclusionReason.NoPnpDevice, result.Reason);
    }

    [Fact]
    public void RejectsAdapterMarkedNotPhysical()
    {
        var result = AdapterClassifier.Classify(
            Facts("Some PCI Network Device", @"PCI\VEN_1234&DEV_5678", physicalAdapter: false));

        Assert.False(result.Include);
        Assert.Equal(ExclusionReason.NotPhysicalAdapter, result.Reason);
    }

    [Fact]
    public void KeepsAdapterWithMediumConfidenceWhenWmiIsUnavailable()
    {
        var result = AdapterClassifier.Classify(
            Facts("Intel(R) Wi-Fi 6 AX200 160MHz", @"PCI\VEN_8086&DEV_2723", physicalAdapter: null));

        Assert.True(result.Include);
        Assert.Equal(AdapterConfidence.Medium, result.Confidence);
    }

    [Fact]
    public void RejectsAdapterWithoutMacWhenWmiIsUnavailable()
    {
        var result = AdapterClassifier.Classify(
            Facts("Intel(R) Wi-Fi 6 AX200 160MHz", @"PCI\VEN_8086&DEV_2723", physicalAdapter: null, hasMac: false));

        Assert.False(result.Include);
        Assert.Equal(ExclusionReason.NoMacAddress, result.Reason);
    }

    [Fact]
    public void RejectsAdapterWithoutConnectionName()
    {
        var result = AdapterClassifier.Classify(
            Facts("Intel(R) Ethernet Connection I219-V", @"PCI\VEN_8086&DEV_15B8", connectionName: " "));

        Assert.False(result.Include);
        Assert.Equal(ExclusionReason.NoConnectionName, result.Reason);
    }
}
