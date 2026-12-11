namespace LandingRecorder.Models;

/// <summary>
/// Time lookups over points in time order, and the arithmetic of the graph's visible time window: lookups are
/// binary searches, so they stay cheap however long a recording is.
/// </summary>
public static class TimeWindow
{
    /// <summary>Index of the first point at or after <paramref name="timeSeconds"/>; Count if there's none.</summary>
    public static int FirstIndexAtOrAfter(IReadOnlyList<DataPoint> points, double timeSeconds)
    {
        int low = 0, high = points.Count;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (points[middle].TimeSeconds < timeSeconds)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }

    /// <summary>Index of the point nearest <paramref name="timeSeconds"/> (the earlier one on a tie); null without points.</summary>
    public static int? NearestIndex(IReadOnlyList<DataPoint> points, double timeSeconds)
    {
        if (points.Count == 0)
        {
            return null;
        }

        var after = FirstIndexAtOrAfter(points, timeSeconds);
        if (after == 0)
        {
            return 0;
        }

        if (after == points.Count)
        {
            return points.Count - 1;
        }

        return timeSeconds - points[after - 1].TimeSeconds <= points[after].TimeSeconds - timeSeconds ? after - 1 : after;
    }

    /// <summary>Width of the visible window: the whole duration when shorter than <paramref name="maxSeconds"/>, at least 1 s.</summary>
    public static double WindowSeconds(double durationSeconds, double maxSeconds) => Math.Clamp(durationSeconds, 1, Math.Max(1, maxSeconds));

    /// <summary>
    /// Index range of the points to draw for the window starting at <paramref name="viewStartSeconds"/>, including one
    /// point just outside each edge so lines run to the edges; (0, 0) without points.
    /// </summary>
    public static (int First, int Count) VisibleRange(IReadOnlyList<DataPoint> points, double viewStartSeconds, double windowSeconds)
    {
        if (points.Count == 0)
        {
            return (0, 0);
        }

        var first = Math.Max(0, FirstIndexAtOrAfter(points, viewStartSeconds) - 1);
        var last = Math.Min(points.Count - 1, FirstIndexAtOrAfter(points, viewStartSeconds + windowSeconds));
        return (first, last - first + 1);
    }

    /// <summary>
    /// Where the window should start so <paramref name="timeSeconds"/> stays in view while it advances (video playback):
    /// unchanged while the time is within the first <paramref name="triggerFraction"/> of the window, otherwise paged
    /// so the time sits <paramref name="leadFraction"/> of the window in from the left edge. Not clamped.
    /// </summary>
    public static double PageToKeepVisible(double viewStartSeconds, double windowSeconds, double timeSeconds, double triggerFraction, double leadFraction) =>
        timeSeconds < viewStartSeconds || timeSeconds > viewStartSeconds + windowSeconds * triggerFraction
            ? timeSeconds - windowSeconds * leadFraction
            : viewStartSeconds;
}
