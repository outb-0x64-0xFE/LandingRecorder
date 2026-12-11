using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using LandingRecorder.Models;
using LandingRecorder.ViewModels;

namespace LandingRecorder;

/// <summary>
/// Draws the top-down runway view into a band of the graph canvas: the runway the cursor point is about, landing
/// direction left to right — runway outline, centerline, threshold, aiming point bars, touchdown zone end, the
/// aircraft's path over this runway end (dotted airborne, solid on the ground, yellow ✕ at touchdowns) and the
/// aircraft at the cursor with heading, ground track and wind arrows. The path's cross-track scale is exaggerated
/// (zoomable with the wheel); the aircraft and arrows are drawn at true angles relative to the runway, so crab and
/// drift look right.
/// </summary>
/// <param name="beginResize">Called when the panel's top edge is grabbed: mouse Y on the canvas, and the panel's height.</param>
internal sealed class RunwayViewRenderer(CanvasPainter painter, MainViewModel viewModel, Action<double, double> beginResize)
{
    // Lateral scale at zoom 1: the panel's half-height spans this many runway widths of cross-track distance.
    private const double RunwayViewHalfWidths = 1.5;
    // Aiming point bars as drawn: 150 ft long, between these fractions of the runway width from the centerline.
    private const double AimingBarLengthFeet = 150;
    private const double AimingBarInner = 0.12;
    private const double AimingBarOuter = 0.32;

