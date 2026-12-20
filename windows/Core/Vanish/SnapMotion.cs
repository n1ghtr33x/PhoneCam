using System.Numerics;

namespace PhoneCam.Core.Vanish;

/// <summary>
/// Движение пальцев при щелчке: из позы «большой прижат к среднему» средний палец рывком уходит к ладони.
/// Смотрим на перемещение кончика относительно самой кисти, поэтому движение всей руки и мигание
/// распознавания щелчком не считаются.
/// </summary>
public sealed class SnapMotion
{
    private const int MiddleTip = 12;
    private const double BeforeMs = 150, MemoryMs = 400;
    /// <summary>Во время рывка палец складывается: подъём над ладонью падает хотя бы на столько.</summary>
    private const float MinFold = 0.08f;

    private sealed class Track
    {
        public readonly List<(double Time, Vector2 Tip, float Lift, bool Pose)> Samples = [];
        public Vector2 Palm;
    }

    private readonly List<Track> _tracks = [];

    public void Reset() => _tracks.Clear();

    /// <returns>true, если хотя бы одна рука сейчас сделала щелчок пальцами.</returns>
    public bool Update(IReadOnlyList<Hand> hands, double now, GestureTuning tuning)
    {
        foreach (var track in _tracks) track.Samples.RemoveAll(s => s.Time < now - MemoryMs);
        _tracks.RemoveAll(t => t.Samples.Count == 0);
        bool moved = false;
        var free = _tracks.ToList();
        foreach (var hand in hands)
        {
            var palm = new Vector2(hand.Points[9].X * hand.Aspect, hand.Points[9].Y);
            var track = free.MinBy(t => Vector2.Distance(t.Palm, palm));
            if (track is null || Vector2.Distance(track.Palm, palm) > 0.3f) _tracks.Add(track = new Track());
            else free.Remove(track);
            track.Palm = palm;

            var shape = HandShape.From(hand).Points;
            var tip = new Vector2(shape[(MiddleTip - 1) * 2], shape[(MiddleTip - 1) * 2 + 1]);
            float lift = Vector3.Distance(hand.World[12], hand.World[9]) / Vector3.Distance(hand.World[0], hand.World[9]);

            // Медиана последних кадров в позе щелчка — откуда палец стартовал.
            var before = track.Samples.Where(s => s.Time >= now - BeforeMs && s.Pose).ToList();
            if (before.Count >= 2)
            {
                var start = new Vector2(Median(before.Select(s => s.Tip.X)), Median(before.Select(s => s.Tip.Y)));
                moved |= Vector2.Distance(tip, start) >= tuning.SnapMove && lift <= Median(before.Select(s => s.Lift)) - MinFold;
            }
            track.Samples.Add((now, tip, lift, Poses.IsSnap(hand, tuning)));
        }
        return moved;
    }

    private static float Median(IEnumerable<float> values)
    {
        var sorted = values.Order().ToArray();
        return sorted[sorted.Length / 2];
    }
}
