using System;

namespace Yata.Services;

/// <summary>Where a click or drag on the progress bar lands.</summary>
internal static class SeekMath
{
    /// <summary>0 to 1 along a bar; 0 for a bar with no width yet or a bad coordinate.</summary>
    public static double Fraction(double x, double width) =>
        width > 0 && double.IsFinite(x) ? Math.Clamp(x / width, 0, 1) : 0;

    public static TimeSpan Target(double fraction, TimeSpan duration) =>
        duration <= TimeSpan.Zero || !double.IsFinite(fraction)
            ? TimeSpan.Zero
            : TimeSpan.FromTicks((long)(duration.Ticks * Math.Clamp(fraction, 0, 1)));

    /// <summary>Not before the start, and not past the end when the length is known.</summary>
    public static TimeSpan Clamp(TimeSpan position, TimeSpan duration)
    {
        if (position < TimeSpan.Zero)
            return TimeSpan.Zero;
        return duration > TimeSpan.Zero && position > duration ? duration : position;
    }
}
