using Yata.Services;

namespace Yata.Tests;

/// <summary>Counting the position locally when a player's timeline is frozen, zeroed or stale; and scrubbing.</summary>
public class PlaybackClockTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private TimeSpan _time = TimeSpan.FromHours(1);

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);
    private void Wait(double seconds) => _time += S(seconds);

    private PlaybackClock Playing(double position, double duration = 200)
    {
        var clock = new PlaybackClock(() => _time) { Duration = S(duration) };
        clock.SetPlaying(true);
        clock.Report(S(position), Now, Now);
        return clock;
    }

    [Fact]
    public void Counts_on_from_the_report_including_its_age()
    {
        var clock = new PlaybackClock(() => _time) { Duration = S(200) };
        clock.SetPlaying(true);
        clock.Report(S(30), Now - S(2), Now);
        Wait(5);

        Assert.Equal(S(37), clock.Position);
    }

    [Fact]
    public void A_frozen_report_does_not_drag_it_back()
    {
        var clock = Playing(30);
        Wait(10);

        Assert.False(clock.Report(S(30), Now + S(10), Now + S(10)));
        Assert.Equal(S(40), clock.Position);
    }

    [Fact]
    public void A_zeroed_timestamp_adds_no_age()
    {
        var clock = new PlaybackClock(() => _time);
        clock.SetPlaying(true);
        clock.Report(TimeSpan.Zero, default, Now);
        Wait(3);

        Assert.Equal(S(3), clock.Position); // No duration either: not capped at zero.
    }

    [Fact]
    public void Pause_stops_at_once_and_resume_does_not_count_the_pause()
    {
        var clock = Playing(30);
        Wait(5);
        clock.SetPlaying(false);
        Wait(60);
        Assert.Equal(S(35), clock.Position);

        clock.SetPlaying(true);
        clock.Report(S(35.2), Now, Now + S(65)); // Stamped before the pause.
        Assert.Equal(S(35.2), clock.Position);
    }

    [Fact]
    public void A_seek_holds_against_the_old_report()
    {
        var clock = Playing(30);
        clock.Seek(S(90));
        clock.Report(S(30), Now, Now);

        Assert.Equal(S(90), clock.Position);
    }

    [Fact]
    public void A_new_track_restarts_unless_its_report_just_arrived()
    {
        var clock = Playing(30);
        Wait(10);
        clock.NewTrack();
        Assert.Equal(TimeSpan.Zero, clock.Position);

        clock.Report(S(4), Now, Now);
        clock.NewTrack();
        Assert.Equal(S(4), clock.Position);
    }

    [Fact]
    public void Another_session_starts_clean()
    {
        var clock = Playing(30);
        clock.Reset();

        Assert.Equal(TimeSpan.Zero, clock.Position);
        Assert.False(clock.IsPlaying);
    }

    [Theory]
    [InlineData(-20, 100, 0)]
    [InlineData(50, 100, 0.5)]
    [InlineData(500, 100, 1)]
    [InlineData(5, 0, 0)]
    [InlineData(double.NaN, 100, 0)]
    public void Scrub_fraction_stays_on_the_bar(double x, double width, double expected) =>
        Assert.Equal(expected, SeekMath.Fraction(x, width));

    [Theory]
    [InlineData(-5, 0)]
    [InlineData(50, 50)]
    [InlineData(999, 200)]
    public void Positions_are_clamped_to_the_track(double position, double expected) =>
        Assert.Equal(S(expected), SeekMath.Clamp(S(position), S(200)));

    [Fact]
    public void Scrub_target_follows_the_fraction()
    {
        Assert.Equal(S(50), SeekMath.Target(0.25, S(200)));
        Assert.Equal(S(200), SeekMath.Target(3, S(200)));
        Assert.Equal(TimeSpan.Zero, SeekMath.Target(0.5, TimeSpan.Zero));
    }
}
