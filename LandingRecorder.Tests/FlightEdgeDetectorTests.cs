using LandingRecorder.Models;
using Xunit;

namespace LandingRecorder.Tests;

public class FlightEdgeDetectorTests
{
    private const double StartHeight = 100;

    [Fact]
    public void TouchdownFiresOnlyOnTheFrameTheAircraftLands()
    {
        var detector = new FlightEdgeDetector();
        Assert.False(detector.Update(20, onGround: false, StartHeight).Touchdown);
        Assert.False(detector.Update(5, onGround: false, StartHeight).Touchdown);
        Assert.True(detector.Update(0, onGround: true, StartHeight).Touchdown);
        Assert.False(detector.Update(0, onGround: true, StartHeight).Touchdown);   // still on the ground
        Assert.False(detector.Update(3, onGround: false, StartHeight).Touchdown);  // bounce...
        Assert.True(detector.Update(0, onGround: true, StartHeight).Touchdown);    // ...and second touchdown
    }

    [Fact]
    public void DescentEdgeFiresOnlyWhenCrossingTheThresholdDownwards()
    {
        var detector = new FlightEdgeDetector();
        Assert.False(detector.Update(150, false, StartHeight).DescendedThroughThreshold);
        Assert.False(detector.Update(120, false, StartHeight).DescendedThroughThreshold);
        Assert.True(detector.Update(100, false, StartHeight).DescendedThroughThreshold); // at the threshold counts
        Assert.False(detector.Update(80, false, StartHeight).DescendedThroughThreshold); // already below
        Assert.False(detector.Update(130, false, StartHeight).DescendedThroughThreshold); // climbing (go-around)
        Assert.True(detector.Update(90, false, StartHeight).DescendedThroughThreshold);   // second approach
    }

    [Fact]
    public void TheFirstSampleCanNeverFireAnEdge()
    {
        var detector = new FlightEdgeDetector();
        var edges = detector.Update(0, onGround: true, StartHeight);
        Assert.False(edges.Touchdown);
        Assert.False(edges.DescendedThroughThreshold);
    }

    [Fact]
    public void AReconnectIsNotComparedWithTheSamplesBeforeIt()
    {
        // In the air before the disconnect; the sim restarts with the aircraft on the ground / below the start height.
        var detector = new FlightEdgeDetector();
        detector.Update(150, onGround: false, StartHeight);
        detector.Reset();

        var edges = detector.Update(0, onGround: true, StartHeight);

        Assert.False(edges.Touchdown);
        Assert.False(edges.DescendedThroughThreshold);
    }

    [Fact]
    public void WithoutAResetTheStaleSampleWouldFire()
    {
        // Documents why the reset matters: this is exactly the false touchdown / auto-start it prevents.
        var detector = new FlightEdgeDetector();
        detector.Update(150, onGround: false, StartHeight);

        var edges = detector.Update(0, onGround: true, StartHeight);

        Assert.True(edges.Touchdown);
        Assert.True(edges.DescendedThroughThreshold);
    }
}
