using Kestrel.Core;
using Xunit;

namespace Kestrel.Core.Tests;

public class MessageSoundNotifierTests
{
    [Fact]
    public void Plays_for_new_messages_when_the_sound_is_on()
    {
        var plays = 0;
        var notifier = new MessageSoundNotifier(() => plays++);

        notifier.OnReceiveBatch(1, batchFull: false, soundEnabled: true);
        Assert.Equal(1, plays);

        notifier.OnReceiveBatch(2, batchFull: false, soundEnabled: true);
        Assert.Equal(2, plays);
    }

    [Fact]
    public void Stays_quiet_when_the_sound_is_off_or_no_message_arrived()
    {
        var plays = 0;
        var notifier = new MessageSoundNotifier(() => plays++);

        notifier.OnReceiveBatch(3, batchFull: false, soundEnabled: false);
        notifier.OnReceiveBatch(0, batchFull: false, soundEnabled: true);

        Assert.Equal(0, plays);
    }

    [Fact]
    public void Plays_once_for_a_burst_that_spans_full_batches()
    {
        var plays = 0;
        var notifier = new MessageSoundNotifier(() => plays++);

        notifier.OnReceiveBatch(8, batchFull: true, soundEnabled: true);
        notifier.OnReceiveBatch(8, batchFull: true, soundEnabled: true);
        notifier.OnReceiveBatch(3, batchFull: false, soundEnabled: true);

        Assert.Equal(1, plays);

        notifier.OnReceiveBatch(1, batchFull: false, soundEnabled: true);
        Assert.Equal(2, plays);
    }

    [Fact]
    public void Reset_allows_a_sound_after_an_interrupted_burst()
    {
        var plays = 0;
        var notifier = new MessageSoundNotifier(() => plays++);

        notifier.OnReceiveBatch(8, batchFull: true, soundEnabled: true);
        Assert.Equal(1, plays);

        notifier.Reset();
        notifier.OnReceiveBatch(1, batchFull: false, soundEnabled: true);

        Assert.Equal(2, plays);
    }
}
