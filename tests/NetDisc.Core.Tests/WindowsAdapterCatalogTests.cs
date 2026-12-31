// SPDX-License-Identifier: Apache-2.0

using System.Net.NetworkInformation;
using NetDisc.Core.Adapters;
using NetDisc.Core.Logging;
using DeviceReadResult = NetDisc.Core.Adapters.WindowsAdapterCatalog.DeviceReadResult;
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

        Assert.Equal(AdapterEnabledState.Disabled, snapshot.EnabledState);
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

        Assert.Equal(AdapterEnabledState.Enabled, snapshot.EnabledState);
    }

    [Fact]
    public void InterfaceWithoutDeviceRowHasUnknownEnabledState()
    {
        // No WMI row is not evidence that the adapter is enabled: the state is
        // unknown and can support display only, never a successful switch.
        var interfaces = new[] { Row() };

        var snapshot = Assert.Single(
            WindowsAdapterCatalog.Merge(
                interfaces,
                new Dictionary<string, DeviceRow>(StringComparer.OrdinalIgnoreCase)));

        Assert.Equal(AdapterEnabledState.Unknown, snapshot.EnabledState);
    }

    [Fact]
    public void DeviceWithNullNetEnabledHasUnknownState()
    {
        var interfaces = new[] { Row() };
        var devices = new Dictionary<string, DeviceRow>(StringComparer.OrdinalIgnoreCase)
        {
            [DeviceKey] = Device(netEnabled: null),
        };

        var snapshot = Assert.Single(WindowsAdapterCatalog.Merge(interfaces, devices));

        Assert.Equal(AdapterEnabledState.Unknown, snapshot.EnabledState);
    }

    [Fact]
    public void DisabledDeviceMissingFromTheNetworkStackIsStillListed()
    {
        // A device that dropped out of the network stack is the one recovery has
        // to find, so the snapshot must keep it, with Disabled state.
        var devices = new Dictionary<string, DeviceRow>(StringComparer.OrdinalIgnoreCase)
        {
            [DeviceKey] = Device(netEnabled: false),
        };

        var snapshot = Assert.Single(
            WindowsAdapterCatalog.Merge(
                Array.Empty<InterfaceRow>(),
                devices));

        Assert.Equal(AdapterEnabledState.Disabled, snapshot.EnabledState);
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
                Array.Empty<InterfaceRow>(),
                devices));

        Assert.Equal(AdapterEnabledState.Enabled, snapshot.EnabledState);
    }

    [Fact]
    public void EnumerateIsCompleteWhenBothViewsSucceed()
    {
        var log = new RecordingLog();
        var devices = new Dictionary<string, DeviceRow>(StringComparer.OrdinalIgnoreCase)
        {
            [DeviceKey] = Device(netEnabled: true),
        };

        var enumeration = WindowsAdapterCatalog.Enumerate(
            () => [Row()],
            () => new DeviceReadResult(devices, Error: null),
            log);

        Assert.True(enumeration.IsComplete);
        Assert.Null(enumeration.Error);
        var snapshot = Assert.Single(enumeration.Snapshots);
        Assert.Equal(AdapterEnabledState.Enabled, snapshot.EnabledState);
        Assert.Empty(log.Events);
    }

    [Fact]
    public void EnumerateIsInterfacesOnlyWhenWmiFails()
    {
        var log = new RecordingLog();

        var enumeration = WindowsAdapterCatalog.Enumerate(
            () => [Row()],
            () => new DeviceReadResult(
                new Dictionary<string, DeviceRow>(StringComparer.OrdinalIgnoreCase),
                new InvalidOperationException("wmi unavailable")),
            log);

        Assert.Equal(AdapterEnumerationCompleteness.InterfacesOnly, enumeration.Completeness);
        Assert.False(enumeration.IsComplete);
        Assert.Equal(nameof(InvalidOperationException), enumeration.Error);
        var snapshot = Assert.Single(enumeration.Snapshots);
        Assert.Equal(AdapterEnabledState.Unknown, snapshot.EnabledState);
        Assert.True(log.Contains("catalog.wmi_failed"));
    }

    [Fact]
    public void EnumerateIsDevicesOnlyWhenTheNetworkStackFails()
    {
        var log = new RecordingLog();
        var devices = new Dictionary<string, DeviceRow>(StringComparer.OrdinalIgnoreCase)
        {
            [DeviceKey] = Device(netEnabled: true),
        };

        var enumeration = WindowsAdapterCatalog.Enumerate(
            () => throw new InvalidOperationException("interfaces unavailable"),
            () => new DeviceReadResult(devices, Error: null),
            log);

        Assert.Equal(AdapterEnumerationCompleteness.DevicesOnly, enumeration.Completeness);
        Assert.Equal(nameof(InvalidOperationException), enumeration.Error);
        var snapshot = Assert.Single(enumeration.Snapshots);
        Assert.Equal(AdapterEnabledState.Enabled, snapshot.EnabledState);
        Assert.True(log.Contains("catalog.interfaces_failed"));
    }

    [Fact]
    public void EnumerateIsFailedWhenBothViewsFail()
    {
        var log = new RecordingLog();

        var enumeration = WindowsAdapterCatalog.Enumerate(
            () => throw new InvalidOperationException("interfaces unavailable"),
            () => new DeviceReadResult(
                new Dictionary<string, DeviceRow>(StringComparer.OrdinalIgnoreCase),
                new System.Management.ManagementException("wmi unavailable")),
            log);

        Assert.Equal(AdapterEnumerationCompleteness.Failed, enumeration.Completeness);
        Assert.Empty(enumeration.Snapshots);
        Assert.Equal(
            nameof(InvalidOperationException) + "; " + nameof(System.Management.ManagementException),
            enumeration.Error);
        Assert.True(log.Contains("catalog.interfaces_failed"));
        Assert.True(log.Contains("catalog.wmi_failed"));
    }

    [Fact]
    public void EnumerateDiscardsAPartialDeviceRead()
    {
        var log = new RecordingLog();
        var devices = new Dictionary<string, DeviceRow>(StringComparer.OrdinalIgnoreCase)
        {
            [DeviceKey] = Device(netEnabled: true),
        };

        var enumeration = WindowsAdapterCatalog.Enumerate(
            () => [Row()],
            () => new DeviceReadResult(devices, new InvalidOperationException("enumeration failed midway")),
            log);

        Assert.Equal(AdapterEnumerationCompleteness.InterfacesOnly, enumeration.Completeness);
        var snapshot = Assert.Single(enumeration.Snapshots);
        Assert.Equal(AdapterEnabledState.Unknown, snapshot.EnabledState);
    }

    [Fact]
    public void WmiEnumerationOptionsCarryATimeout()
    {
        var options = WindowsAdapterCatalog.CreateEnumerationOptions();

        Assert.Equal(TimeSpan.FromSeconds(5), options.Timeout);
        Assert.False(options.ReturnImmediately);
    }

    [Fact]
    public void WmiConnectionOptionsCarryATimeout()
    {
        var options = WindowsAdapterCatalog.CreateConnectionOptions();

        Assert.Equal(TimeSpan.FromSeconds(5), options.Timeout);
    }

    [Fact]
    public void TimedOutWmiReadIsAnIncompleteObservationNotASuccess()
    {
        var log = new RecordingLog();

        var enumeration = WindowsAdapterCatalog.Enumerate(
            () => [Row()],
            () => new DeviceReadResult(
                new Dictionary<string, DeviceRow>(StringComparer.OrdinalIgnoreCase),
                new System.Management.ManagementException("Timed out")),
            log);

        Assert.Equal(AdapterEnumerationCompleteness.InterfacesOnly, enumeration.Completeness);
        Assert.Equal(nameof(System.Management.ManagementException), enumeration.Error);
        var snapshot = Assert.Single(enumeration.Snapshots);
        Assert.Equal(AdapterEnabledState.Unknown, snapshot.EnabledState);
        Assert.True(log.Contains("catalog.wmi_failed"));
    }

    [Fact]
    public async Task EnumerateAsyncRunsOffTheCallingThread()
    {
        using var release = new ManualResetEventSlim(false);
        using var started = new ManualResetEventSlim(false);
        var callerThread = Environment.CurrentManagedThreadId;
        var workerThread = callerThread;
        var devices = new Dictionary<string, DeviceRow>(StringComparer.OrdinalIgnoreCase)
        {
            [DeviceKey] = Device(netEnabled: true),
        };

        var task = WindowsAdapterCatalog.EnumerateAsync(
            () =>
            {
                workerThread = Environment.CurrentManagedThreadId;
                started.Set();
                release.Wait(TimeSpan.FromSeconds(10));
                return [Row()];
            },
            () => new DeviceReadResult(devices, Error: null),
            log: null,
            interfaceFailureAlert: null,
            deviceFailureAlert: null,
            CancellationToken.None).AsTask();

        Assert.True(started.Wait(TimeSpan.FromSeconds(5)));
        Assert.False(task.IsCompleted);
        Assert.NotEqual(callerThread, workerThread);

        release.Set();

        var enumeration = await task;

        Assert.True(enumeration.IsComplete);
    }

    [Fact]
    public async Task EnumerateAsyncHonorsACancelledTokenBeforeAReadStarts()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var read = false;
        var devices = new Dictionary<string, DeviceRow>(StringComparer.OrdinalIgnoreCase);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await WindowsAdapterCatalog.EnumerateAsync(
                () =>
                {
                    read = true;
                    return [Row()];
                },
                () => new DeviceReadResult(devices, Error: null),
                log: null,
                interfaceFailureAlert: null,
                deviceFailureAlert: null,
                cancellation.Token));

        Assert.False(read);
    }

    [Fact]
    public async Task EnumerateAsyncPropagatesCancellationBetweenTheTwoViews()
    {
        using var cancellation = new CancellationTokenSource();
        var devicesRead = false;
        var devices = new Dictionary<string, DeviceRow>(StringComparer.OrdinalIgnoreCase);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await WindowsAdapterCatalog.EnumerateAsync(
                () =>
                {
                    cancellation.Cancel();
                    return [Row()];
                },
                () =>
                {
                    devicesRead = true;
                    return new DeviceReadResult(devices, Error: null);
                },
                log: null,
                interfaceFailureAlert: null,
                deviceFailureAlert: null,
                cancellation.Token));

        Assert.False(devicesRead);
    }

    [Fact]
    public void FailureWarningsAreThrottledAndResetByASuccessfulRead()
    {
        var time = new ManualTimeProvider();
        var log = new RecordingLog();
        var alert = new AlertThrottle(WindowsAdapterCatalog.AlertInterval, time);
        var empty = new Dictionary<string, DeviceRow>(StringComparer.OrdinalIgnoreCase);
        Func<DeviceReadResult> failing = () => new(empty, new InvalidOperationException("wmi down"));
        Func<DeviceReadResult> healthy = () => new(empty, Error: null);

        WindowsAdapterCatalog.Enumerate(() => [Row()], failing, log, null, alert, CancellationToken.None);
        WindowsAdapterCatalog.Enumerate(() => [Row()], failing, log, null, alert, CancellationToken.None);
        Assert.Equal(1, Count(log, "catalog.wmi_failed"));

        time.Advance(TimeSpan.FromMinutes(5));
        WindowsAdapterCatalog.Enumerate(() => [Row()], failing, log, null, alert, CancellationToken.None);
        Assert.Equal(2, Count(log, "catalog.wmi_failed"));

        WindowsAdapterCatalog.Enumerate(() => [Row()], healthy, log, null, alert, CancellationToken.None);
        WindowsAdapterCatalog.Enumerate(() => [Row()], failing, log, null, alert, CancellationToken.None);
        Assert.Equal(3, Count(log, "catalog.wmi_failed"));
    }

    [Fact]
    public void InterfaceFailureWarningsAreThrottledToo()
    {
        var time = new ManualTimeProvider();
        var log = new RecordingLog();
        var alert = new AlertThrottle(WindowsAdapterCatalog.AlertInterval, time);
        var devices = new Dictionary<string, DeviceRow>(StringComparer.OrdinalIgnoreCase)
        {
            [DeviceKey] = Device(netEnabled: true),
        };

        WindowsAdapterCatalog.Enumerate(
            () => throw new InvalidOperationException("stack busy"),
            () => new DeviceReadResult(devices, Error: null),
            log,
            alert,
            deviceFailureAlert: null,
            CancellationToken.None);
        WindowsAdapterCatalog.Enumerate(
            () => throw new InvalidOperationException("stack busy"),
            () => new DeviceReadResult(devices, Error: null),
            log,
            alert,
            deviceFailureAlert: null,
            CancellationToken.None);

        Assert.Equal(1, Count(log, "catalog.interfaces_failed"));
    }

    private static int Count(RecordingLog log, string eventName) =>
        log.Events.Count(name => string.Equals(name, eventName, StringComparison.Ordinal));

    private static InterfaceRow Row() =>
        new(InterfaceId, "Ethernet", "Realtek PCIe 2.5GbE Family Controller", NetworkInterfaceType.Ethernet, HasMacAddress: true);

    private static DeviceRow Device(bool? netEnabled) =>
        new("Ethernet", "Realtek PCIe 2.5GbE Family Controller", PnpDeviceId, PhysicalAdapter: true, netEnabled);
}
