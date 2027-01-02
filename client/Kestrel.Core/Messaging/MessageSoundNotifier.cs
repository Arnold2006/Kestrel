namespace Kestrel.Core;

/// <summary>
/// Decides when a new incoming message plays a sound. One download burst can
/// span several full receive batches. The sound plays once for the burst.
/// </summary>
public sealed class MessageSoundNotifier
{
    private readonly Action _play;
    private bool _playedForBurst;

    public MessageSoundNotifier(Action play)
    {
        _play = play ?? throw new ArgumentNullException(nameof(play));
    }

    /// <summary>
    /// Call after one receive batch. <paramref name="newMessages"/> is the
    /// number of new incoming direct and group messages in the batch.
    /// </summary>
    public void OnReceiveBatch(int newMessages, bool batchFull, bool soundEnabled)
    {
        if (newMessages > 0 && soundEnabled && !_playedForBurst)
        {
            _playedForBurst = true;
            _play();
        }
        if (!batchFull) _playedForBurst = false;
    }

    /// <summary>Forget an unfinished burst after a receive error or when the session ends.</summary>
    public void Reset() => _playedForBurst = false;
}
