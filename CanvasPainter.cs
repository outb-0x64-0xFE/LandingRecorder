using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace LandingRecorder;

/// <summary>
/// The drawing primitives the graph and the runway view are rebuilt from on every redraw, onto one canvas. Brushes
/// are frozen and cached (by color and opacity), since a redraw would otherwise allocate a new brush per shape.
/// </summary>
internal sealed class CanvasPainter(Canvas canvas)
{
    private static readonly Dictionary<(Color Color, double Opacity), SolidColorBrush> BrushCache = [];
    private static readonly Dictionary<string, SolidColorBrush> HexBrushCache = [];
    private static readonly SolidColorBrush LabelBackground = Brush(Color.FromArgb(220, 11, 18, 32));

    public Canvas Canvas { get; } = canvas;

    public void Clear() => Canvas.Children.Clear();

    public void Add(UIElement element) => Canvas.Children.Add(element);

    /// <summary>A frozen brush of <paramref name="color"/> at <paramref name="opacity"/>, shared across redraws.</summary>
    public static SolidColorBrush Brush(Color color, double opacity = 1)
    {
        if (!BrushCache.TryGetValue((color, opacity), out var brush))
        {
            brush = new SolidColorBrush(color) { Opacity = opacity };
            brush.Freeze();
            BrushCache[(color, opacity)] = brush;
        }

        return brush;
    }

    /// <summary>The brush of a plot line's hex color; white for an unparsable one (hand-edited settings).</summary>
    public static SolidColorBrush HexBrush(string hexColor)
    {
        if (HexBrushCache.TryGetValue(hexColor, out var cached))
        {
            return cached;
        }

        var color = Colors.White;
        try
        {
            if (ColorConverter.ConvertFromString(hexColor) is Color parsed)
            {
                color = parsed;
            }
        }
        catch (FormatException)
        {
            // Settings validation normally prevents this; fall back to white for a hand-edited settings.json.
        }

        return HexBrushCache[hexColor] = Brush(color);
    }

    public void Line(double x1, double y1, double x2, double y2, Color color, double opacity, double thickness = 1) =>
        Add(new Line { X1 = x1, Y1 = y1, X2 = x2, Y2 = y2, Stroke = Brush(color, opacity), StrokeThickness = thickness, IsHitTestVisible = false });

    public void DashedLine(double x1, double y1, double x2, double y2, Brush brush) =>
        Add(new Line
        {
            X1 = x1,
            Y1 = y1,
            X2 = x2,
            Y2 = y2,
            Stroke = brush,
            StrokeThickness = 1.5,
            StrokeDashArray = [4, 3],
            IsHitTestVisible = false,
        });

    public void Text(double x, double y, string text, double fontSize) =>
        Add(new TextBlock { Text = text, FontSize = fontSize, Foreground = Brushes.White, Margin = new Thickness(x, y, 0, 0), IsHitTestVisible = false });

    public void ValueLabel(double x, double y, string text, Brush foreground) =>
        Add(new TextBlock { Text = text, FontSize = 12, Foreground = foreground, Background = LabelBackground, Margin = new Thickness(x, y, 0, 0), IsHitTestVisible = false });

    public void Rectangle(double x1, double y1, double x2, double y2, Color fill, Brush? stroke)
    {
        var rectangle = new Rectangle
        {
            Width = Math.Max(0, Math.Abs(x2 - x1)),
            Height = Math.Max(0, Math.Abs(y2 - y1)),
            Fill = Brush(fill),
            Stroke = stroke,
            StrokeThickness = stroke is null ? 0 : 1,
            IsHitTestVisible = false,
        };
        System.Windows.Controls.Canvas.SetLeft(rectangle, Math.Min(x1, x2));
        System.Windows.Controls.Canvas.SetTop(rectangle, Math.Min(y1, y2));
        Add(rectangle);
    }

    public void Arrow(double x1, double y1, double x2, double y2, Brush brush)
    {
        Add(new Line { X1 = x1, Y1 = y1, X2 = x2, Y2 = y2, Stroke = brush, StrokeThickness = 2, IsHitTestVisible = false });

        var angle = Math.Atan2(y2 - y1, x2 - x1);
        const double headLength = 7;
        const double headSpread = 0.45;
        Add(new Polygon
        {
            Points =
            [
                new Point(x2, y2),
                new Point(x2 - headLength * Math.Cos(angle - headSpread), y2 - headLength * Math.Sin(angle - headSpread)),
                new Point(x2 - headLength * Math.Cos(angle + headSpread), y2 - headLength * Math.Sin(angle + headSpread)),
            ],
            Fill = brush,
            IsHitTestVisible = false,
        });
    }
}
