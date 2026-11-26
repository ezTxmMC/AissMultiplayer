using System.Collections;
using UnityEngine;

namespace AissMultiplayer.Testing;

/// <summary>
/// S9, single instance and single player: measures what the performance patches change over a fixed
/// window after a new game settles: CPU time per NPC destination selection (the synchronous path
/// search the async patch removes) and the frame time of each pooled character's first spawn (what
/// the render warmup pre-pays), plus frame hitches. Run once with <c>--mp-perf=on</c> and once with
/// <c>--mp-perf=off</c> (both patches are experimental and off by default); scripts/scenario.sh S9
/// reports both RESULT lines side by side. It asserts no gain: none was measured.
/// </summary>
internal static class PerfScenario
{
    private const float WarmupSeconds = 15f;
    private const float WindowSeconds = 120f;
    private const float HitchSeconds = 0.05f;

    public static IEnumerator Run(TestRun run)
    {
        yield return TestRun.StartNewGame();
        yield return new WaitForSecondsRealtime(WarmupSeconds);
        Perf.PerfProbe.Reset();
        var spawnFrames = 0;
        var spawnWorst = 0f;
        var frames = 0;
        var hitches = 0;
        var worst = 0f;
        var total = 0f;
        var started = Time.realtimeSinceStartup;
        while (Time.realtimeSinceStartup - started < WindowSeconds)
        {
            yield return null;
            var delta = Time.unscaledDeltaTime;
            frames++;
            total += delta;
            worst = Mathf.Max(worst, delta);
            hitches += delta > HitchSeconds ? 1 : 0;
            if (Perf.PerfProbe.FirstSpawnFrame == Time.frameCount - 1)
            {
                spawnFrames++;
                spawnWorst = Mathf.Max(spawnWorst, delta);
            }
        }

        var perf = run.PerfOff ? "off" : "on";
        var calls = Perf.PerfProbe.DestinationCalls;
        var perCall = calls > 0 ? Perf.PerfProbe.DestinationMs / calls : double.NaN;
        AutoTest.Log($"S9 RESULT perf={perf} window={WindowSeconds:0}s frames={frames} over50ms={hitches} worstMs={worst * 1000f:0.0} avgMs={total / Mathf.Max(1, frames) * 1000f:0.00} " +
            $"destCalls={calls} destMs={Perf.PerfProbe.DestinationMs:0.00} destMsPerCall={perCall:0.0000} firstSpawns={spawnFrames} firstSpawnWorstMs={spawnWorst * 1000f:0.0}");
        run.Check("S9", $"NPC destination selection measured (perf patches {perf})", calls > 0, $"calls={calls} msPerCall={perCall:0.0000}");
    }
}
