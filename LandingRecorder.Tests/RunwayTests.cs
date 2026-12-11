using LandingRecorder.Models;
using Xunit;

namespace LandingRecorder.Tests;

public class RunwayTests
{
    private const double FeetPerDegreeLatitude = 6378137 / RunwayGeometry.MetersPerFoot * Math.PI / 180;

    // A north-south runway 18/36 centered at 47N 8E, 10000 ft long, 150 ft wide; 36 (primary, heading 0)
    // has a 500 ft displaced threshold.
    private static readonly RunwayInfo NorthSouth = new("TEST", "36", "18", 47, 8, 0, 10000, 150, PrimaryDisplacedThresholdFeet: 500);

    private static double LongitudeFeet(double feet) => feet / (FeetPerDegreeLatitude * Math.Cos(47 * Math.PI / 180));

    private static PositionSample Sample(double northFeet, double eastFeet, double heading = 0, double agl = 50) =>
        new(47 + northFeet / FeetPerDegreeLatitude, 8 + LongitudeFeet(eastFeet), heading, 200, 0, 0, 0, agl, false);

    [Fact]
    public void ProjectsIntoLandingFrameOfEachEnd()
    {
        var ends = NorthSouth.Ends.ToList();
        var primary = ends.Single(end => end.IsPrimary);
        var secondary = ends.Single(end => !end.IsPrimary);

        // Center of the runway, 100 ft east (right of the centerline flying north).
        var sample = Sample(0, 100);
        var (along, cross) = primary.Project(sample.Latitude, sample.Longitude);
        Assert.Equal(5000 - 500, along, 1);   // half the length, minus the displaced threshold
        Assert.Equal(100, cross, 1);

        (along, cross) = secondary.Project(sample.Latitude, sample.Longitude);
        Assert.Equal(5000, along, 1);
        Assert.Equal(-100, cross, 1);         // left when flying south
        Assert.Equal(180, secondary.HeadingTrue);
    }

    [Fact]
    public void RunwayExtentsAccountForDisplacedThreshold()
    {
        var primary = NorthSouth.Ends.Single(end => end.IsPrimary);
        Assert.Equal(-500, primary.RunwayStartFeet);
        Assert.Equal(9500, primary.RunwayEndFeet);
        Assert.Equal(3000, primary.TouchdownZoneEndFeet(3000));
        Assert.Equal(2000, (NorthSouth with { LengthFeet = 4500 }).Ends.First().TouchdownZoneEndFeet(3000)); // half of 4000 ft LDA
    }

    [Theory]
    [InlineData(2000, 150)]     // < 800 m
    [InlineData(3500, 250)]     // < 1200 m
    [InlineData(6000, 300)]     // < 2400 m
    [InlineData(9000, 400)]
    public void AutoAimingPointFollowsIcaoTable(double landingDistanceFeet, double expectedMeters)
    {
        var end = new RunwayInfo("TEST", "36", "18", 47, 8, 0, landingDistanceFeet, 150).Ends.First();
        Assert.Equal(expectedMeters / RunwayGeometry.MetersPerFoot, end.AimingPointFeet(AimingPointStandard.Auto, 0), 6);
        Assert.Equal(1000, end.AimingPointFeet(AimingPointStandard.Faa, 0));
        Assert.Equal(1234, end.AimingPointFeet(AimingPointStandard.Fixed, 1234));
    }

    [Fact]
    public void AssignsAlignedLowNearbyEndOnly()
    {
        var ends = NorthSouth.Ends.ToList();
        var primaryIndex = ends.FindIndex(end => end.IsPrimary);

        Assert.Equal(primaryIndex, RunwayGeometry.AssignEnd(ends, Sample(-6000, 20), null));             // short final, heading north
        Assert.Equal(1 - primaryIndex, RunwayGeometry.AssignEnd(ends, Sample(0, 0, heading: 180), null)); // landing southbound
        Assert.Null(RunwayGeometry.AssignEnd(ends, Sample(-6000, 20, agl: 3000), null));                 // too high
        Assert.Null(RunwayGeometry.AssignEnd(ends, Sample(0, 0, heading: 90), null));                    // crossing the runway
        Assert.Null(RunwayGeometry.AssignEnd(ends, Sample(0, 10000), null));                             // far to the side
        Assert.Null(RunwayGeometry.AssignEnd(ends, null, null));
    }

