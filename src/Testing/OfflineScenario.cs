using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using UnityEngine;

namespace AissMultiplayer.Testing;

/// <summary>
/// S34, single instance and single player: what the mod costs a player who never hosts or joins. The test mode caps
/// the frame rate, so frame times would hide any cost; instead each frame's main-thread work span is measured (from
/// the earliest script Update to the end of the frame, which excludes the frame-rate wait). Three windows: with the
/// mod's patches, with every patch removed (only the forced test display stays), and with the patches again (A/B/A,
/// so drift in the scene's load cancels out). The session tick itself returns at once offline (MpSession.Update).
/// </summary>
internal static class OfflineScenario
{
    private const float WarmupSeconds = 15f;
    private const float WindowSeconds = 30f;

    /// <summary>The overhead asserted: the mod's patches may cost at most this much main-thread time per frame offline.</summary>
    private const double MaxOverheadMs = 1.0;

    public static IEnumerator Run(TestRun run)
    {
        yield return TestRun.StartNewGame();
        yield return new WaitForSecondsRealtime(WarmupSeconds);
        var stamp = new GameObject("AissMultiplayer.OfflineStamp").AddComponent<FrameStamp>();
        var patched = HarmonyLib.Harmony.GetAllPatchedMethods().Count();
        var first = new Window();
        yield return Measure(first);
        var unpatched = new Window();
        var removed = Plugin.UnpatchForTest();
        yield return Measure(unpatched);
        var restored = Plugin.RepatchForTest();
        var second = new Window();
        yield return Measure(second);
        Object.Destroy(stamp.gameObject);

        var with = (first.AverageMs + second.AverageMs) / 2d;
        var overhead = with - unpatched.AverageMs;
        AutoTest.Log($"S34 RESULT patchedMethods={patched} withPatchesAvgMs={with:0.000} (A1={first.AverageMs:0.000} A2={second.AverageMs:0.000}) withoutAvgMs={unpatched.AverageMs:0.000} " +
            $"overheadMs={overhead:0.000} withP99Ms={System.Math.Max(first.P99Ms, second.P99Ms):0.00} withoutP99Ms={unpatched.P99Ms:0.00} frames={first.Count}/{unpatched.Count}/{second.Count} " +
            $"sessionRole={Session.MpSession.Instance?.Role} syncFrames={Session.SyncCost.Frames}");
        run.Check("S34", "the patches could be removed and restored for the measurement", removed && restored, $"removed={removed} restored={restored}");
        run.Check("S34", "offline: no session work ran (the session tick returns at once)", Session.SyncCost.Frames == 0, $"syncFrames={Session.SyncCost.Frames}");
        run.Check("S34", $"offline overhead of the mod's patches within {MaxOverheadMs:0.0} ms of main-thread work per frame", overhead <= MaxOverheadMs,
            $"overhead={overhead:0.000} ms with={with:0.000} without={unpatched.AverageMs:0.000}");
    }

    private static IEnumerator Measure(Window window)
    {
        var started = Time.realtimeSinceStartup;
        var end = new WaitForEndOfFrame();
        while (Time.realtimeSinceStartup - started < WindowSeconds)
        {
            yield return end;
            if (FrameStamp.StampFrame == Time.frameCount)
            {
                window.Add((Stopwatch.GetTimestamp() - FrameStamp.Stamp) * 1000d / Stopwatch.Frequency);
            }
        }
    }

    private sealed class Window
    {
        private readonly List<double> _spans = new();

        public int Count => _spans.Count;
        public double AverageMs => _spans.Count == 0 ? double.NaN : _spans.Average();

        public double P99Ms
        {
            get
            {
                if (_spans.Count == 0)
                {
                    return double.NaN;
                }

                var sorted = _spans.OrderBy(s => s).ToList();
                return sorted[System.Math.Max(0, (int)System.Math.Ceiling(sorted.Count * 0.99) - 1)];
            }
        }

        public void Add(double ms) => _spans.Add(ms);
    }
}

/// <summary>Stamps the start of each frame's script updates (runs before every other Update).</summary>
[DefaultExecutionOrder(-32000)]
internal sealed class FrameStamp : MonoBehaviour
{
    public static long Stamp { get; private set; }
    public static int StampFrame { get; private set; } = -1;

    private void Update()
    {
        Stamp = Stopwatch.GetTimestamp();
        StampFrame = Time.frameCount;
    }
}
