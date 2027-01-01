using System;
using System.Diagnostics;

namespace Yata.Services;

/// <summary>
/// The playback position, counted locally from the last timeline report that said something new.
/// Players relaying another device often repeat a frozen or zeroed timeline; those repeats are
/// ignored so they can't drag the position (and the lyrics) back.
/// </summary>
internal sealed class PlaybackClock
{
    // A report can't be from the future (beyond rounding) or older than this and still mean anything.
    private static readonly TimeSpan MaxAge = TimeSpan.FromHours(12);
    private static readonly TimeSpan FreshReport = TimeSpan.FromSeconds(1.5);

    private readonly Func<TimeSpan> _monotonic;
    private TimeSpan _anchor;
    private TimeSpan _anchoredAt;
    private TimeSpan? _resumedAt;
    private TimeSpan? _reportedAt;
    private TimeSpan? _lastReported;
    private double _rate = 1;

    /// <param name="monotonic">A clock that never jumps; tests pass a fake one.</param>
    public PlaybackClock(Func<TimeSpan>? monotonic = null)
    {
        if (monotonic == null)
        {
            long start = Stopwatch.GetTimestamp();
            monotonic = () => Stopwatch.GetElapsedTime(start);
        }
        _monotonic = monotonic;
    }

    public bool IsPlaying { get; private set; }
    /// <summary>Zero when the player doesn't say; the position is then not capped.</summary>
    public TimeSpan Duration { get; set; }

    public double Rate
    {
        get => _rate;
        set
        {
            Rebase();
            _rate = double.IsFinite(value) && value > 0 ? value : 1;
        }
    }

    public TimeSpan Position
    {
        get
        {
            var position = _anchor;
            if (IsPlaying)
                position += (_monotonic() - _anchoredAt) * _rate;
            return SeekMath.Clamp(position, Duration);
        }
    }

    /// <summary>Takes a timeline report. Returns false when it repeats what is already known.</summary>
    public bool Report(TimeSpan position, DateTimeOffset updatedAt, DateTimeOffset now)
    {
        // Frozen: the same position again is not news, however new its timestamp, and taking it
        // would drag the count back.
        if (_lastReported == position)
            return false;
        _lastReported = position;

        var stamp = _monotonic();
        var age = now - updatedAt;
        if (!IsPlaying || age < TimeSpan.Zero || age > MaxAge)
            age = TimeSpan.Zero;
        // Time spent paused before a resume must not be counted as played.
        if (_resumedAt is { } resumed && age > stamp - resumed)
            age = stamp - resumed;

        _anchor = position + age * _rate;
        _anchoredAt = stamp;
        _reportedAt = stamp;
        return true;
    }

    public void SetPlaying(bool playing)
    {
        if (playing == IsPlaying)
            return;
        Rebase();
        IsPlaying = playing;
        // Only a resume of something already being followed; on attach the report's age is real.
        if (playing && _reportedAt != null)
            _resumedAt = _anchoredAt;
    }

    public void Seek(TimeSpan target)
    {
        _anchor = SeekMath.Clamp(target, Duration);
        _anchoredAt = _monotonic();
        _resumedAt = _anchoredAt;
    }

    /// <summary>
    /// Another track in the same session. A report that has just arrived already belongs to it;
    /// otherwise count from zero until one does.
    /// </summary>
    public void NewTrack()
    {
        if (_reportedAt is { } at && _monotonic() - at < FreshReport)
            return;
        Seek(TimeSpan.Zero);
    }

    /// <summary>Another session: nothing carries over.</summary>
    public void Reset()
    {
        _lastReported = null;
        _resumedAt = _reportedAt = null;
        _anchor = Duration = TimeSpan.Zero;
        _anchoredAt = _monotonic();
        IsPlaying = false;
        _rate = 1;
    }

    private void Rebase()
    {
        var position = Position;
        _anchoredAt = _monotonic();
        _anchor = position;
    }
}
