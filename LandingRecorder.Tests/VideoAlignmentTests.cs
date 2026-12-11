using LandingRecorder.Models;
using Xunit;

namespace LandingRecorder.Tests;

public class VideoAlignmentTests
{
    private static readonly List<DataPoint> Points = Enumerable.Range(0, 100)
        .Select(index => new DataPoint(index * 0.02, new Dictionary<string, double> { ["G FORCE"] = index }))
        .ToList();

    [Fact]
    public void ShiftsTimesAndDropsPointsBeforeTheFirstVideoFrame()
    {
        var aligned = VideoAlignment.Align(Points, 0.05)!;

        // 0.00, 0.02, 0.04 are before the first frame at 0.05.
        Assert.Equal(97, aligned.Count);
        Assert.Equal(3, aligned[0].Values["G FORCE"]);
        Assert.Equal(0.01, aligned[0].TimeSeconds, 9);
        Assert.Equal(Points[^1].TimeSeconds - 0.05, aligned[^1].TimeSeconds, 9);
    }

    [Fact]
    public void ToleratesAVideoFrameMarginallyBeforeTheData()
    {
        var aligned = VideoAlignment.Align(Points, -0.004)!;
        Assert.Equal(100, aligned.Count);
        Assert.Equal(0.004, aligned[0].TimeSeconds, 9);
    }

    [Theory]
    [InlineData(-3)]                       // video "before" the data by seconds: a wrong clock
    [InlineData(VideoAlignment.MaxOffsetSeconds + 0.1)]
    [InlineData(3600)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void RefusesAnImplausibleOffset(double offset)
    {
        Assert.Null(VideoAlignment.Align(Points, offset));
    }

    [Fact]
    public void NeverDropsEveryPoint()
    {
        // A plausible offset, but the whole (short) recording lies before it.
        var shortRecording = Points.Take(5).ToList(); // 0.00 .. 0.08 s
        Assert.Null(VideoAlignment.Align(shortRecording, 1.0));
        Assert.Empty(VideoAlignment.Align([], 0.05)!);
    }
}
