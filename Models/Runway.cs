using System.Text.Json.Serialization;

namespace LandingRecorder.Models;

/// <summary>Where the aiming point markings ("captain bars") are assumed to start, measured from the landing threshold.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AimingPointStandard>))]
public enum AimingPointStandard
{
    /// <summary>ICAO Annex 14, by landing distance available: &lt;800 m → 150 m, &lt;1200 m → 250 m, &lt;2400 m → 300 m, else 400 m.</summary>
    Auto,

    /// <summary>FAA: 1000 ft from the threshold.</summary>
    Faa,

    /// <summary>A fixed distance from settings (<see cref="AppSettings.AimingPointFixedFeet"/>).</summary>
    Fixed,
}

/// <summary>
/// Per-point aircraft position/motion recorded for the runway view, independent of the plot-line settings.
/// Latitude/longitude are the aircraft's reference point. Velocities are ground-relative (VELOCITY WORLD Z/X);
/// the wind direction is where it blows from, in degrees true.
/// </summary>
public sealed record PositionSample(
    double Latitude,
    double Longitude,
    double HeadingTrue,
    double VelocityNorthFps,
    double VelocityEastFps,
    double WindDirectionTrue,
    double WindSpeedKnots,
    double HeightAglFeet,
    bool OnGround)
{
    public const double KnotsPerFps = 0.592483801;

    [JsonIgnore]
    public double GroundSpeedKnots => Math.Sqrt(VelocityNorthFps * VelocityNorthFps + VelocityEastFps * VelocityEastFps) * KnotsPerFps;

    /// <summary>Ground track in degrees true (0..360); meaningless when nearly stationary.</summary>
    [JsonIgnore]
    public double TrackTrue => RunwayGeometry.NormalizeDegrees(Math.Atan2(VelocityEastFps, VelocityNorthFps) * 180 / Math.PI);
}

/// <summary>
/// Raw geometry of one runway, as read from the sim's facility database and saved in the recording header.
/// The primary end is landed on flying <see cref="HeadingTrue"/>; the secondary on the reciprocal.
/// <see cref="LengthFeet"/> includes displaced thresholds (but not blast pads/overruns).
/// </summary>
public sealed record RunwayInfo(
    string AirportIcao,
    string PrimaryDesignator,
    string SecondaryDesignator,
    double Latitude,
    double Longitude,
    double HeadingTrue,
    double LengthFeet,
    double WidthFeet,
    double PrimaryDisplacedThresholdFeet = 0,
    double SecondaryDisplacedThresholdFeet = 0)
{
    /// <summary>Both landing directions of this runway.</summary>
    [JsonIgnore]
    public IEnumerable<RunwayEnd> Ends => [new RunwayEnd(this, IsPrimary: true), new RunwayEnd(this, IsPrimary: false)];

    /// <summary>Formats SimConnect's runway number/designator fields, e.g. (16, 2) → "16R".</summary>
    public static string FormatDesignator(int number, int designator)
    {
        var name = number switch
        {
            >= 1 and <= 36 => number.ToString("00"),
            37 => "N",
            38 => "NE",
            39 => "E",
            40 => "SE",
            41 => "S",
            42 => "SW",
            43 => "W",
            44 => "NW",
            _ => number.ToString(),
        };
        var suffix = designator switch
        {
            1 => "L",
            2 => "R",
            3 => "C",
            4 => "W",
            5 => "A",
            6 => "B",
            _ => "",
        };
        return name + suffix;
    }
}

/// <summary>
/// One landing direction of a runway, with a local frame: <c>along</c> is the distance (ft) past the landing
/// threshold in the landing direction, <c>cross</c> the distance (ft) right of the centerline.
/// </summary>
public sealed record RunwayEnd(RunwayInfo Runway, bool IsPrimary)
{
    public string Designator => IsPrimary ? Runway.PrimaryDesignator : Runway.SecondaryDesignator;

    public string Name => $"{Runway.AirportIcao} {Designator}";

    public double HeadingTrue => IsPrimary ? Runway.HeadingTrue : RunwayGeometry.NormalizeDegrees(Runway.HeadingTrue + 180);

    public double DisplacedThresholdFeet => IsPrimary ? Runway.PrimaryDisplacedThresholdFeet : Runway.SecondaryDisplacedThresholdFeet;

    /// <summary>Along-distance of the physical start of the pavement (negative when the threshold is displaced).</summary>
    public double RunwayStartFeet => -DisplacedThresholdFeet;

    /// <summary>Along-distance of the far end of the runway: the landing distance available.</summary>
    public double RunwayEndFeet => Runway.LengthFeet - DisplacedThresholdFeet;

