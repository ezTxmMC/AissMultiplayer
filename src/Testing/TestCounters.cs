using AIStartupSimulator.DataCenter.Interaction;
using HarmonyLib;

namespace AissMultiplayer.Testing;

/// <summary>
/// Test-mode probes (applied only with the test switches): how often the economy's thermal reset ran. A targeted
/// economy restore must never run it after join; only the game's full economy load does. Resets while a guest is
/// joining (or loading the title screen after leaving) belong to that world load and are not counted.
/// </summary>
[HarmonyPatch]
[OptionalPatch(OptionalPatchAttribute.TestDisplay)]
internal static class TestCounters
{
    public static int ThermalResets { get; private set; }

    [HarmonyPatch(typeof(MiningOperationController), nameof(MiningOperationController.ResetThermalState))]
    [HarmonyPostfix]
    private static void CountThermalReset()
    {
        var session = AissMultiplayer.Session.MpSession.Instance;
        if (session == null || session.Role == AissMultiplayer.Session.MpRole.Offline || (session.Role == AissMultiplayer.Session.MpRole.Client && (session.Client?.InJoin ?? true)))
        {
            return;
        }

        ThermalResets++;
    }
}