    private static readonly Color PanelColor = Color.FromArgb(0xCC, 0x0B, 0x12, 0x20);
    private static readonly SolidColorBrush RunwayPathBrush = CanvasPainter.Brush(Color.FromRgb(0x4A, 0xD7, 0xFF));
    private static readonly SolidColorBrush TrackArrowBrush = CanvasPainter.Brush(Color.FromRgb(0x65, 0xDC, 0x91));
    private static readonly SolidColorBrush WindArrowBrush = CanvasPainter.Brush(Color.FromRgb(0xFF, 0xB3, 0x47));
    private static readonly SolidColorBrush AircraftOutlineBrush = CanvasPainter.Brush(Color.FromRgb(0x07, 0x11, 0x1F));
    private static readonly SolidColorBrush ExtendedCenterlineBrush = CanvasPainter.Brush(Color.FromArgb(0x50, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush CenterlineBrush = CanvasPainter.Brush(Color.FromArgb(0xB0, 0xFF, 0xFF, 0xFF));
    private static readonly DoubleCollection AirborneDashes = Freeze(new DoubleCollection { 2, 2 });
    private static readonly Geometry AircraftGeometry = Geometry.Parse(
        "M 12,0 L 8,-1.6 L 2,-1.6 L -2,-11 L -5,-11 L -3,-1.6 L -9,-1.6 L -11,-5 L -13,-5 L -12,0 L -13,5 L -11,5 L -9,1.6 L -3,1.6 L -5,11 L -2,11 L 2,1.6 L 8,1.6 Z");

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }

    /// <summary>Draws the view into <paramref name="area"/>, with the same side margins as the graph above it.</summary>
    public void Draw(Rect area, double sideMargin)
    {
        var background = new Rectangle
        {
            Width = area.Width,
            Height = area.Height,
            Fill = CanvasPainter.Brush(PanelColor),
            ToolTip = "Runway view: scroll to zoom across the runway, right-click to reset, drag the top edge to resize",
        };
        System.Windows.Controls.Canvas.SetLeft(background, area.Left);
        System.Windows.Controls.Canvas.SetTop(background, area.Top);
        background.MouseLeftButtonDown += (_, e) => e.Handled = true; // Its X axis is distance, not time: no scrubbing.
        background.MouseRightButtonDown += (_, e) =>
        {
            viewModel.ResetRunwayViewZoom();
            e.Handled = true;
        };
        background.MouseWheel += (_, e) =>
        {
            viewModel.ZoomRunwayView(e.Delta);
            e.Handled = true;
        };
        painter.Add(background);
        painter.Line(area.Left, area.Top, area.Right, area.Top, Colors.White, 0.3);

        const double labelBand = 18;
        const double textBand = 22;
        var left = area.Left + sideMargin;
        var right = area.Right - sideMargin;
        var top = area.Top + labelBand;
        var bottom = area.Bottom - textBand;
        var textY = area.Bottom - textBand + 3;

        var situation = viewModel.GetRunwaySituation();
        if (situation is null || right - left < 50 || bottom - top < 20)
        {
            painter.Text(left, area.Top + area.Height / 2 - 18, "No runway near the cursor", 13);
            if (viewModel.GetCursorPosition() is { } position)
            {
                painter.Text(left, textY, FormatMotion(position, null), 12);
            }

            AddResizeGrip(area);
            return;
        }

        var end = situation.End;
        var widthFeet = Math.Max(end.Runway.WidthFeet, 30);
        var halfRangeFeet = widthFeet * RunwayViewHalfWidths / viewModel.RunwayLateralZoom;
        var centerY = (top + bottom) / 2;
        var halfHeight = (bottom - top) / 2;
        double X(double along) => left + (along - situation.ViewStartFeet) / (situation.ViewEndFeet - situation.ViewStartFeet) * (right - left);
        double Y(double cross) => centerY + Math.Clamp(cross / halfRangeFeet, -1, 1) * halfHeight;

        // Runway surface, with the displaced (non-landing) part darker.
        var runwayLeft = X(end.RunwayStartFeet);
        var runwayRight = X(end.RunwayEndFeet);
        var runwayTop = Y(-widthFeet / 2);
        var runwayBottom = Y(widthFeet / 2);
        painter.Rectangle(runwayLeft, runwayTop, runwayRight, runwayBottom, Color.FromRgb(0x2A, 0x33, 0x44), Brushes.White);
        if (end.RunwayStartFeet < 0)
        {
            painter.Rectangle(runwayLeft, runwayTop, X(0), runwayBottom, Color.FromRgb(0x1A, 0x20, 0x2C), null);
        }

        // Extended centerline before the runway, then the painted centerline.
        painter.DashedLine(X(situation.ViewStartFeet), centerY, runwayLeft, centerY, ExtendedCenterlineBrush);
        painter.DashedLine(X(0), centerY, runwayRight, centerY, CenterlineBrush);

        // Threshold, aiming point bars, touchdown zone end.
        painter.Add(new Line { X1 = X(0), Y1 = runwayTop, X2 = X(0), Y2 = runwayBottom, Stroke = Brushes.White, StrokeThickness = 3, IsHitTestVisible = false });
        var barLeft = X(situation.AimingPointFeet);
        var barRight = Math.Max(X(situation.AimingPointFeet + AimingBarLengthFeet), barLeft + 3);
        painter.Rectangle(barLeft, Y(-widthFeet * AimingBarOuter), barRight, Y(-widthFeet * AimingBarInner), Colors.White, null);
        painter.Rectangle(barLeft, Y(widthFeet * AimingBarInner), barRight, Y(widthFeet * AimingBarOuter), Colors.White, null);
        painter.DashedLine(X(situation.TouchdownZoneEndFeet), runwayTop, X(situation.TouchdownZoneEndFeet), runwayBottom, Brushes.White);

        var labelY = area.Top + 2;
        painter.Text(X(0) + 3, labelY, $"THR {end.Designator}", 11);
        painter.Text(barLeft + 3, labelY, "AIM", 11);
        painter.Text(X(situation.TouchdownZoneEndFeet) + 3, labelY, "TDZ", 11);
        painter.Text(runwayRight - 26, labelY, "END", 11);
        painter.Text(area.Left + 6, labelY, end.Runway.AirportIcao, 11);

        DrawPath(situation, X, Y, left, right);

        // Aircraft at the cursor: a vertical guide, the glyph and its arrows, all at true angles.
        var cursor = situation.Cursor;
        var cursorX = Math.Clamp(X(situation.CursorAlong), left, right);
        var cursorY = Y(situation.CursorCross);
        painter.Line(cursorX, top, cursorX, bottom, Colors.White, 0.5);

        if (cursor.WindSpeedKnots >= 0.5)
        {
            // Pointing the way the wind blows, ending just short of the aircraft.
            var windAngle = RunwayGeometry.AngleDifference(cursor.WindDirectionTrue + 180, end.HeadingTrue);
            var length = 12 + 36 * Math.Min(1, cursor.WindSpeedKnots / 30);
            var (dx, dy) = Direction(windAngle);
            painter.Arrow(cursorX - dx * (length + 14), cursorY - dy * (length + 14), cursorX - dx * 14, cursorY - dy * 14, WindArrowBrush);
        }

        ArrowFrom(cursorX, cursorY, RunwayGeometry.AngleDifference(cursor.HeadingTrue, end.HeadingTrue), 42, Brushes.White);
        if (cursor.GroundSpeedKnots >= 2)
        {
            ArrowFrom(cursorX, cursorY, RunwayGeometry.AngleDifference(cursor.TrackTrue, end.HeadingTrue), 16 + 44 * Math.Min(1, cursor.GroundSpeedKnots / 160), TrackArrowBrush);
        }

        painter.Add(new Path
        {
            Data = AircraftGeometry,
            Fill = Brushes.White,
            Stroke = AircraftOutlineBrush,
            StrokeThickness = 1,
            RenderTransform = new TransformGroup
            {
                Children =
                {
                    new RotateTransform(RunwayGeometry.AngleDifference(cursor.HeadingTrue, end.HeadingTrue)),
                    new TranslateTransform(cursorX, cursorY),
                },
            },
            IsHitTestVisible = false,
        });

        var fromAim = situation.CursorAlong - situation.AimingPointFeet;
        var edgeMarker = situation.CursorAlong < situation.ViewStartFeet ? "◀ " : situation.CursorAlong > situation.ViewEndFeet ? "▶ " : "";
        painter.ValueLabel(Math.Min(cursorX + 8, right - 90), top, $"{edgeMarker}{fromAim:+0;-0;0} ft AIM", Brushes.White);

        painter.Text(left, textY, $"{end.Name}  ·  {fromAim:+0;-0;0} ft from AIM  ·  {FormatCross(situation.CursorCross)}  ·  {FormatMotion(cursor, end)}", 12);
        AddResizeGrip(area);
    }

    /// <summary>The aircraft's path over the runway end: dotted airborne, solid on the ground, ✕ at touchdowns.</summary>
    private void DrawPath(RunwaySituation situation, Func<double, double> x, Func<double, double> y, double left, double right)
    {
        PointCollection? segment = null;
        var segmentOnGround = false;

        void Flush()
        {
            if (segment is { Count: > 1 })
            {
                segment.Freeze();
                painter.Add(new Polyline
                {
                    Points = segment,
                    Stroke = RunwayPathBrush,
                    StrokeThickness = segmentOnGround ? 2 : 1.5,
                    StrokeDashArray = segmentOnGround ? null : AirborneDashes,
                    IsHitTestVisible = false,
                });
            }

            segment = null;
        }

        foreach (var point in situation.Path)
        {
            var px = x(point.Along);
            if (px < left || px > right)
            {
                Flush();
                continue;
            }

            var screenPoint = new Point(px, y(point.Cross));
            if (segment is null || point.StartsSegment || point.OnGround != segmentOnGround)
            {
                // Keep the style change continuous: the new segment starts where the previous one ended.
                var previousEnd = segment is { Count: > 0 } && !point.StartsSegment ? segment[^1] : (Point?)null;
                Flush();
                segment = [];
                segmentOnGround = point.OnGround;
                if (previousEnd is Point joint)
                {
                    segment.Add(joint);
                }
            }

            segment.Add(screenPoint);
        }

        Flush();

        if (viewModel.TouchdownVisible)
        {
            foreach (var point in situation.Path.Where(point => point.Touchdown))
            {
                var px = x(point.Along);
                var py = y(point.Cross);
                if (px >= left && px <= right)
                {
                    painter.Line(px - 5, py - 5, px + 5, py + 5, Colors.Yellow, 1, thickness: 2);
                    painter.Line(px - 5, py + 5, px + 5, py - 5, Colors.Yellow, 1, thickness: 2);
                }
            }
        }
    }

    /// <summary>A thin strip over the panel's top edge: drag it to resize the panel (and with it the graph).</summary>
    private void AddResizeGrip(Rect area)
    {
        var grip = new Rectangle { Width = area.Width, Height = 8, Fill = Brushes.Transparent, Cursor = Cursors.SizeNS };
        System.Windows.Controls.Canvas.SetLeft(grip, area.Left);
        System.Windows.Controls.Canvas.SetTop(grip, area.Top - 4);
        grip.MouseLeftButtonDown += (_, e) =>
        {
            beginResize(e.GetPosition(painter.Canvas).Y, area.Height);
            e.Handled = true;
        };
        painter.Add(grip);
    }

    private static string FormatCross(double cross) =>
        Math.Abs(cross) < 0.5 ? "on centerline" : $"{(cross > 0 ? "R" : "L")} {Math.Abs(cross):0} ft";

    /// <summary>Heading, track, ground speed, AGL and wind; with a runway, the wind's cross/head components too.</summary>
    private static string FormatMotion(PositionSample sample, RunwayEnd? end)
    {
        var text = $"HDG {sample.HeadingTrue:000}°T  ·  TRK {sample.TrackTrue:000}°T  ·  GS {sample.GroundSpeedKnots:0} kt  ·  AGL {sample.HeightAglFeet:0} ft  ·  Wind {sample.WindDirectionTrue:000}°T/{sample.WindSpeedKnots:0} kt";
        if (end is null || sample.WindSpeedKnots < 0.5)
        {
            return text;
        }

        var (crosswind, headwind) = RunwayGeometry.WindComponents(sample.WindDirectionTrue, sample.WindSpeedKnots, end.HeadingTrue);
        return $"{text} (XW {Math.Abs(crosswind):0} {(crosswind >= 0 ? "R" : "L")}, {(headwind >= 0 ? "HW" : "TW")} {Math.Abs(headwind):0})";
    }

    /// <summary>Screen direction of an angle relative to the runway (0 = landing direction = right; positive = clockwise).</summary>
    private static (double Dx, double Dy) Direction(double relativeDegrees)
    {
        var radians = relativeDegrees * Math.PI / 180;
        return (Math.Cos(radians), Math.Sin(radians));
    }

    private void ArrowFrom(double x, double y, double relativeDegrees, double length, Brush brush)
    {
        var (dx, dy) = Direction(relativeDegrees);
        painter.Arrow(x, y, x + dx * length, y + dy * length, brush);
    }
}
