using System;
using System.Collections.Generic;
using System.Reflection;
using AissMultiplayer.Session;
using AIStartupSimulator.DataCenter.Commerce;
using AIStartupSimulator.DataCenter.Economy;
using AIStartupSimulator.DataCenter.Interaction;
using AIStartupSimulator.DataCenter.Runtime.AI;
using AIStartupSimulator.DataCenter.Runtime.Commerce;
using AIStartupSimulator.DataCenter.Runtime.Computer;
using AIStartupSimulator.DataCenter.World;
using HarmonyLib;

namespace AissMultiplayer.Patches;

/// <summary>
/// On a guest the host is the only simulation. These entry points advance time-driven state
/// (clock, income, jobs, training, customers, day rollover, deliveries) and are skipped there;
/// their results arrive through world updates instead.
/// </summary>
[HarmonyPatch]
internal static class GuestSimulationPatches
{
    private static readonly (Type Type, string Method)[] Ticks =
    {
        (typeof(GameTimeManager), nameof(GameTimeManager.AdvanceClock)),
        (typeof(GameLoopManager), nameof(GameLoopManager.Update)),
        (typeof(GameLoopManager), nameof(GameLoopManager.HandleHourChanged)),
        (typeof(GameLoopManager), nameof(GameLoopManager.HandleServiceStatusChanged)),
        (typeof(GameLoopManager), nameof(GameLoopManager.BeginNextDay)),
        (typeof(GameLoopManager), nameof(GameLoopManager.EndDay)),
        (typeof(ServiceManager), nameof(ServiceManager.Update)),
        (typeof(ContractManager), nameof(ContractManager.Update)),
        (typeof(CUResourceManager), nameof(CUResourceManager.Update)),
        (typeof(AiLabSession), nameof(AiLabSession.Tick)),
        (typeof(AiLabSession), nameof(AiLabSession.BackgroundTick)),
        (typeof(NpcPopulationManager), nameof(NpcPopulationManager.Update)),
        (typeof(OemRetailService), nameof(OemRetailService.Update)),
        (typeof(OemRetailService), nameof(OemRetailService.HandleDayChanged)),
        (typeof(MegabyteHardwareStoreService), nameof(MegabyteHardwareStoreService.Update)),
        (typeof(MegabyteHardwareStoreService), nameof(MegabyteHardwareStoreService.HandleDayChanged)),
        (typeof(CustomerReviewManager), nameof(CustomerReviewManager.HandleDayChanged)),
        (typeof(MinigameRewardDeliveryService), nameof(MinigameRewardDeliveryService.Update)),
        (typeof(MinigameRewardDeliveryService), nameof(MinigameRewardDeliveryService.HandleDayChanged)),
        (typeof(ComputeJobManager), nameof(ComputeJobManager.RebalanceAgentCompute)),
        (typeof(MinigameWallpaperDownloadService), nameof(MinigameWallpaperDownloadService.Update)),
    };

    private static IEnumerable<MethodBase> TargetMethods()
    {
        foreach (var (type, name) in Ticks)
        {
            var method = AccessTools.Method(type, name);
            if (method == null)
            {
                Plugin.Log.LogError($"guest freeze target missing: {type.Name}.{name}");
                continue;
            }

            yield return method;
        }
    }

    private static bool Prefix() => !MpSession.IsClient;
}

/// <summary>Guest job rewards and the job coroutine body belong to the host.</summary>
[HarmonyPatch]
internal static class GuestJobPatches
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(ComputeJobManager), nameof(ComputeJobManager.CompleteJobRewards));
        yield return AccessTools.EnumeratorMoveNext(AccessTools.Method(typeof(ComputeJobManager), nameof(ComputeJobManager.AIComputeRoutine)));
    }

    /// <summary>Rewards report "not completed"; the coroutine keeps yielding without running its body.</summary>
    private static bool Prefix(MethodBase __originalMethod, ref bool __result)
    {
        if (!MpSession.IsClient)
        {
            return true;
        }

        __result = __originalMethod.Name == "MoveNext";
        return false;
    }
}

[HarmonyPatch(typeof(MiningOperationController), nameof(MiningOperationController.GetEconomyHoursElapsedThisFrame))]
internal static class GuestEconomyClockPatch
{
    private static bool Prefix(ref float __result)
    {
        if (!MpSession.IsClient)
        {
            return true;
        }

        __result = 0f;
        return false;
    }
}
