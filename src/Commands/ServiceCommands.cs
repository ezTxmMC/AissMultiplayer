using System;
using System.Collections.Generic;
using System.Linq;
using AIStartupSimulator.DataCenter.Economy;
using AIStartupSimulator.DataCenter.Runtime.World;
using HarmonyLib;
using Newtonsoft.Json.Linq;

namespace AissMultiplayer.Commands;

/// <summary>
/// AI service settings (plans, prices, suspension, features, models, GPU lanes) are edited on the host.
/// Merging them as state cannot work while the host simulates: subscribers and revenue move every hour,
/// and restoring the services participant resets the hourly timers. Toggles carry the wanted value,
/// so a duplicated or late command cannot flip a setting back.
/// </summary>
[HarmonyPatch]
internal static class ServiceCommands
{
    private const float MaxPrice = 1_000_000f;
    private static readonly string[] Keys = { "Services", "BillboardAdvertisements" };

    public static readonly string[] DependsOn = { "Services", "BillboardAdvertisements", "ModelRecords", "WalletBalance" };
    private static readonly string[] BillboardKeys = { "Services", "BillboardAdvertisements", "WalletBalance", "DailyAdvertisingExpenses" };

    public static IEnumerable<(string Verb, Func<JObject, CommandOutcome> Handler)> Handlers()
    {
        yield return ("svc.planEnabled", args => Edit(args, (m, id) => m.SetPlanEnabled(id, Plan(args), CommandArgs.Flag(args, "on"))));
        yield return ("svc.planPrice", args => Edit(args, (m, id) => m.SetPlanPrice(id, Plan(args), CommandArgs.Number(args, "price", 0f, MaxPrice))));
        yield return ("svc.servicePrice", args => Edit(args, (m, id) => m.SetServicePrice(id, CommandArgs.Number(args, "price", 0f, MaxPrice))));
        yield return ("svc.freeAds", args => Edit(args, (m, id) => m.SetFreePlanExternalAds(id, CommandArgs.Flag(args, "on"))));
        yield return ("svc.suspended", args => Edit(args, (m, id) => SetSuspended(m, id, CommandArgs.Flag(args, "on"))));
        yield return ("svc.gpu", args => Edit(args, (m, id) => m.SetGpuAllocation(id, CommandArgs.Integer(args, "amount", 0, 100_000))));
        yield return ("svc.featureSlot", args => Edit(args, (m, id) => m.ConfigureFeatureSlot(id, CommandArgs.Integer(args, "slot", 0, 64), CommandArgs.Enum<AIServiceType>(args, "type"))));
        yield return ("svc.featureModel", args => Edit(args, (m, id) => SetFeatureModel(m, id, args)));
        yield return ("svc.assignModel", args => Edit(args, (m, id) => m.AssignModelToService(id, CommandArgs.Text(args, "runId"), CommandArgs.Text(args, "name"),
            CommandArgs.Number(args, "ip", 0f), CommandArgs.Enum<AIServiceType>(args, "type"))));
        yield return ("svc.billboard", StartBillboard);
    }

    /// <summary>The campaign is host simulation (a host-only list) and is paid from the shared wallet, so the host runs the purchase.</summary>
    private static CommandOutcome StartBillboard(JObject args)
    {
        var manager = ServiceManager.Instance;
        if (manager == null)
        {
            return CommandOutcome.Fail("the host has no service manager");
        }

        var result = manager.TryStartBillboardCampaign(CommandArgs.Text(args, "board"), CommandArgs.Text(args, "id"), CommandArgs.Integer(args, "days", 1, 365));
        if (result != BillboardAdvertisingStartResult.Success)
        {
            return CommandOutcome.Fail($"billboard campaign not started: {result}");
        }

        return new CommandOutcome(true, "billboard campaign started", BillboardKeys);
    }

    private static AIServicePlanType Plan(JObject args) => CommandArgs.Enum<AIServicePlanType>(args, "plan");