    public (double Along, double Cross) Project(double latitude, double longitude)
    {
        var (north, east) = RunwayGeometry.OffsetFeet(Runway.Latitude, Runway.Longitude, latitude, longitude);
        var heading = HeadingTrue * Math.PI / 180;
        var alongFromCenter = north * Math.Cos(heading) + east * Math.Sin(heading);
        var cross = -north * Math.Sin(heading) + east * Math.Cos(heading);
        return (alongFromCenter + Runway.LengthFeet / 2 - DisplacedThresholdFeet, cross);
    }

    /// <summary>Along-distance of the start of the aiming point markings.</summary>
    public double AimingPointFeet(AimingPointStandard standard, double fixedFeet)
    {
        switch (standard)
        {
            case AimingPointStandard.Faa:
                return 1000;
            case AimingPointStandard.Fixed:
                return fixedFeet;
            default:
                var landingDistanceMeters = RunwayEndFeet * RunwayGeometry.MetersPerFoot;
                var meters = landingDistanceMeters < 800 ? 150 : landingDistanceMeters < 1200 ? 250 : landingDistanceMeters < 2400 ? 300 : 400;
                return meters / RunwayGeometry.MetersPerFoot;
        }
    }

    /// <summary>Along-distance of the end of the touchdown zone: the configured length, at most half the landing distance.</summary>
    public double TouchdownZoneEndFeet(double lengthFeet) => Math.Min(lengthFeet, RunwayEndFeet / 2);
}

/// <summary>Pure geometry helpers and the per-point "which runway is this point about" assignment.</summary>
public static class RunwayGeometry
{
    public const double MetersPerFoot = 0.3048;
    public const double FeetPerNauticalMile = 6076.12;
    private const double EarthRadiusFeet = 6378137 / MetersPerFoot;

    // A point is "about" a runway end only when it's low, roughly lined up and inside a box around it.
    public const double RelevantMaxHeightAglFeet = 1500;
    public const double RelevantMaxHeadingDifference = 45;
    public const double RelevantMaxCrossFeet = 0.5 * FeetPerNauticalMile;
    public const double RelevantMaxBeforeThresholdFeet = 5 * FeetPerNauticalMile;
    public const double RelevantMaxPastEndFeet = 2000;

    public static double NormalizeDegrees(double degrees)
    {
        var result = degrees % 360;
        return result < 0 ? result + 360 : result;
    }

    /// <summary>Signed difference a - b in degrees, in -180..180.</summary>
    public static double AngleDifference(double a, double b)
    {
        var difference = NormalizeDegrees(a - b);
        return difference > 180 ? difference - 360 : difference;
    }

    /// <summary>North/east offset in feet of a point from an origin (flat-earth; sub-foot error over a few km).</summary>
    public static (double North, double East) OffsetFeet(double originLatitude, double originLongitude, double latitude, double longitude)
    {
        var north = (latitude - originLatitude) * Math.PI / 180 * EarthRadiusFeet;
        var east = AngleDifference(longitude, originLongitude) * Math.PI / 180 * EarthRadiusFeet * Math.Cos(originLatitude * Math.PI / 180);
        return (north, east);
    }

    /// <summary>
    /// Splits a wind (blowing from <paramref name="windFromTrue"/>) into its components relative to a runway heading:
    /// crosswind positive from the right, headwind positive on the nose (negative = tailwind).
    /// </summary>
    public static (double Crosswind, double Headwind) WindComponents(double windFromTrue, double windSpeed, double runwayHeadingTrue)
    {
        var relative = AngleDifference(windFromTrue, runwayHeadingTrue) * Math.PI / 180;
        return (windSpeed * Math.Sin(relative), windSpeed * Math.Cos(relative));
    }

    public static double DistanceFeet(double latitude1, double longitude1, double latitude2, double longitude2)
    {
        var (north, east) = OffsetFeet(latitude1, longitude1, latitude2, longitude2);
        return Math.Sqrt(north * north + east * east);
    }

    /// <summary>
    /// Whether a sample is about this runway end; returns its |cross| (lower = better match) or null.
    /// </summary>
    public static double? Relevance(RunwayEnd end, PositionSample sample)
    {
        if (sample.HeightAglFeet > RelevantMaxHeightAglFeet
            || Math.Abs(AngleDifference(sample.HeadingTrue, end.HeadingTrue)) > RelevantMaxHeadingDifference)
        {
            return null;
        }

        var (along, cross) = end.Project(sample.Latitude, sample.Longitude);
        if (Math.Abs(cross) > RelevantMaxCrossFeet
            || along < end.RunwayStartFeet - RelevantMaxBeforeThresholdFeet
            || along > end.RunwayEndFeet + RelevantMaxPastEndFeet)
        {
            return null;
        }

        return Math.Abs(cross);
    }

