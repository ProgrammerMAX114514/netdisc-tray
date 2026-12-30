// SPDX-License-Identifier: Apache-2.0

using System.Net.NetworkInformation;
using NetDisc.Core.Adapters;
using NetDisc.Core.Diagnostics;

namespace NetDisc.Core.Tests;

public sealed class SelfTestRunnerTests
{
    [Fact]
    public void BuildReportsACompleteEnumerationAndItsStates()
    {
        var enumeration = new AdapterEnumeration(
            [
                Snapshot(AdapterEnabledState.Enabled),
                Snapshot(AdapterEnabledState.Disabled),
            ],
            AdapterEnumerationCompleteness.Complete);

        var report = SelfTestRunner.Build(enumeration);

        Assert.Equal(SelfTestRunner.ObservationComplete, report.Observation);
        Assert.Null(report.ObservationError);
        Assert.Equal(2, report.AdapterCount);
        Assert.True(report.Adapters[0].IsEnabled);
        Assert.False(report.Adapters[1].IsEnabled);
        Assert.True(report.Adapters[0].Include);
    }

    [Fact]
    public void BuildMarksAnIncompleteObservationAndKeepsUnknownStateUnknown()
    {
        var enumeration = new AdapterEnumeration(
            [Snapshot(AdapterEnabledState.Unknown)],
            AdapterEnumerationCompleteness.InterfacesOnly,
            "InvalidOperationException");

        var report = SelfTestRunner.Build(enumeration);

        Assert.Equal(SelfTestRunner.ObservationIncomplete, report.Observation);
        Assert.Equal("InvalidOperationException", report.ObservationError);
        var adapter = Assert.Single(report.Adapters);
        Assert.Null(adapter.IsEnabled);
    }

    private static AdapterSnapshot Snapshot(AdapterEnabledState state) =>
        new(
            new AdapterFacts(
                "{1B2C3D4E-0000-0000-0000-000000000000}",
                "Ethernet",
                "Test adapter",
                NetworkInterfaceType.Ethernet,
                @"PCI\VEN_10EC&DEV_8125",
                PhysicalAdapter: true,
                HasMacAddress: true),
            state,
            AdapterClassification.Keep(AdapterConfidence.High));
}
