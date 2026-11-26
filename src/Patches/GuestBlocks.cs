using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using AissMultiplayer.Commands;
using AissMultiplayer.Session;
using AIStartupSimulator.DataCenter.Interaction;
using AIStartupSimulator.DataCenter.Runtime.Computer;
using AIStartupSimulator.DataCenter.Runtime.World;
using HarmonyLib;

namespace AissMultiplayer.Patches;

/// <summary>
/// Guest actions that cannot run on the host yet and would otherwise appear to work locally and be lost.
/// Each is refused on the guest with an in-game notice (see <see cref="GuestNotice"/>), at the first step of
/// the action, so a guest never ends up half-way (holding a customer's bag it cannot hand over).
/// </summary>
[HarmonyPatch]
internal static class GuestReceptionBlock
{
    public const string Notice = "Reception drive bags are handled by the host in multiplayer for now (customers are the host's NPCs); ask the host to take this one.";

    /// <summary>
    /// The save models a carried bag as one global flag that the game restores into whoever's hands are local, so a
    /// guest carrying a bag would move it into the host's hands and back. Pick-up, return, the bays, the USB shelf
    /// and the counter hand-over are all blocked for guests.
    /// </summary>
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(ReceptionDriveBagInteractable), nameof(ReceptionDriveBagInteractable.Interact));
        yield return AccessTools.Method(typeof(ReceptionDriveBagReturnInteractable), nameof(ReceptionDriveBagReturnInteractable.Interact));
        yield return AccessTools.Method(typeof(ReceptionDriveBaySlotInteractable), nameof(ReceptionDriveBaySlotInteractable.Interact));
        yield return AccessTools.Method(typeof(ReceptionDriveBaySurfaceInteractable), nameof(ReceptionDriveBaySurfaceInteractable.Interact));
        yield return AccessTools.Method(typeof(UsbPickupShelfRuntime), nameof(UsbPickupShelfRuntime.Interact));
        yield return AccessTools.Method(typeof(ReceptionPickupPad), nameof(ReceptionPickupPad.Interact));
    }

    private static bool Prefix() => !GuestNotice.Blocked("reception", Notice);
}

/// <summary>Safety net behind the interactables: the hand-over pays a job reward, which is host simulation.</summary>
[HarmonyPatch(typeof(ServiceCounterRuntime), nameof(ServiceCounterRuntime.TryPlacePickupBag))]
internal static class GuestReceptionNotice
{
    private static bool Prefix(ref bool __result)
    {
        if (!GuestNotice.Blocked("reception", GuestReceptionBlock.Notice))
        {
            return true;
        }

        __result = false;
        return false;
    }
}

/// <summary>A bag the host carries stays a non-pickable visual on a guest instead of being put into the guest's hands.</summary>
[HarmonyPatch(typeof(ReceptionDriveBagArea), nameof(ReceptionDriveBagArea.RestoreCarriedBag))]
internal static class GuestKeepsHostCarriedBag
{
    private static bool Prefix(ReceptionDriveBagArea __instance)
    {
        if (!MpSession.IsClient)
        {
            return true;
        }

        __instance.needsCarryRestore = false;
        return false;
    }
}

/// <summary>Drive mounting and reading are host-only job state; they are reachable only through the blocked bays.</summary>
[HarmonyPatch]
internal static class GuestDriveIoBlock
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(ComputeJobManager), nameof(ComputeJobManager.SetSataDriveJobMounted));
        yield return AccessTools.Method(typeof(ComputeJobManager), nameof(ComputeJobManager.BeginSataDriveRead));
    }

    private static bool Prefix(ref bool __result)
    {
        if (!GuestCommands.ShouldForward || !GuestNotice.Blocked("reception", GuestReceptionBlock.Notice))
        {
            return true;
        }

        __result = false;
        return false;
    }
}

/// <summary>
/// Legacy ModernOS pages that write host simulation directly (and are reachable only through the DreamOS
/// compatibility layer): blocked on guests with a pointer to the page that works.
/// </summary>
[HarmonyPatch]
internal static class GuestLegacyAppBlock
{
    private static readonly Dictionary<MethodBase, string> Notices = new();

    private static IEnumerable<MethodBase> TargetMethods()
    {
        foreach (var (type, name, notice) in new[]
        {
            (typeof(ServicesAppRuntimeBridge), nameof(ServicesAppRuntimeBridge.SyncService), "The legacy Services app is not available to guests; use the AI Services site (its changes run on the host)."),
            (typeof(AiStudioAppController), nameof(AiStudioAppController.StartTraining), "The legacy AI Studio is not available to guests; train in the DreamOS AI Lab (it runs on the host)."),
            (typeof(DataVaultAppController), nameof(DataVaultAppController.StartRefining), "The dataset refinery runs only on the host in multiplayer."),
            (typeof(ContractsAppController), nameof(ContractsAppController.AcceptSelectedContract), "Legacy mock contracts are not available in multiplayer."),
            (typeof(ContractsAppController), nameof(ContractsAppController.ToggleSelectedContractProgress), "Legacy mock contracts are not available in multiplayer."),
            (typeof(ContractsAppController), nameof(ContractsAppController.CompleteSelectedContract), "Legacy mock contracts are not available in multiplayer."),
        })
        {
            var method = AccessTools.GetDeclaredMethods(type).FirstOrDefault(m => m.Name == name);
            if (method == null)
            {
                Plugin.Log.LogError($"guest block target missing: {type.Name}.{name}");
                continue;
            }

            Notices[method] = notice;
            yield return method;
        }
    }

    private static bool Prefix(MethodBase __originalMethod) => !GuestNotice.Blocked(__originalMethod.Name, Notices.TryGetValue(__originalMethod, out var notice) ? notice : "not available to guests");
}

/// <summary>
/// Dataset processing in the DreamOS AI Lab runs on the game clock and the compute pool, both of which only
/// advance on the host; on a guest it would start, reserve compute locally and never finish. Blocked on guests
/// with a notice until it runs on the host as a command.
/// </summary>
[HarmonyPatch]
internal static class GuestDatasetProcessingBlock
{
    public const string Notice = "Dataset processing runs only on the host in multiplayer: ask the host to start it in the AI Lab.";

    public static int Blocked { get; private set; }

    [HarmonyPatch(typeof(AutomataDreamOsAiLabApp), nameof(AutomataDreamOsAiLabApp.ProcessCollection))]
    [HarmonyPrefix]
    private static bool BeforeProcessCollection(ref System.Collections.IEnumerator __result)
    {
        if (!GuestNotice.Blocked("dataset-processing", Notice))
        {
            return true;
        }

        Blocked++;
        __result = Enumerable.Empty<object>().GetEnumerator();
        return false;
    }

    /// <summary>Safety net behind the lab page: the conversion itself moves host-simulated dataset packs.</summary>
    [HarmonyPatch(typeof(AIStartupSimulator.DataCenter.Interaction.MiningOperationController), nameof(AIStartupSimulator.DataCenter.Interaction.MiningOperationController.TryProcessDatasetProfile))]
    [HarmonyPrefix]
    private static bool BeforeProcessProfile(ref bool __result)
    {
        if (!GuestCommands.ShouldForward || !GuestNotice.Blocked("dataset-processing", Notice))
        {
            return true;
        }

        Blocked++;
        __result = false;
        return false;
    }
}
