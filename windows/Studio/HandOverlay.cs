using System.Windows;
using System.Windows.Media;
using PhoneCam.Core.Vanish;

namespace PhoneCam.Studio;

/// <summary>Рисует найденные кисти поверх превью. В камеру рисунок не попадает.</summary>
public sealed class HandOverlay : FrameworkElement
{
    // Точки MediaPipe: пальцы и контур ладони.
    private static readonly int[][] Lines =
        [[0, 1, 2, 3, 4], [5, 6, 7, 8], [9, 10, 11, 12], [13, 14, 15, 16], [17, 18, 19, 20], [0, 5, 9, 13, 17, 0]];
    private static readonly Pen Known = MakePen("#8B6DFF"), Unknown = MakePen("#FFD166");

    private IReadOnlyList<(Point[] Points, bool Known)> _hands = [];

    /// <summary>Точки в долях превью; Known — рука показывает одну из поз жестов.</summary>
    public void Show(IReadOnlyList<(Point[] Points, bool Known)> hands)
    {
        if (hands.Count == 0 && _hands.Count == 0) return;
        _hands = hands;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext context)
    {
        foreach (var (points, known) in _hands)
        {
            Point At(int i) => new(points[i].X * ActualWidth, points[i].Y * ActualHeight);
            foreach (var line in Lines)
                for (int i = 1; i < line.Length; i++) context.DrawLine(known ? Known : Unknown, At(line[i - 1]), At(line[i]));
            for (int i = 0; i < points.Length; i++) context.DrawEllipse(Brushes.White, null, At(i), 3, 3);
        }
    }

    private static Pen MakePen(string color)
    {
        var pen = new Pen(new SolidColorBrush((Color)ColorConverter.ConvertFromString(color)), 3)
        {
            StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round,
        };
        pen.Freeze();
        return pen;
    }
}
