using AissMultiplayer.Merge;
using AissMultiplayer.Session;
using AissMultiplayer.World;
using AIStartupSimulator.DataCenter.Interaction;
using HarmonyLib;

namespace AissMultiplayer.Patches;

/// <summary>
/// The host's own purchases check the shared wallet, not just its scene: a guest's purchase can be
/// committed before the host's scene shows it (the restore waits for the host's free hands), and
/// spending that money again would drive the world's wallet below zero.
/// </summary>
[HarmonyPatch(typeof(MiningOperationController), nameof(MiningOperationController.SpendMoney))]
internal static class WalletGuardPatch
{
    public static int Refused { get; private set; }

    [HarmonyPriority(Priority.First)]
    private static bool Prefix(MiningOperationController __instance, float amount, ref bool __result)
    {
        var host = MpSession.IsHost ? MpSession.Instance!.Host : null;
        if (host == null || host.JoinedCount == 0 || GameWorld.IsRestoring)
        {
            return true;
        }

        var pending = host.PendingRemoteWallet();
        if (pending >= 0d || PurchaseCheck.CanSpend(amount, __instance.PreciseWalletBalance, pending))
        {
            return true;
        }

        Refused++;
        Plugin.Log.LogWarning($"refused a host purchase of {amount:0.00}: the shared wallet is {__instance.PreciseWalletBalance + pending:0.00} after guest purchases not yet in the scene");
        __result = false;
        return false;
    }
}
