// SPDX-License-Identifier: Apache-2.0

using NetDisc.Core.Logging;

namespace NetDisc.Core.Tests;

public sealed class AlertThrottleTests
{
    [Fact]
    public void EmitsTheFirstAlertAndSuppressesRepeatsUntilTheIntervalElapses()
    {
        var time = new ManualTimeProvider();
        var throttle = new AlertThrottle(TimeSpan.FromMinutes(5), time);

        Assert.True(throttle.TryEmit());
        Assert.False(throttle.TryEmit());

        time.Advance(TimeSpan.FromMinutes(4) + TimeSpan.FromSeconds(59));
        Assert.False(throttle.TryEmit());

        time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(throttle.TryEmit());
        Assert.False(throttle.TryEmit());
    }

    [Fact]
    public void ResetMakesTheNextAlertImmediate()
    {
        var time = new ManualTimeProvider();
        var throttle = new AlertThrottle(TimeSpan.FromMinutes(5), time);

        Assert.True(throttle.TryEmit());
        Assert.False(throttle.TryEmit());

        throttle.Reset();

        Assert.True(throttle.TryEmit());
    }

    [Fact]
    public void RejectsANonPositiveInterval()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new AlertThrottle(TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AlertThrottle(TimeSpan.FromSeconds(-1)));
    }
}
