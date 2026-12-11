namespace LandingRecorder.Models;

/// <summary>
/// Detects the two edges auto-capture and the touchdown marker react to, from one sample (sim frame) to the next:
/// SIM ON GROUND going false → true (touchdown), and the height AGL descending through a threshold (auto-start).
/// Without a previous sample — the first one after <see cref="Reset"/> — neither edge can fire, so the first frame
/// after a (re)connect is never compared with values from before it (e.g. in the air before a sim restart, on
/// the ground after it). <see cref="Reset"/> must be called whenever the sample stream is interrupted.
/// </summary>
public sealed class FlightEdgeDetector
{
    private double _previousHeightFeet = double.NaN;
    private bool? _previousOnGround;

    /// <summary>The result of one <see cref="Update"/>: whether each edge fired on this sample.</summary>
    public readonly record struct Edges(bool Touchdown, bool DescendedThroughThreshold);

    /// <summary>
    /// Feeds the next sample; <paramref name="thresholdFeet"/> is the auto-start height. The descent edge fires when
    /// the previous height was above it and this one is at or below it.
    /// </summary>
    public Edges Update(double heightFeet, bool onGround, double thresholdFeet)
    {
        var touchdown = _previousOnGround == false && onGround;
        var descended = !double.IsNaN(_previousHeightFeet) && _previousHeightFeet > thresholdFeet && heightFeet <= thresholdFeet;
        _previousHeightFeet = heightFeet;
        _previousOnGround = onGround;
        return new Edges(touchdown, descended);
    }

    /// <summary>Forgets the previous sample (connection lost or re-established).</summary>
    public void Reset()
    {
        _previousHeightFeet = double.NaN;
        _previousOnGround = null;
    }
}
