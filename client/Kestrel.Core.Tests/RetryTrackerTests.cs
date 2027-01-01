using Xunit;

namespace Kestrel.Core.Tests;

public class RetryTrackerTests
{
    [Fact]
    public void DelaysDoubleFromFourSecondsAndCapAtFiveMinutes()
    {
        Assert.Equal(TimeSpan.FromSeconds(4), RetryTracker.DelayFor(1));
        Assert.Equal(TimeSpan.FromSeconds(8), RetryTracker.DelayFor(2));
        Assert.Equal(TimeSpan.FromSeconds(16), RetryTracker.DelayFor(3));
        Assert.Equal(TimeSpan.FromSeconds(32), RetryTracker.DelayFor(4));
        Assert.Equal(TimeSpan.FromSeconds(64), RetryTracker.DelayFor(5));
        Assert.Equal(TimeSpan.FromSeconds(128), RetryTracker.DelayFor(6));
        Assert.Equal(TimeSpan.FromSeconds(256), RetryTracker.DelayFor(7));
        Assert.Equal(TimeSpan.FromSeconds(300), RetryTracker.DelayFor(8));
        Assert.Equal(TimeSpan.FromSeconds(300), RetryTracker.DelayFor(20));
    }

    [Fact]
    public void TracksRetryWindowAndResetStartsAgain()
    {
        var tracker = new RetryTracker();
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        Assert.False(tracker.IsWaiting("bob", now));

        tracker.Fail("bob", now);
        Assert.True(tracker.IsWaiting("bob", now));
        Assert.True(tracker.IsWaiting("bob", now + TimeSpan.FromSeconds(3)));
        Assert.False(tracker.IsWaiting("bob", now + TimeSpan.FromSeconds(4)));

        tracker.Fail("bob", now + TimeSpan.FromSeconds(4));
        Assert.True(tracker.IsWaiting("bob", now + TimeSpan.FromSeconds(11)));
        Assert.False(tracker.IsWaiting("bob", now + TimeSpan.FromSeconds(12)));

        tracker.Reset("bob");
        Assert.False(tracker.IsWaiting("bob", now));
        tracker.Fail("bob", now);
        Assert.True(tracker.IsWaiting("bob", now + TimeSpan.FromSeconds(3)));
        Assert.False(tracker.IsWaiting("bob", now + TimeSpan.FromSeconds(4)));
    }

    [Fact]
    public void KeysHaveSeparateRetryWindows()
    {
        var tracker = new RetryTracker();
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        tracker.Fail("bob", now);
        Assert.True(tracker.IsWaiting("bob", now));
        Assert.False(tracker.IsWaiting("carol", now));
    }
}
