using System.Windows;
using System.Windows.Media;
using PhoneCam.Core.Vanish;

namespace PhoneCam.Studio;

/// <summary>Рисует найденные кисти и пути своих жестов поверх превью. В камеру рисунок не попадает.</summary>
public sealed class HandOverlay : FrameworkElement
{
    // Точки MediaPipe: пальцы и контур ладони.
    private static readonly int[][] Lines =
        [[0, 1, 2, 3, 4], [5, 6, 7, 8], [9, 10, 11, 12], [13, 14, 15, 16], [17, 18, 19, 20], [0, 5, 9, 13, 17, 0]];
    private static readonly Pen Known = MakePen("#8B6DFF"), Unknown = MakePen("#FFD166");

    private static readonly Pen Trail = MakePen("#3DDC84"), Recorded = MakePen("#D9FFFFFF", new DashStyle([2, 3], 0)), Arrow = MakePen("#D9FFFFFF");

    private IReadOnlyList<(Point[] Points, bool Known)> _hands = [];
    private IReadOnlyList<(Point[] Points, bool Recorded)> _paths = [];

    /// <summary>Точки в долях превью; Known — рука показывает одну из поз жестов, Recorded — записанный путь, а не след руки.</summary>
    public void Show(IReadOnlyList<(Point[] Points, bool Known)> hands, IReadOnlyList<(Point[] Points, bool Recorded)> paths)
    {
        if (hands.Count + paths.Count + _hands.Count + _paths.Count == 0) return;
        (_hands, _paths) = (hands, paths);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext context)
    {
        foreach (var (points, recorded) in _paths)
        {
            if (points.Length < 2) continue;
            var p = points.Select(q => new Point(q.X * ActualWidth, q.Y * ActualHeight)).ToArray();
            var line = new StreamGeometry();
            using (var g = line.Open())
            {
                g.BeginFigure(p[0], false, false);
                g.PolyLineTo(p[1..], true, true);
            }
            context.DrawGeometry(null, recorded ? Recorded : Trail, line);
            if (!recorded) continue;
            // Стрелка по последним точкам: куда жест заканчивается.
            var back = p[Math.Max(0, p.Length - 4)] - p[^1];
            if (back.Length < 1) continue;
            back *= 16 / back.Length;
            foreach (double angle in new[] { -30.0, 30 })
            {
                var turn = Matrix.Identity;
                turn.Rotate(angle);
                context.DrawLine(Arrow, p[^1], p[^1] + back * turn);
            }
        }
        foreach (var (points, known) in _hands)
        {
            Point At(int i) => new(points[i].X * ActualWidth, points[i].Y * ActualHeight);
            foreach (var line in Lines)
                for (int i = 1; i < line.Length; i++) context.DrawLine(known ? Known : Unknown, At(line[i - 1]), At(line[i]));
            for (int i = 0; i < points.Length; i++) context.DrawEllipse(Brushes.White, null, At(i), 3, 3);
        }
    }

    private static Pen MakePen(string color, DashStyle? dash = null)
    {
        var pen = new Pen(new SolidColorBrush((Color)ColorConverter.ConvertFromString(color)), 3)
        {
            StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round, DashStyle = dash ?? DashStyles.Solid,
        };
        pen.Freeze();
        return pen;
    }
}
