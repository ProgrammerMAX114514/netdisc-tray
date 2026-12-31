// SPDX-License-Identifier: Apache-2.0

using NetDisc.Core.Switching;

namespace NetDisc.Core.Tests;

public sealed class TrayStatusDisplayTests
{
    [Theory]
    [InlineData(true, TrayDisplayKind.Connected)]
    [InlineData(false, TrayDisplayKind.QueryFailed)]
    public void ConnectedRequiresATrustworthyObservation(bool observationComplete, TrayDisplayKind expected)
    {
        Assert.Equal(expected, TrayStatusDisplay.Decide(ToggleState.Connected, observationComplete));
    }

    [Theory]
    [InlineData(ToggleState.Connected, false, TrayDisplayKind.QueryFailed)]
    [InlineData(ToggleState.Connected, true, TrayDisplayKind.Connected)]
    [InlineData(ToggleState.Disconnected, false, TrayDisplayKind.Disconnected)]
    [InlineData(ToggleState.Disconnected, true, TrayDisplayKind.Disconnected)]
    [InlineData(ToggleState.Disconnecting, true, TrayDisplayKind.BusyDisconnecting)]
    [InlineData(ToggleState.Reconnecting, true, TrayDisplayKind.BusyReconnecting)]
    [InlineData(ToggleState.Faulted, true, TrayDisplayKind.Faulted)]
    [InlineData(ToggleState.Faulted, false, TrayDisplayKind.Faulted)]
    public void OtherStatesKeepTheirOwnPresentation(
        ToggleState state,
        bool observationComplete,
        TrayDisplayKind expected)
    {
        Assert.Equal(expected, TrayStatusDisplay.Decide(state, observationComplete));
    }
}
