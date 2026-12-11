// SPDX-License-Identifier: Apache-2.0

using System.Net.NetworkInformation;
using NetDisc.Core.Adapters;
using DeviceRow = NetDisc.Core.Adapters.WindowsAdapterCatalog.DeviceRow;
using InterfaceRow = NetDisc.Core.Adapters.WindowsAdapterCatalog.InterfaceRow;

namespace NetDisc.Core.Tests;

/// <summary>
/// Covers the merge that decides whether an adapter is enabled. The device state
/// comes from WMI, not from the presence of a network interface: a disabled
/// device keeps showing an interface on some drivers, and a switch that trusts
/// presence can never observe its own result.
/// </summary>
public sealed class WindowsAdapterCatalogTests
{
    private const string InterfaceId = "{1B2C3D4E-0000-0000-0000-000000000000}";
    private const string DeviceKey = "1B2C3D4E-0000-0000-0000-000000000000";
    private const string PnpDeviceId = @"PCI\VEN_10EC&DEV_8125";

    [Fact]
    public void InterfacePresenceDoesNotMeanTheDeviceIsEnabled()
    {
        var interfaces = new[] { Row() };
        var devices = new Dictionary<string, DeviceRow>(StringComparer.OrdinalIgnoreCase)
        {
            [DeviceKey] = Device(netEnabled: false),
        };

        var snapshot = Assert.Single(WindowsAdapterCatalog.Merge(interfaces, devices));

        Assert.False(snapshot.IsEnabled);
        Assert.Equal(PnpDeviceId, snapshot.Facts.PnpDeviceId);
        Assert.True(snapshot.Classification.Include);
    }

    [Fact]
    public void EnabledDeviceIsReportedAsEnabled()
    {
        var interfaces = new[] { Row() };
        var devices = new Dictionary<string, DeviceRow>(StringComparer.OrdinalIgnoreCase)
        {
            [DeviceKey] = Device(netEnabled: true),
        };

        var snapshot = Assert.Single(WindowsAdapterCatalog.Merge(interfaces, devices));

        Assert.True(snapshot.IsEnabled);
    }

    [Fact]
    public void InterfaceWithoutDeviceRowFallsBackToEnabled()
    {
        // WMI unavailable is not the same as an adapter being disabled: the
        // weaker evidence chain applies and classification decides inclusion.
        var interfaces = new[] { Row() };

        var snapshot = Assert.Single(
            WindowsAdapterCatalog.Merge(
                interfaces,
                new Dictionary<string, DeviceRow>(StringComparer.OrdinalIgnoreCase)));

        Assert.True(snapshot.IsEnabled);
    }

    [Fact]
    public void DisabledDeviceMissingFromTheNetworkStackIsStillListed()
    {
        // A device that dropped out of the network stack is the one recovery has
        // to find, so the snapshot must keep it, with IsEnabled false.
        var devices = new Dictionary<string, DeviceRow>(StringComparer.OrdinalIgnoreCase)
        {
            [DeviceKey] = Device(netEnabled: false),
        };

        var snapshot = Assert.Single(
            WindowsAdapterCatalog.Merge(
                Array.Empty<WindowsAdapterCatalog.InterfaceRow>(),
                devices));

        Assert.False(snapshot.IsEnabled);
        Assert.Equal(InterfaceId, snapshot.Facts.InterfaceId);
        Assert.Equal(PnpDeviceId, snapshot.Facts.PnpDeviceId);
        Assert.True(snapshot.Classification.Include);
    }

    [Fact]
    public void DeviceMissingFromTheNetworkStackKeepsItsReportedState()
    {
        var devices = new Dictionary<string, DeviceRow>(StringComparer.OrdinalIgnoreCase)
        {
            [DeviceKey] = Device(netEnabled: true),
        };

        var snapshot = Assert.Single(
            WindowsAdapterCatalog.Merge(
                Array.Empty<WindowsAdapterCatalog.InterfaceRow>(),
                devices));

        Assert.True(snapshot.IsEnabled);
    }

    private static WindowsAdapterCatalog.InterfaceRow Row() =>
        new(InterfaceId, "Ethernet", "Realtek PCIe 2.5GbE Family Controller", NetworkInterfaceType.Ethernet, HasMacAddress: true);

    private static WindowsAdapterCatalog.DeviceRow Device(bool? netEnabled) =>
        new("Ethernet", "Realtek PCIe 2.5GbE Family Controller", PnpDeviceId, PhysicalAdapter: true, netEnabled);
}
