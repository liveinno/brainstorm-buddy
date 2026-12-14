namespace BrainstormBuddy.Ai;

/// <summary>Estimates the rate of visible text after the first delta. No tokenizer or extra text buffer.</summary>
public sealed class StreamTextRate(TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private long? _lastSample;
    private long _chars;

    public double? Observe(int chars)
    {
        if (chars <= 0) return null;
        var now = _time.GetTimestamp();
        if (_lastSample is not long start)
        {
            _lastSample = now;
            return null; // Exclude the wait for the first delta.
        }
        _chars += chars;
        var elapsed = _time.GetElapsedTime(start, now);
        if (elapsed < TimeSpan.FromMilliseconds(500)) return null;
        var rate = _chars / (4 * elapsed.TotalSeconds); // About four characters per text token.
        _lastSample = now;
        _chars = 0;
        return rate;
    }

    public void Reset()
    {
        _lastSample = null;
        _chars = 0;
    }
}
