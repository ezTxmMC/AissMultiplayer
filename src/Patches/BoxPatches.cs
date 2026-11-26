using AissMultiplayer.Session;
using AissMultiplayer.World;
using AIStartupSimulator.DataCenter.Interaction;
using AIStartupSimulator.DataCenter.Runtime.Systems;
using HarmonyLib;

namespace AissMultiplayer.Patches;

/// <summary>
/// Restoring a box near the delivery point makes the game re-line-up every waiting box there,
/// shuffling boxes the shared document places elsewhere. Restores driven by the document keep
/// the document's positions.
/// </summary>
[HarmonyPatch]
internal static class BoxPatches
{
    /// <summary>The box most recently set up; spares a scene search to find a box the game just spawned.</summary>
    public static ShippingBoxController? LastSetUp { get; set; }

    [HarmonyPatch(typeof(ShippingBoxController), nameof(ShippingBoxController.Setup))]
    [HarmonyPostfix]
    private static void RememberSetUp(ShippingBoxController __instance) => LastSetUp = __instance;

    /// <summary>A released box has no speed yet in its first physics step; it counts as moving until it can have landed.</summary>
    [HarmonyPatch(typeof(PlayerBoxCarryState), nameof(PlayerBoxCarryState.DropBox))]
    [HarmonyPatch(typeof(PlayerBoxCarryState), nameof(PlayerBoxCarryState.PlaceBox))]
    [HarmonyPostfix]
    private static void NoteRelease() => Hardware.BoxMotion.NoteRelease();

    [HarmonyPatch(typeof(DeliveryService), nameof(DeliveryService.ArrangeShippingBoxes))]
    [HarmonyPrefix]
    private static bool KeepDocumentPositions()
    {
        var guestLoading = MpSession.GuestWorldActive && SaveManager.Instance != null && SaveManager.Instance.isRestoring;
        return !GameWorld.IsRestoring && !guestLoading;
    }
}
