using System;
using AissMultiplayer.Session;
using AIStartupSimulator.DataCenter.Interaction;
using HarmonyLib;
using UnityEngine;

namespace AissMultiplayer.Hardware;

/// <summary>
/// While a hardware job is applying a remote change over several frames, hardware it may touch is not interactable:
/// racks, shelves, their slots, GPUs, modules and placed equipment (and shipping boxes when the job moves boxes).
/// All of them, not just what the job touches: a hardware change signal during a job is then the job's own echo,
/// which the settle re-capture covers (see LocalReplica.FinishSettle), so no player edit can be mistaken for one.
/// The prompt says the facility is syncing; nothing the player does can interleave with a half-applied edit. A job
/// lasts well under a second for a single edit (a rack placed with 8 GPUs: about 1.4 s). Inactive outside a job (one flag check per frame).
/// </summary>
[HarmonyPatch]
internal static class InFlightGate
{
    private static bool _active;
    private static bool _boxes;

    public static int Gated { get; private set; }

    public static bool Active => _active;

    /// <summary>Gates all hardware (a sliced full restore, or a job that moves loose or placed objects).</summary>
    public static void Begin(bool gateBoxes)
    {
        _active = true;
        _boxes |= gateBoxes;
    }

    public static void Clear()
    {
        _active = false;
        _boxes = false;
    }

    /// <summary>True when <paramref name="target"/> belongs to hardware an active job may change.</summary>
    public static bool IsInFlight(object? target)
    {
        if (!_active || target is not Component component || component == null)
        {
            return false;
        }

        if (_boxes && component.GetComponentInParent<ShippingBoxController>() != null)
        {
            return true;
        }

        return component.GetComponentInParent<ServerRackUnit>() != null
            || component.GetComponentInParent<RustyShelfUnit>() != null
            || component.GetComponentInParent<GpuBoardInteractable>() != null
            || component.GetComponentInParent<RackModule>() != null
            || component.GetComponentInParent<PlaceableObjectInteractable>() != null;
    }

    [HarmonyPatch(typeof(PlayerInteractor), nameof(PlayerInteractor.ResolveFrameInteractionTargets))]
    [HarmonyPostfix]
    private static void DropInFlightTargets(ref PlayerInteractor.InteractionTargets __result)
    {
        if (!_active)
        {
            return;
        }

        if (IsInFlight(__result.PreviewInteractable) || IsInFlight(__result.LeftClickInteractable) || IsInFlight(__result.KeyboardInteractable))
        {
            __result = default;
            Gated++;
            Commands.GuestNotice.Show("syncing", "Syncing the facility... (a moment)");
        }
    }

    [HarmonyPatch(typeof(PlayerInteractor), nameof(PlayerInteractor.TryPickUpShippingBox))]
    [HarmonyPrefix]
    private static bool HoldBoxes(ShippingBoxController box, ref bool __result)
    {
        if (!_active || !_boxes || box == null || MpSession.Instance == null)
        {
            return true;
        }

        __result = false;
        Gated++;
        Commands.GuestNotice.Show("syncing", "Syncing the facility... (a moment)");
        return false;
    }
}