    private static CommandOutcome Edit(JObject args, Action<ServiceManager, string> edit)
    {
        var manager = ServiceManager.Instance;
        if (manager == null)
        {
            return CommandOutcome.Fail("the host has no service manager");
        }

        var id = CommandArgs.Text(args, "id");
        if (manager.FindService(id) == null)
        {
            return CommandOutcome.Fail($"service '{id}' does not exist on the host");
        }

        edit(manager, id);
        return new CommandOutcome(true, $"service {id} updated", Keys);
    }

    private static void SetSuspended(ServiceManager manager, string id, bool suspended)
    {
        var service = manager.FindService(id);
        if (service != null && (service.status == AIServiceStatus.Suspended) != suspended)
        {
            manager.ToggleSuspension(id);
        }
    }

    private static void SetFeatureModel(ServiceManager manager, string id, JObject args)
    {
        manager.SetPlanFeatureModel(id, Plan(args), CommandArgs.Integer(args, "slot", 0, 64), CommandArgs.Text(args, "modelId"), CommandArgs.Text(args, "modelName"),
            CommandArgs.Number(args, "paramsB", 0f), CommandArgs.Number(args, "performance", 0f), CommandArgs.Number(args, "cu", 0f), CommandArgs.Number(args, "vram", 0f));
    }

    private static bool Forward(string verb, JObject args) => GuestCommands.TryForward(verb, args);

    [HarmonyPatch(typeof(ServiceManager), nameof(ServiceManager.SetPlanEnabled))]
    [HarmonyPrefix]
    private static bool GuestPlanEnabled(string serviceId, AIServicePlanType planType, bool enabled) =>
        !Forward("svc.planEnabled", new JObject { ["id"] = serviceId, ["plan"] = (int)planType, ["on"] = enabled });

    [HarmonyPatch(typeof(ServiceManager), nameof(ServiceManager.SetPlanPrice))]
    [HarmonyPrefix]
    private static bool GuestPlanPrice(string serviceId, AIServicePlanType planType, float pricePerDay) =>
        !Forward("svc.planPrice", new JObject { ["id"] = serviceId, ["plan"] = (int)planType, ["price"] = pricePerDay });

    [HarmonyPatch(typeof(ServiceManager), nameof(ServiceManager.SetServicePrice))]
    [HarmonyPrefix]
    private static bool GuestServicePrice(string serviceId, float price) =>
        !Forward("svc.servicePrice", new JObject { ["id"] = serviceId, ["price"] = price });

    [HarmonyPatch(typeof(ServiceManager), nameof(ServiceManager.SetFreePlanExternalAds))]
    [HarmonyPrefix]
    private static bool GuestFreeAds(string serviceId, bool enabled) =>
        !Forward("svc.freeAds", new JObject { ["id"] = serviceId, ["on"] = enabled });

    /// <summary>A toggle is sent as the state the guest saw it flip to.</summary>
    [HarmonyPatch(typeof(ServiceManager), nameof(ServiceManager.ToggleSuspension))]
    [HarmonyPrefix]
    private static bool GuestSuspension(ServiceManager __instance, string serviceId)
    {
        var service = __instance.FindService(serviceId);
        var wanted = service == null || service.status != AIServiceStatus.Suspended;
        return !Forward("svc.suspended", new JObject { ["id"] = serviceId, ["on"] = wanted });
    }

    [HarmonyPatch(typeof(ServiceManager), nameof(ServiceManager.SetGpuAllocation))]
    [HarmonyPrefix]
    private static bool GuestGpu(string serviceId, int amount) =>
        !Forward("svc.gpu", new JObject { ["id"] = serviceId, ["amount"] = amount });

    [HarmonyPatch(typeof(ServiceManager), nameof(ServiceManager.ConfigureFeatureSlot))]
    [HarmonyPrefix]
    private static bool GuestFeatureSlot(string serviceId, int slotIndex, AIServiceType featureType, ref bool __result)
    {
        if (!Forward("svc.featureSlot", new JObject { ["id"] = serviceId, ["slot"] = slotIndex, ["type"] = (int)featureType }))
        {
            return true;
        }

        __result = true;
        return false;
    }

