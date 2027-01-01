namespace Kestrel.Core;

/// <summary>Tracks failed sends for keys and when each key can try again.</summary>
public sealed class RetryTracker
{
    private static readonly TimeSpan FirstDelay = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(300);
    private const int MaxDoublings = 7;

    private sealed class Entry
    {
        public int Failures;
        public DateTimeOffset RetryAfter;
    }

    private readonly Dictionary<string, Entry> _entries = new();

    /// <summary>Delay after the given number of failures. It doubles from 4 seconds up to 300 seconds.</summary>
    public static TimeSpan DelayFor(int failures)
    {
        if (failures < 1) failures = 1;
        var doublings = Math.Min(failures - 1, MaxDoublings);
        var seconds = Math.Min(MaxDelay.TotalSeconds, FirstDelay.TotalSeconds * Math.Pow(2, doublings));
        return TimeSpan.FromSeconds(seconds);
    }

    /// <summary>True while the key must wait before the next try.</summary>
    public bool IsWaiting(string key, DateTimeOffset now) =>
        _entries.TryGetValue(key, out var entry) && now < entry.RetryAfter;

    /// <summary>Record one failure for the key and set its next retry time.</summary>
    public void Fail(string key, DateTimeOffset now)
    {
        if (!_entries.TryGetValue(key, out var entry))
        {
            entry = new Entry();
            _entries[key] = entry;
        }
        if (entry.Failures < int.MaxValue) entry.Failures++;
        entry.RetryAfter = now + DelayFor(entry.Failures);
    }

    /// <summary>Clear the failure count for the key after a successful try.</summary>
    public void Reset(string key) => _entries.Remove(key);
}
