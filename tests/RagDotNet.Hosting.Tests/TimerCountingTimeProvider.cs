using System.Collections.Concurrent;
using Microsoft.Extensions.Time.Testing;

namespace RagDotNet.Hosting.Tests;

/// <summary>
/// Passes everything to a <see cref="FakeTimeProvider"/> and counts the timers created for each due time, so a test can
/// wait until the code under test has started waiting (with <c>Task.Delay</c>) before it advances the clock. Advancing first
/// would schedule that wait from the later time, and the advance would not end it.
/// </summary>
internal sealed class TimerCountingTimeProvider(FakeTimeProvider inner) : TimeProvider
{
    private readonly ConcurrentDictionary<TimeSpan, int> _created = new();

    /// <summary>How many timers have been created with this due time.</summary>
    public int Created(TimeSpan dueTime) => _created.GetValueOrDefault(dueTime);

    public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();

    public override long GetTimestamp() => inner.GetTimestamp();

    public override long TimestampFrequency => inner.TimestampFrequency;

    public override TimeZoneInfo LocalTimeZone => inner.LocalTimeZone;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = inner.CreateTimer(callback, state, dueTime, period);
        _created.AddOrUpdate(dueTime, 1, (_, n) => n + 1);
        return timer;
    }
}
