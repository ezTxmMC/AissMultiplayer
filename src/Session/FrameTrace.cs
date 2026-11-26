using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace AissMultiplayer.Session;

/// <summary>
/// Where one frame's sync work went: the session tick marks its steps, and a frame over the idle budget is
/// logged with the steps that took at least half a millisecond. Nothing is allocated for fast steps.
/// </summary>
internal static class FrameTrace
{
    private const double MinStepMs = 0.5;
    private static readonly List<(string Label, double Ms)> Steps = new();
    private static long _mark;

    public static void Begin()
    {
        Steps.Clear();
        _mark = Stopwatch.GetTimestamp();
    }

    public static void Mark(string label)
    {
        var now = Stopwatch.GetTimestamp();
        var ms = (now - _mark) * 1000.0 / Stopwatch.Frequency;
        _mark = now;
        if (ms >= MinStepMs)
        {
            Steps.Add((label, ms));
        }
    }

    /// <summary>A received packet; its kind is only formatted when the step was slow.</summary>
    public static void Mark(Net.PacketKind kind)
    {
        var now = Stopwatch.GetTimestamp();
        var ms = (now - _mark) * 1000.0 / Stopwatch.Frequency;
        _mark = now;
        if (ms >= MinStepMs)
        {
            Steps.Add(($"packet:{kind}", ms));
        }
    }

    public static string Describe() => Steps.Count == 0 ? "no single step over 0.5 ms" : string.Join(" ", Steps.Select(s => $"{s.Label}={s.Ms:0.0}"));
}
