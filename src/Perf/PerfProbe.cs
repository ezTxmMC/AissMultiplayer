using System.Collections.Generic;
using System.Diagnostics;
using AIStartupSimulator.DataCenter.Runtime.AI;
using HarmonyLib;
using UnityEngine;

namespace AissMultiplayer.Perf;

/// <summary>
/// Measures what the performance patches change: CPU time spent choosing NPC destinations (the
/// synchronous path search the async patch replaces) and the frame time of each pooled character's
/// first spawn (what the render warmup pre-pays). Also hands staged warmup bodies back on spawn.
/// </summary>
[HarmonyPatch]
[OptionalPatch(OptionalPatchAttribute.PerfProbe)]
internal static class PerfProbe
{
    private static readonly HashSet<GameObject> SpawnedBodies = new();

    public static double DestinationMs { get; private set; }
    public static int DestinationCalls { get; private set; }
    public static int FirstSpawns { get; private set; }

    /// <summary>Frame in which a pooled body was taken for the first time (its cost shows in the next frame's delta).</summary>
    public static int FirstSpawnFrame { get; private set; } = -1;

    public static void Reset()
    {
        DestinationMs = 0d;
        DestinationCalls = 0;
        FirstSpawns = 0;
    }

    [HarmonyPatch(typeof(NpcAiController), nameof(NpcAiController.TrySetReachableDestination))]
    [HarmonyPrefix]
    [HarmonyPriority(Priority.First)]
    private static void StartDestination(out long __state) => __state = Stopwatch.GetTimestamp();

    [HarmonyPatch(typeof(NpcAiController), nameof(NpcAiController.TrySetReachableDestination))]
    [HarmonyPostfix]
    private static void EndDestination(long __state)
    {
        DestinationMs += (Stopwatch.GetTimestamp() - __state) * 1000.0 / Stopwatch.Frequency;
        DestinationCalls++;
    }

    [HarmonyPatch(typeof(NpcPopulationManager), nameof(NpcPopulationManager.TakePooledNpc))]
    [HarmonyPostfix]
    private static void OnTakePooled(GameObject __result)
    {
        if (__result == null)
        {
            return;
        }

        NpcRenderWarmup.ReleaseStaged(__result);
        if (SpawnedBodies.Add(__result))
        {
            FirstSpawns++;
            FirstSpawnFrame = Time.frameCount;
        }
    }
}
