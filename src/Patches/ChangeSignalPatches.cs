using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using AissMultiplayer.Session;
using AIStartupSimulator.DataCenter.Interaction;
using AIStartupSimulator.DataCenter.Runtime.Systems;
using AIStartupSimulator.DataCenter.Runtime.World;
using HarmonyLib;

namespace AissMultiplayer.Patches;

/// <summary>
/// Box deliveries, openings and carries change the hardware layout without requesting an
/// autosave, so the mod hooks them directly. Signals raised by the mod's own restores are
/// ignored in <see cref="MpSession.NotifyLocalChange"/>.
/// </summary>
[HarmonyPatch]
internal static class HardwareChangePatches
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(DeliveryService), nameof(DeliveryService.DeliverItems));
        yield return AccessTools.Method(typeof(DeliveryService), nameof(DeliveryService.TryRestoreShippingBox));
        yield return AccessTools.Method(typeof(DeliveryService), nameof(DeliveryService.TryCreateRepackedPlaceableBox));
        yield return AccessTools.Method(typeof(DeliveryService), nameof(DeliveryService.CreateEmptyGpuBoardBox));
        yield return AccessTools.Method(typeof(ShippingBoxController), nameof(ShippingBoxController.OpenBox));
        yield return AccessTools.Method(typeof(ShippingBoxController), nameof(ShippingBoxController.SetGpuStockOpened));
        yield return AccessTools.Method(typeof(ShippingBoxController), nameof(ShippingBoxController.TryTakeGpuStock));
        yield return AccessTools.Method(typeof(ShippingBoxController), nameof(ShippingBoxController.TryRecycleGpuStockBox));
        yield return AccessTools.Method(typeof(ShippingBoxController), nameof(ShippingBoxController.RecycleEmptyPackaging));
        yield return AccessTools.Method(typeof(PlayerBoxCarryState), nameof(PlayerBoxCarryState.TryPickUp), new[] { typeof(ShippingBoxController) });
        yield return AccessTools.Method(typeof(PlayerBoxCarryState), nameof(PlayerBoxCarryState.DropBox));
        yield return AccessTools.Method(typeof(PlayerBoxCarryState), nameof(PlayerBoxCarryState.PlaceBox));
    }

    private static void Postfix() => MpSession.Instance?.NotifyLocalChange(hardware: true);
}

/// <summary>Autosave requests and wallet changes as "something changed" signals.</summary>
[HarmonyPatch]
internal static class SaveSignalPatches
{
    private static bool _genericRequest;

    /// <summary>Generic autosave requests (economy, services, jobs) also go through RequestHardwareAutosave but change no hardware.</summary>
    [HarmonyPatch(typeof(SaveManager), nameof(SaveManager.RequestAutosave))]
    [HarmonyPrefix]
    private static void BeforeGenericRequest()
    {
        _genericRequest = true;
        MpSession.Instance?.NotifyLocalChange(hardware: false);
    }

    [HarmonyPatch(typeof(SaveManager), nameof(SaveManager.RequestAutosave))]
    [HarmonyFinalizer]
    private static void AfterGenericRequest()
    {
        _genericRequest = false;
    }

    /// <summary>Hardware registry and inventory changes request this autosave directly; a guest never autosaves.</summary>
    [HarmonyPatch(typeof(SaveManager), nameof(SaveManager.RequestHardwareAutosave))]
    [HarmonyPrefix]
    private static bool OnHardwareChanged()
    {
        if (!_genericRequest)
        {
            MpSession.Instance?.NotifyLocalChange(hardware: true);
        }

        return !MpSession.IsClient;
    }

    /// <summary>Purchases are player actions on either side; income on the host is picked up by the periodic simulation commit.</summary>
    [HarmonyPatch(typeof(MiningOperationController), nameof(MiningOperationController.SpendMoney))]
    [HarmonyPostfix]
    private static void OnSpend() => MpSession.Instance?.NotifyLocalChange(hardware: false);

    [HarmonyPatch(typeof(MiningOperationController), nameof(MiningOperationController.TryBuyMiningCoin))]
    [HarmonyPatch(typeof(MiningOperationController), nameof(MiningOperationController.SetWalletBalance), typeof(double))]
    [HarmonyPatch(typeof(MiningOperationController), nameof(MiningOperationController.AddMoney), typeof(double))]
    [HarmonyPostfix]
    private static void OnGuestMoneyChanged()
    {
        if (MpSession.IsClient)
        {
            MpSession.Instance!.NotifyLocalChange(hardware: false);
        }
    }
}

/// <summary>
/// The host's day loop closes the shop by itself at day end (and a new morning leaves it closed); no
/// autosave is requested, so the open/closed state is signalled directly. Guests only ever change it
/// through the host's command, so only the host signals.
/// </summary>
[HarmonyPatch]
internal static class ServiceStateSignalPatches
{
    [HarmonyPatch(typeof(DreamOsOperatingSystemHost), nameof(DreamOsOperatingSystemHost.SetServiceOnline))]
    [HarmonyPatch(typeof(ModernOSDesktop), nameof(ModernOSDesktop.SetServiceOnline))]
    [HarmonyPostfix]
    private static void OnServiceStateChanged()
    {
        if (MpSession.IsHost)
        {
            MpSession.Instance!.NotifyLocalChange(hardware: false);
        }
    }
}

/// <summary>
/// Physical participants (reward items, finish packages) are not captured by ordinary flushes
/// or the idle sweep (their captures scan the scene); their own state changes flag exactly their fields here.
/// The reward deliveries are flagged by <see cref="RewardDeliverySignals"/> instead: the game runs their
/// delivery check every 0.75 s, so a hook on it would flag (and capture) them continuously.
/// </summary>
[HarmonyPatch]
internal static class PhysicalChangeSignals
{
    private static readonly Dictionary<MethodBase, string[]> KeysByMethod = new();

    private static IEnumerable<MethodBase> TargetMethods()
    {
        var targets = new (Type Type, string[] Names, string[] Keys)[]
        {
            (typeof(OfficeInteriorFinishService), new[] { "TryApply" }, new[] { "OfficeInteriorFinishes" }),
        };
        foreach (var (type, names, keys) in targets)
        {
            foreach (var name in names)
            {
                var methods = AccessTools.GetDeclaredMethods(type).Where(m => m.Name == name && !m.IsAbstract).ToList();
                if (methods.Count == 0)
                {
                    Plugin.Log.LogWarning($"physical change hook missing: {type.Name}.{name}");
                }

                foreach (var method in methods)
                {
                    KeysByMethod[method] = keys;
                    yield return method;
                }
            }
        }
    }

    private static void Postfix(MethodBase __originalMethod)
    {
        if (KeysByMethod.TryGetValue(__originalMethod, out var keys))
        {
            MpSession.Instance?.NotifyLocalChange(hardware: false, keys);
        }
    }
}

/// <summary>
/// The reward delivery service raises <c>Changed</c> exactly when a record changes (unlock, claim, delivery,
/// opening, recovery); its periodic refresh raises nothing while nothing happens. Changes during the mod's own
/// restores and loads are ignored by <see cref="MpSession.NotifyLocalChange"/>.
/// </summary>
[HarmonyPatch(typeof(MinigameRewardDeliveryService), "OnEnable")]
internal static class RewardDeliverySignals
{
    private static readonly string[] Keys = { "MinigameRewardDeliveries" };

    private static void Postfix(MinigameRewardDeliveryService __instance)
    {
        __instance.Changed -= OnChanged;
        __instance.Changed += OnChanged;
    }

    private static void OnChanged() => MpSession.Instance?.NotifyLocalChange(hardware: false, Keys);
}
