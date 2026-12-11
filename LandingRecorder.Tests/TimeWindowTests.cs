using LandingRecorder.Models;
using Xunit;

namespace LandingRecorder.Tests;

public class TimeWindowTests
{
    // Irregular spacing, as with a varying sim frame rate.
    private static readonly List<DataPoint> Points = new[] { 0.0, 0.016, 0.050, 0.066, 1.0, 1.5, 2.0 }
        .Select(time => new DataPoint(time, new Dictionary<string, double>()))
        .ToList();

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(0, 0)]
    [InlineData(0.01, 1)]
    [InlineData(0.050, 2)]
    [InlineData(1.9, 6)]
    [InlineData(2.5, 7)]   // past the end: Count
    public void FirstIndexAtOrAfter(double time, int expected)
    {
        Assert.Equal(expected, TimeWindow.FirstIndexAtOrAfter(Points, time));
    }

    [Theory]
    [InlineData(-5, 0)]
    [InlineData(0.007, 0)]  // nearer 0.0
    [InlineData(0.008, 0)]  // exactly between 0 and 0.016: the earlier one
    [InlineData(0.010, 1)]
    [InlineData(1.24, 4)]
    [InlineData(1.26, 5)]
    [InlineData(99, 6)]
    public void NearestIndex(double time, int expected)
    {
        Assert.Equal(expected, TimeWindow.NearestIndex(Points, time));
    }

    [Fact]
    public void NearestIndexWithoutPointsIsNull()
    {
        Assert.Null(TimeWindow.NearestIndex([], 1));
        Assert.Equal((0, 0), TimeWindow.VisibleRange([], 0, 30));
    }

    [Theory]
    [InlineData(0, 1)]       // no data yet: at least 1 s
    [InlineData(12.5, 12.5)] // shorter than the maximum: the whole data
    [InlineData(190, 30)]    // longer: the maximum
    public void WindowSeconds(double duration, double expected)
    {
        Assert.Equal(expected, TimeWindow.WindowSeconds(duration, 30));
    }

    [Fact]
    public void VisibleRangeIncludesOnePointBeyondEachEdge()
    {
        // Window 0.040..1.2 covers indexes 2..4; one more on each side: 1..5.
        Assert.Equal((1, 5), TimeWindow.VisibleRange(Points, 0.040, 1.16));
        // At the start and end there's nothing beyond the edge.
        Assert.Equal((0, 3), TimeWindow.VisibleRange(Points, 0, 0.05));
        Assert.Equal((4, 3), TimeWindow.VisibleRange(Points, 1.2, 5));
    }

    [Theory]
    [InlineData(0, 10, 0)]     // inside the first 85 %: unchanged
    [InlineData(0, 25.5, 0)]   // exactly at the trigger: unchanged
    [InlineData(0, 26, 21.5)]  // past it: paged so the cursor is 15 % in from the left
    [InlineData(30, 12, 7.5)]  // before the window (seek back): paged back
    public void PagesToKeepTheCursorVisible(double viewStart, double time, double expectedStart)
    {
        Assert.Equal(expectedStart, TimeWindow.PageToKeepVisible(viewStart, 30, time, 0.85, 0.15), 6);
    }

    [Fact]
    public void PagingAlongPlaybackKeepsEveryTimeVisible()
    {
        var start = 0.0;
        for (var time = 0.0; time < 600; time += 0.016)
        {
            start = Math.Max(0, TimeWindow.PageToKeepVisible(start, 30, time, 0.85, 0.15));
            Assert.InRange(time, start, start + 30);
        }
    }
}