    [HarmonyPatch(typeof(ServiceManager), nameof(ServiceManager.SetPlanFeatureModel))]
    [HarmonyPrefix]
    private static bool GuestFeatureModel(string serviceId, AIServicePlanType planType, int slotIndex, string modelId, string modelName, float modelParamsB,
        float performanceScore, float requiredCu, float requiredVramGb, ref bool __result)
    {
        var args = new JObject
        {
            ["id"] = serviceId, ["plan"] = (int)planType, ["slot"] = slotIndex, ["modelId"] = modelId ?? string.Empty, ["modelName"] = modelName ?? string.Empty,
            ["paramsB"] = modelParamsB, ["performance"] = performanceScore, ["cu"] = requiredCu, ["vram"] = requiredVramGb,
        };
        if (!Forward("svc.featureModel", args))
        {
            return true;
        }

        __result = true;
        return false;
    }

    [HarmonyPatch(typeof(ServiceManager), nameof(ServiceManager.AssignModelToService))]
    [HarmonyPrefix]
    private static bool GuestAssignModel(string serviceId, string modelRunId, string modelName, float ip, AIServiceType modelType) =>
        !Forward("svc.assignModel", new JObject { ["id"] = serviceId, ["runId"] = modelRunId ?? string.Empty, ["name"] = modelName ?? string.Empty, ["ip"] = ip, ["type"] = (int)modelType });

    private const string BillboardQueued = "Sent to the host - waiting for its confirmation...";

    /// <summary>Board whose campaign this guest just sent (its panel then shows "queued", not "started").</summary>
    private static string? _sentBoard;

    /// <summary>
    /// The guest's panel shows that the campaign is queued on the host; once the host answers it shows the host's
    /// outcome (started, or why not). Nothing is claimed before the host confirmed it.
    /// </summary>
    [HarmonyPatch(typeof(ServiceManager), nameof(ServiceManager.TryStartBillboardCampaign))]
    [HarmonyPrefix]
    private static bool GuestBillboard(string boardId, string serviceId, int days, ref BillboardAdvertisingStartResult __result)
    {
        var board = boardId ?? string.Empty;
        if (!GuestCommands.TryForward("svc.billboard", new JObject { ["board"] = board, ["id"] = serviceId ?? string.Empty, ["days"] = days }, (ok, message) => BillboardAnswered(board, ok, message), "billboard campaign queued on the host"))
        {
            return true;
        }

        _sentBoard = board;
        __result = BillboardAdvertisingStartResult.Success;
        return false;
    }

    [HarmonyPatch(typeof(ParkAdvertisingBillboard), nameof(ParkAdvertisingBillboard.StartAdvertising))]
    [HarmonyPostfix]
    private static void ShowQueued(ParkAdvertisingBillboard __instance)
    {
        if (_sentBoard == null || _sentBoard != __instance.billboardId)
        {
            return;
        }

        _sentBoard = null;
        __instance.feedbackKey = BillboardQueued;
        if (__instance.IsPanelOpen)
        {
            __instance.RefreshPanel();
        }
    }

    private static void BillboardAnswered(string board, bool ok, string message)
    {
        foreach (var billboard in UnityEngine.Object.FindObjectsByType<ParkAdvertisingBillboard>(UnityEngine.FindObjectsInactive.Include))
        {
            if (billboard == null || billboard.billboardId != board)
            {
                continue;
            }

            billboard.feedbackKey = ok ? "PARK_AD_STARTED" : $"Host: {message}";
            if (billboard.IsPanelOpen)
            {
                billboard.RefreshPanel();
            }

            billboard.RefreshDisplay();
        }
    }

    /// <summary>First service with plans (tests).</summary>
    public static AIServiceData? FirstService() => ServiceManager.Instance?.services?.FirstOrDefault(s => s?.plans != null && s.plans.Count > 0);
}
