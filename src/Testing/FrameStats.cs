using System;
using System.Collections.Generic;
using System.Linq;

namespace AissMultiplayer.Testing;

/// <summary>Raw frame times of a window (unscaled delta, not the smoothed FPS that hides single hitches).</summary>
internal sealed class FrameStats
{
    private const float HitchSeconds = 0.05f;

    private readonly List<float> _deltas = new();

    public float WorstMs => _deltas.Count == 0 ? 0f : _deltas.Max() * 1000f;

    public int Hitches => _deltas.Count(d => d > HitchSeconds);

    public void Add(float delta) => _deltas.Add(delta);

    public void Clear() => _deltas.Clear();

    public float PercentileMs(double quantile)
    {
        if (_deltas.Count == 0)
        {
            return 0f;
        }

        var sorted = _deltas.OrderBy(d => d).ToList();
        return sorted[Math.Max(0, (int)Math.Ceiling(sorted.Count * quantile) - 1)] * 1000f;
    }

    public string Describe()
    {
        if (_deltas.Count == 0)
        {
            return "frames=0";
        }

        var sorted = _deltas.OrderBy(d => d).ToList();
        var p99 = sorted[Math.Max(0, (int)Math.Ceiling(sorted.Count * 0.99) - 1)];
        var total = sorted.Sum();
        return $"frames={sorted.Count} fps={sorted.Count / Math.Max(total, 0.001f):0.0} over50ms={Hitches} worstMs={WorstMs:0.0} p99Ms={p99 * 1000f:0.0} avgMs={total / sorted.Count * 1000f:0.0}";
    }
}