    /// <summary>
    /// Picks the runway end a sample is about: the previous one while it still qualifies (so the view doesn't
    /// flicker between parallel runways), otherwise the qualifying end closest to its centerline.
    /// </summary>
    public static int? AssignEnd(IReadOnlyList<RunwayEnd> ends, PositionSample? sample, int? previous)
    {
        if (sample is null)
        {
            return null;
        }

        if (previous is int keep && keep < ends.Count && Relevance(ends[keep], sample) is not null)
        {
            return keep;
        }

        int? best = null;
        var bestCross = double.MaxValue;
        for (var i = 0; i < ends.Count; i++)
        {
            if (Relevance(ends[i], sample) is double cross && cross < bestCross)
            {
                best = i;
                bestCross = cross;
            }
        }

        return best;
    }
}

/// <summary>One recorded position in a runway end's frame (feet past the landing threshold / right of centerline).</summary>
/// <param name="StartsSegment">True where the path restarts after leaving this runway (e.g. a second approach after a go-around).</param>
public readonly record struct RunwayPathPoint(double Along, double Cross, bool OnGround, bool Touchdown, bool StartsSegment);

/// <summary>
/// The runways relevant to the displayed data and, parallel to the points, the runway end each point is about,
/// plus each end's path (its points projected into its frame). Maintained incrementally while recording
/// (<see cref="Append"/>), rebuilt when the runway set changes — so drawing a path never re-projects every point,
/// however long the recording is.
/// </summary>
public sealed class RunwayTrack
{
    // Runways whose center is this close to any recorded position are kept with the recording.
    public const double NearbyRunwayDistanceFeet = 20_000 / RunwayGeometry.MetersPerFoot;

    private readonly List<RunwayInfo> _runways = [];
    private readonly List<RunwayEnd> _ends = [];
    private readonly List<int?> _assignments = [];
    private readonly List<List<RunwayPathPoint>> _paths = [];
    // Per end: index of the last point assigned to it, to tell where its path restarts.
    private readonly List<int> _lastIndexByEnd = [];

    public IReadOnlyList<RunwayInfo> Runways => _runways;

    public IReadOnlyList<RunwayEnd> Ends => _ends;

    /// <summary>Index into <see cref="Ends"/> for each point, or null when the point isn't about any runway.</summary>
    public IReadOnlyList<int?> Assignments => _assignments;

    /// <summary>The points about end <paramref name="endIndex"/>, in its frame, in recording order.</summary>
    public IReadOnlyList<RunwayPathPoint> PathOf(int endIndex) => _paths[endIndex];

    public void Clear() => Reset([], []);

    /// <summary>Replaces the runway set and reassigns every point.</summary>
    public void Reset(IEnumerable<RunwayInfo> runways, IReadOnlyList<DataPoint> points)
    {
        var distinct = runways.Distinct().ToList();
        _runways.Clear();
        _runways.AddRange(distinct);
        _ends.Clear();
        _ends.AddRange(_runways.SelectMany(runway => runway.Ends));
        _assignments.Clear();
        _paths.Clear();
        _lastIndexByEnd.Clear();
        foreach (var _ in _ends)
        {
            _paths.Add([]);
            _lastIndexByEnd.Add(-2);
        }

        foreach (var point in points)
        {
            Append(point);
        }
    }

    /// <summary>
    /// Adds those of <paramref name="candidates"/> near <paramref name="sample"/> (reassigning every point if any
    /// was new); returns the added runways (empty if none).
    /// </summary>
    public IReadOnlyList<RunwayInfo> AddNearbyRunways(IEnumerable<RunwayInfo> candidates, PositionSample sample, IReadOnlyList<DataPoint> points)
    {
        var added = candidates
            .Where(runway => !_runways.Contains(runway)
                && RunwayGeometry.DistanceFeet(runway.Latitude, runway.Longitude, sample.Latitude, sample.Longitude) <= NearbyRunwayDistanceFeet)
            .Distinct()
            .ToList();
        if (added.Count > 0)
        {
            Reset([.. _runways, .. added], points);
        }

        return added;
    }

    public void Append(DataPoint point)
    {
        var index = _assignments.Count;
        var previous = index > 0 ? _assignments[^1] : null;
        var end = RunwayGeometry.AssignEnd(_ends, point.Position, previous);
        _assignments.Add(end);
        if (end is int endIndex && point.Position is { } sample)
        {
            var (along, cross) = _ends[endIndex].Project(sample.Latitude, sample.Longitude);
            _paths[endIndex].Add(new RunwayPathPoint(along, cross, sample.OnGround, point.TouchdownSim, StartsSegment: index != _lastIndexByEnd[endIndex] + 1));
            _lastIndexByEnd[endIndex] = index;
        }
    }
}
