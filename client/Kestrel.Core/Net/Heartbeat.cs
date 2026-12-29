namespace Kestrel.Core.Net;

/// <summary>Heartbeat timing: about every 60 seconds, with ±15% jitter.</summary>
public static class HeartbeatSchedule
{
    public const double BaseSeconds = 60.0;
    public const double Jitter = 0.15;

    public static TimeSpan NextDelay(Random random)
    {
        var factor = 1.0 + (random.NextDouble() * 2.0 - 1.0) * Jitter;
        return TimeSpan.FromSeconds(BaseSeconds * factor);
    }
}
