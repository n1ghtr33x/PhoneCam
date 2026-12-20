using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;
using PhoneCam.Core.Video;

namespace PhoneCam.Core.Vanish;

public interface IHandTracker : IDisposable
{
    IReadOnlyList<Hand> Track(in NativeFrame frame);
}

/// <summary>
/// Две модели MediaPipe: поиск ладони во всём кадре и точки кисти в повёрнутом квадрате вокруг неё.
/// Пока кисть видна, квадрат берётся из прошлых точек, и поиск почти не нужен.
/// </summary>
public sealed class HandTracker : IHandTracker
{
    private const int PalmSize = 192, HandSize = 224, MaxHands = 2, SearchEvery = 6;
    // Как в vanish-cam: с порогом 0,5 теряется быстрая и смазанная рука, например во время щелчка.
    private const float PalmThreshold = 0.3f, HandThreshold = 0.3f;
    /// <summary>Точки кисти, которые соответствуют семи точкам ладони.</summary>
    private static readonly int[] PalmPoints = [0, 5, 9, 13, 17, 1, 2];
    private static readonly Vector2[] Anchors = BuildAnchors();

    private readonly InferenceSession _palm, _hand;
    private readonly RunOptions _run = new();
    private readonly float[] _palmInput = new float[PalmSize * PalmSize * 3];
    private readonly float[] _handInput = new float[HandSize * HandSize * 3];
    private readonly OrtValue _palmValue, _handValue;
    private List<Located> _hands = [];
    private int _frame, _region;

    /// <summary>Кисть в пикселях кадра.</summary>
    private sealed record Located(Vector2[] Points, Vector3[] World, float Confidence);

    public HandTracker()
    {
        // Модели маленькие: на процессоре они не мешают видеокарте вырезать фон.
        using var options = new SessionOptions { IntraOpNumThreads = 2, LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR };
        options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        _palm = new InferenceSession(ModelFiles.Path("palm.onnx"), options);
        _hand = new InferenceSession(ModelFiles.Path("hand.onnx"), options);
        _palmValue = OrtValue.CreateTensorValueFromMemory(_palmInput, [1, PalmSize, PalmSize, 3]);
        _handValue = OrtValue.CreateTensorValueFromMemory(_handInput, [1, HandSize, HandSize, 3]);
    }

    public IReadOnlyList<Hand> Track(in NativeFrame frame)
    {
        var found = new List<Located>(MaxHands);
        foreach (var hand in _hands)
            AddHand(found, Locate(frame, PalmPoints.Select(i => hand.Points[i]).ToArray()));
        if (found.Count == 0 || (found.Count < MaxHands && _frame % SearchEvery == 0))
        {
            foreach (var palm in FindPalms(frame, NextRegion(frame)))
                if (found.Count < MaxHands) AddHand(found, Locate(frame, palm));
        }
        _frame++;
        _hands = found;
        var size = new Vector2(frame.Width, frame.Height);
        float aspect = size.X / size.Y;
        return found.Select(h => new Hand(h.Points.Select(p => p / size).ToArray(), h.World, aspect, h.Confidence)).ToList();
    }

    private static void AddHand(List<Located> hands, Located? hand)
    {
        if (hand is null) return;
        float size = Vector2.Distance(hand.Points[0], hand.Points[9]);
        if (hands.All(h => Vector2.Distance(h.Points[9], hand.Points[9]) > size * 0.8f)) hands.Add(hand);
    }

    /// <summary>
    /// Модель видит картинку 192×192, и в целом кадре кисть на расстоянии вытянутой руки слишком мелкая.
    /// Поэтому весь кадр чередуется с квадратами у краёв и в центре.
    /// </summary>
    private (Vector2 Origin, float Side) NextRegion(in NativeFrame frame)
    {
        float longSide = Math.Max(frame.Width, frame.Height), shortSide = Math.Min(frame.Width, frame.Height);
        int region = _region++ % 4;
        if (region == 0) // весь кадр с чёрными полями
            return (new Vector2((frame.Width - longSide) / 2, (frame.Height - longSide) / 2), longSide);
        float shift = (longSide - shortSide) * (region - 1) / 2;
        return (frame.Width >= frame.Height ? new Vector2(shift, 0) : new Vector2(0, shift), shortSide);
    }

