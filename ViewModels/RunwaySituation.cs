using LandingRecorder.Models;

namespace LandingRecorder.ViewModels;

/// <summary>One recorded position in a runway end's frame (feet past the landing threshold / right of centerline).</summary>
/// <param name="StartsSegment">True where the path restarts after leaving this runway (e.g. a second approach after a go-around).</param>
public readonly record struct RunwayPathPoint(double Along, double Cross, bool OnGround, bool Touchdown, bool StartsSegment);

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

        var end = track.Ends[endIndex];
        var path = new List<RunwayPathPoint>();
        var previousIndex = -2;
        for (var i = 0; i < points.Count && i < track.Assignments.Count; i++)
        {
            if (track.Assignments[i] != endIndex || points[i].Position is not { } sample)
            {
                continue;
            }

            var (along, cross) = end.Project(sample.Latitude, sample.Longitude);
            path.Add(new RunwayPathPoint(along, cross, sample.OnGround, points[i].TouchdownSim, StartsSegment: i != previousIndex + 1));
            previousIndex = i;
        }

        var (cursorAlong, cursorCross) = end.Project(cursor.Latitude, cursor.Longitude);
        return new RunwaySituation(
            end,
            end.AimingPointFeet(settings.AimingPointStandard, settings.AimingPointFixedFeet),
            end.TouchdownZoneEndFeet(settings.TouchdownZoneLengthFeet),
            end.RunwayStartFeet - settings.RunwayViewMarginBeforeFeet,
            end.RunwayEndFeet + settings.RunwayViewMarginAfterFeet,
            path,
            cursor,
            cursorAlong,
            cursorCross);
    }
}
