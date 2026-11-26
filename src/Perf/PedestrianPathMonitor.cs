using System.Collections.Generic;
using AIStartupSimulator.DataCenter.Runtime.AI;
using UnityEngine;
using UnityEngine.AI;

namespace AissMultiplayer.Perf;

/// <summary>
/// Finishes what <see cref="PedestrianPathPatch"/> starts: once an asynchronous wander path is
/// computed, a partial or invalid one is discarded and the NPC picks a new waypoint, as the
/// original "complete paths only" check did. Also logs how the patch is used, every 30 s.
/// </summary>
internal sealed class PedestrianPathMonitor : MonoBehaviour
{
    private const float ReportSeconds = 30f;

    private static readonly List<NpcAiController> Tracked = new();
    private static readonly Dictionary<string, int> SyncReasons = new(System.StringComparer.Ordinal);
    private static int _async;
    private static int _synchronous;
    private static int _rejected;
    private static double _maxSetDestinationMs;

    private float _nextReport;

    public static void Track(NpcAiController npc)
    {
        if (!Tracked.Contains(npc))
        {
            Tracked.Add(npc);
        }
    }

    public static void CountAsync(double setDestinationMs)
    {
        _async++;
        _maxSetDestinationMs = System.Math.Max(_maxSetDestinationMs, setDestinationMs);
    }

    public static void CountSynchronous(string reason)
    {
        _synchronous++;
        SyncReasons[reason] = SyncReasons.TryGetValue(reason, out var count) ? count + 1 : 1;
    }

    private void Update()
    {
        for (var i = Tracked.Count - 1; i >= 0; i--)
        {
            if (Settle(Tracked[i]))
            {
                Tracked.RemoveAt(i);
            }
        }

        Report();
    }

    /// <summary>True once the search for this NPC is over (accepted, rejected or the NPC is gone).</summary>
    private static bool Settle(NpcAiController npc)
    {
        var agent = npc != null ? npc.agent : null;
        if (agent == null || !agent.enabled || !agent.isOnNavMesh)
        {
            return true;
        }

        if (agent.pathPending)
        {
            return false;
        }

        if (agent.pathStatus == NavMeshPathStatus.PathComplete)
        {
            return true;
        }

        agent.ResetPath();
        npc!.nextDestinationRefreshTime = 0f;
        _rejected++;
        return true;
    }

    private void Report()
    {
        var now = Time.realtimeSinceStartup;
        if (now < _nextReport || _async + _synchronous == 0)
        {
            return;
        }

        _nextReport = now + ReportSeconds;
        Plugin.Log.LogInfo($"pedestrian paths: async={_async} sync={_synchronous} partialRejected={_rejected} maxSetDestinationMs={_maxSetDestinationMs:0.00} syncReasons=[{string.Join(" ", System.Linq.Enumerable.Select(SyncReasons, r => $"{r.Key}:{r.Value}"))}]");
        _maxSetDestinationMs = 0;
    }
}