    private List<Vector2[]> FindPalms(in NativeFrame frame, (Vector2 Origin, float Side) region)
    {
        var (origin, side) = region;
        float scale = side / PalmSize;
        Sample(frame, [scale, 0, origin.X, 0, scale, origin.Y], _palmInput, PalmSize);

        using var results = _palm.Run(_run, new Dictionary<string, OrtValue> { [_palm.InputNames[0]] = _palmValue }, _palm.OutputNames);
        var first = results[0].GetTensorDataAsSpan<float>();
        var second = results[1].GetTensorDataAsSpan<float>();
        var boxes = first.Length > second.Length ? first : second;
        var scores = first.Length > second.Length ? second : first;

        var candidates = new List<(float Score, Vector2 Center, float Size, int Index)>();
        for (int i = 0; i < Anchors.Length; i++)
        {
            float score = 1 / (1 + MathF.Exp(-scores[i]));
            if (score < PalmThreshold) continue;
            var center = new Vector2(boxes[i * 18], boxes[i * 18 + 1]) / PalmSize + Anchors[i];
            candidates.Add((score, center, boxes[i * 18 + 2] / PalmSize, i));
        }
        var palms = new List<Vector2[]>();
        var accepted = new List<(Vector2 Center, float Size)>();
        foreach (var c in candidates.OrderByDescending(c => c.Score))
        {
            if (accepted.Any(a => Vector2.Distance(a.Center, c.Center) < a.Size * 0.6f)) continue;
            accepted.Add((c.Center, c.Size));
            var points = new Vector2[7];
            for (int k = 0; k < 7; k++)
            {
                var offset = new Vector2(boxes[c.Index * 18 + 4 + k * 2], boxes[c.Index * 18 + 5 + k * 2]) / PalmSize;
                points[k] = (offset + Anchors[c.Index]) * side + origin;
            }
            palms.Add(points);
            if (palms.Count == MaxHands) break;
        }
        return palms;
    }

    private Located? Locate(in NativeFrame frame, Vector2[] palm)
    {
        var up = palm[2] - palm[0]; // от запястья к основанию среднего пальца
        if (up.Length() < 4) return null;
        var down = -Vector2.Normalize(up);
        var right = new Vector2(down.Y, -down.X);
        float minX = palm.Min(p => Vector2.Dot(p, right)), maxX = palm.Max(p => Vector2.Dot(p, right));
        float minY = palm.Min(p => Vector2.Dot(p, down)), maxY = palm.Max(p => Vector2.Dot(p, down));
        float height = maxY - minY, side = Math.Max(maxX - minX, height) * 3;
        var center = right * ((minX + maxX) / 2) + down * ((minY + maxY) / 2 - height * 0.4f);

        float scale = side / HandSize;
        var origin = center - (right + down) * (side / 2);
        Sample(frame, [right.X * scale, down.X * scale, origin.X, right.Y * scale, down.Y * scale, origin.Y], _handInput, HandSize);
        using var results = _hand.Run(_run, new Dictionary<string, OrtValue> { [_hand.InputNames[0]] = _handValue }, _hand.OutputNames);
        // Порядок выходов: точки, уверенность, левая или правая, точки в метрах.
        float confidence = results[1].GetTensorDataAsSpan<float>()[0];
        if (confidence < HandThreshold) return null;
        var data = results[0].GetTensorDataAsSpan<float>();
        var points = new Vector2[21];
        for (int i = 0; i < points.Length; i++)
            points[i] = origin + right * (data[i * 3] * scale) + down * (data[i * 3 + 1] * scale);
        var meters = results[3].GetTensorDataAsSpan<float>();
        var world = new Vector3[21];
        for (int i = 0; i < world.Length; i++) world[i] = new Vector3(meters[i * 3], meters[i * 3 + 1], meters[i * 3 + 2]);
        return new Located(points, world, confidence);
    }

    private static unsafe void Sample(in NativeFrame frame, ReadOnlySpan<float> matrix, float[] target, int size)
    {
        fixed (float* m = matrix)
        fixed (float* t = target)
            Marshal.ThrowExceptionForHR(NativeMethods.PcSampleRgb(frame, m, t, size, size, 0));
    }

    /// <summary>Сетка SSD: по 2 якоря с шагом 8 и по 6 с шагом 16, всего 2016.</summary>
    private static Vector2[] BuildAnchors()
    {
        var anchors = new List<Vector2>(2016);
        foreach (var (cells, count) in new[] { (PalmSize / 8, 2), (PalmSize / 16, 6) })
            for (int y = 0; y < cells; y++)
                for (int x = 0; x < cells; x++)
                    for (int i = 0; i < count; i++)
                        anchors.Add(new Vector2((x + 0.5f) / cells, (y + 0.5f) / cells));
        return anchors.ToArray();
    }

    public void Dispose()
    {
        _palmValue.Dispose();
        _handValue.Dispose();
        _run.Dispose();
        _palm.Dispose();
        _hand.Dispose();
    }
}
