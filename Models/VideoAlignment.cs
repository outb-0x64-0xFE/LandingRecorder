namespace LandingRecorder.Models;

/// <summary>
/// Shifting recorded points so their t=0 is the video's first frame. The video starts a little after the data
/// (the first captured frame arrives some milliseconds after recording starts), so the offset is expected to be
/// small and positive; anything else means a timestamp is wrong, and the points are then left as they are rather
/// than shifted — a wrong shift could otherwise drop every point of the recording.
/// </summary>
public static class VideoAlignment
{
    /// <summary>The largest believable delay between the start of the data and the video's first frame.</summary>
    public const double MaxOffsetSeconds = 5;

    // A few milliseconds early is tolerated: the two timestamps are taken on different threads.
    private const double MinOffsetSeconds = -0.1;

    /// <summary>
    /// The points shifted by <paramref name="offsetSeconds"/> (the video's first frame relative to the data's t=0),
    /// without those from before the first frame; null when the offset isn't believable, or when the shift would
    /// leave no points at all.
    /// </summary>
    public static List<DataPoint>? Align(IReadOnlyList<DataPoint> points, double offsetSeconds)
    {
        if (!double.IsFinite(offsetSeconds) || offsetSeconds < MinOffsetSeconds || offsetSeconds > MaxOffsetSeconds)
        {
            return null;
        }

        var aligned = points
            .Select(point => point with { TimeSeconds = point.TimeSeconds - offsetSeconds })
            .Where(point => point.TimeSeconds >= 0)
            .ToList();
        return aligned.Count > 0 || points.Count == 0 ? aligned : null;
    }
}
