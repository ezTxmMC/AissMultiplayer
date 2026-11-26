using System.Diagnostics;
using AIStartupSimulator.DataCenter.Runtime.AI;
using HarmonyLib;

namespace AissMultiplayer.Perf;

/// <summary>
/// Experimental, off by default (Performance.AsyncPedestrianPathsExperimental). Wandering pedestrians pick
/// destinations with a synchronous <c>NavMeshAgent.CalculatePath</c>; S9 measured about 0.2 ms per call, and
/// every call it saw came from an orthogonal route leg, which must stay synchronous (below), so the patch
/// never took the async path there. For pure
/// wanderers the destination is now handed to the agent's asynchronous path search; the wander
/// loop already waits on <c>pathPending</c>. The original only accepted complete paths, so
/// <see cref="PedestrianPathMonitor"/> drops partial results once the search finishes.
/// Customers and anyone with a request or counter keep the exact synchronous behaviour, and so do the
/// legs of an orthogonal (two-step) route: the game sets the first leg only if it is reachable and keeps
/// the second as a pending destination, which an optimistic "true" for an unreachable leg would break.
/// </summary>
[HarmonyPatch(typeof(NpcAiController), nameof(NpcAiController.TrySetReachableDestination))]
[OptionalPatch(OptionalPatchAttribute.AsyncPaths)]
internal static class PedestrianPathPatch
{
    /// <summary>Nesting depth of the game's orthogonal-route methods on this (main) thread.</summary>
    internal static int OrthogonalDepth { get; set; }

    private static bool Prefix(NpcAiController __instance, UnityEngine.Vector3 destination, ref bool __result)
    {
        var syncReason = SynchronousReason(__instance);
        if (syncReason != null)
        {
            PedestrianPathMonitor.CountSynchronous(syncReason);
            return true;
        }

        var agent = __instance.agent;
        if (agent == null || !agent.enabled || !agent.isOnNavMesh)
        {
            __result = false;
            return false;
        }

        var watch = Stopwatch.StartNew();
        __result = agent.SetDestination(destination);
        PedestrianPathMonitor.CountAsync(watch.Elapsed.TotalMilliseconds);
        if (!__result)
        {
            return false;
        }

        __instance.CancelDestinationTurn();
        PedestrianPathMonitor.Track(__instance);
        return false;
    }

    /// <summary>Why this call keeps the game's synchronous search (null: it may go asynchronous); counted for the perf report.</summary>
    private static string? SynchronousReason(NpcAiController npc)
    {
        if (!Plugin.Settings.IsEnabled(Plugin.Settings.AsyncPedestrianPaths))
        {
            return "disabled";
        }

        if (npc.currentState != NpcState.Wandering)
        {
            return $"state={npc.currentState}";
        }

        if (npc.visitRole == NpcVisitRole.ServiceCustomer)
        {
            return "customer";
        }

        if (npc.HasActiveRequest)
        {
            return "request";
        }

        if (npc.targetCounter != null)
        {
            return "counter";
        }

        return OrthogonalDepth > 0 ? "orthogonal" : null;
    }
}

/// <summary>Marks the orthogonal-route methods so their legs stay synchronous (see <see cref="PedestrianPathPatch"/>).</summary>
[HarmonyPatch]
[OptionalPatch(OptionalPatchAttribute.AsyncPaths)]
internal static class OrthogonalRouteScope
{
    private static System.Collections.Generic.IEnumerable<System.Reflection.MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(NpcAiController), nameof(NpcAiController.TrySetOrthogonalWaypointDestination));
        yield return AccessTools.Method(typeof(NpcAiController), nameof(NpcAiController.SetDestinationOrthogonal));
        yield return AccessTools.Method(typeof(NpcAiController), nameof(NpcAiController.TryContinuePendingOrthogonalDestination));
    }

    private static void Prefix() => PedestrianPathPatch.OrthogonalDepth++;

    private static void Finalizer() => PedestrianPathPatch.OrthogonalDepth = System.Math.Max(0, PedestrianPathPatch.OrthogonalDepth - 1);
}