    [Fact]
    public void PrefersClosestCenterlineButKeepsPreviousWhileValid()
    {
        // Parallel runway 1000 ft east.
        var parallel = NorthSouth with { PrimaryDesignator = "36R", SecondaryDesignator = "18L", Longitude = 8 + LongitudeFeet(1000) };
        var ends = NorthSouth.Ends.Concat(parallel.Ends).ToList();
        var leftIndex = ends.FindIndex(end => end.IsPrimary && end.Runway == NorthSouth);
        var rightIndex = ends.FindIndex(end => end.IsPrimary && end.Runway == parallel);

        Assert.Equal(rightIndex, RunwayGeometry.AssignEnd(ends, Sample(-3000, 800), null));
        Assert.Equal(leftIndex, RunwayGeometry.AssignEnd(ends, Sample(-3000, 800), leftIndex)); // sticky
    }

    [Fact]
    public void TrackAddsNearbyRunwaysAndReassignsPoints()
    {
        var points = new List<DataPoint>
        {
            new(0, new Dictionary<string, double>(), Position: Sample(-3000, 0)),
            new(1, new Dictionary<string, double>()),
        };
        var track = new RunwayTrack();
        track.Reset([], points);
        Assert.Equal([null, null], track.Assignments);

        var far = NorthSouth with { AirportIcao = "FAR", Latitude = 48 };
        Assert.Equal([NorthSouth], track.AddNearbyRunways([NorthSouth, far], points[0].Position!, points));
        Assert.Equal([NorthSouth], track.Runways);
        Assert.NotNull(track.Assignments[0]);
        Assert.Null(track.Assignments[1]);
        Assert.Empty(track.AddNearbyRunways([NorthSouth], points[0].Position!, points));
    }

    [Fact]
    public void TrackKeepsEachEndsPathWithSegmentStarts()
    {
        // Approach, leave the runway's box (too high), come back: the second approach starts a new segment.
        var points = new List<DataPoint>
        {
            new(0, new Dictionary<string, double>(), Position: Sample(-3000, 0)),
            new(1, new Dictionary<string, double>(), Position: Sample(-2000, 10)),
            new(2, new Dictionary<string, double>(), Position: Sample(-1000, 0, agl: 5000)),
            new(3, new Dictionary<string, double>(), TouchdownSim: true, Position: Sample(500, -5)),
        };
        var track = new RunwayTrack();
        track.Reset([NorthSouth], points);

        var endIndex = track.Assignments[0]!.Value;
        var path = track.PathOf(endIndex);
        Assert.Equal(3, path.Count);
        Assert.Equal([true, false, true], path.Select(point => point.StartsSegment));
        Assert.True(path[2].Touchdown);
        Assert.Equal(track.Ends[endIndex].Project(points[3].Position!.Latitude, points[3].Position!.Longitude).Along, path[2].Along, 6);

        // Appending extends the path without rebuilding it.
        track.Append(new DataPoint(4, new Dictionary<string, double>(), Position: Sample(1500, 0)));
        Assert.Equal(4, track.PathOf(endIndex).Count);
        Assert.False(track.PathOf(endIndex)[3].StartsSegment);
    }

    [Theory]
    [InlineData(90, 20, 0, 20, 0)]       // straight from the right
    [InlineData(270, 20, 0, -20, 0)]     // from the left
    [InlineData(0, 15, 0, 0, 15)]        // on the nose
    [InlineData(180, 15, 0, 0, -15)]     // tailwind
    [InlineData(200, 10, 160, 6.4278761, 7.6604444)] // 40° from the right of runway 16
    public void WindComponentsRelativeToRunway(double windFrom, double speed, double runwayHeading, double expectedCross, double expectedHead)
    {
        var (cross, head) = RunwayGeometry.WindComponents(windFrom, speed, runwayHeading);
        Assert.Equal(expectedCross, cross, 6);
        Assert.Equal(expectedHead, head, 6);
    }

    [Fact]
    public void WindAndTrackHelpers()
    {
        var sample = new PositionSample(0, 0, 0, 0, 100, 0, 0, 0, true);
        Assert.Equal(90, sample.TrackTrue, 6);
        Assert.Equal(59.2483801, sample.GroundSpeedKnots, 6);
        Assert.Equal("16R", RunwayInfo.FormatDesignator(16, 2));
        Assert.Equal("04", RunwayInfo.FormatDesignator(4, 0));
        Assert.Equal(-10, RunwayGeometry.AngleDifference(355, 5));
    }
}
