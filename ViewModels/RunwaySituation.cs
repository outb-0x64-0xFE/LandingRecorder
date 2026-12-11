using LandingRecorder.Models;

namespace LandingRecorder.ViewModels;

/// <summary>
/// Everything the top-down runway view draws for the cursor point: the runway end it's about, the marking
/// positions under the current settings, the horizontal extent to show, the aircraft's path over that runway
/// end, and the cursor sample itself. All distances are along/cross feet in the runway end's frame.
/// </summary>
public sealed record RunwaySituation(
    RunwayEnd End,
    double AimingPointFeet,
    double TouchdownZoneEndFeet,
    double ViewStartFeet,
    double ViewEndFeet,
    IReadOnlyList<RunwayPathPoint> Path,
    PositionSample Cursor,
    double CursorAlong,
    double CursorCross)
{
    /// <summary>Builds the situation of point <paramref name="index"/>, or null if it isn't about any runway.</summary>
    public static RunwaySituation? Build(IReadOnlyList<DataPoint> points, RunwayTrack track, int index, AppSettings settings)
    {
        if (index < 0 || index >= points.Count || index >= track.Assignments.Count
            || track.Assignments[index] is not int endIndex || points[index].Position is not { } cursor)
        {
            return null;
        }

        // The track keeps each end's path up to date as points come in, so nothing is re-projected here.
        var end = track.Ends[endIndex];
        var (cursorAlong, cursorCross) = end.Project(cursor.Latitude, cursor.Longitude);
        return new RunwaySituation(
            end,
            end.AimingPointFeet(settings.AimingPointStandard, settings.AimingPointFixedFeet),
            end.TouchdownZoneEndFeet(settings.TouchdownZoneLengthFeet),
            end.RunwayStartFeet - settings.RunwayViewMarginBeforeFeet,
            end.RunwayEndFeet + settings.RunwayViewMarginAfterFeet,
            track.PathOf(endIndex),
            cursor,
            cursorAlong,
            cursorCross);
    }
}
