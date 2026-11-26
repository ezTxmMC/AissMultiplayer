using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using AissMultiplayer.Players;
using AissMultiplayer.Session;
using AissMultiplayer.World;
using AIStartupSimulator.DataCenter.Interaction;
using AIStartupSimulator.DataCenter.Shop;
using AIStartupSimulator.DataCenter.World;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace AissMultiplayer.Testing;

/// <summary>Observations both test instances log and exchange: wallet, boxes, world version and hash, avatars, restores, inventory.</summary>
internal static class TestProbe
{
    public static MpSession Session => MpSession.Instance!;

    public static double Wallet() => MiningOperationController.Instance != null ? MiningOperationController.Instance.PreciseWalletBalance : double.NaN;

    public static double IntelligencePoints() => MiningOperationController.Instance != null ? MiningOperationController.Instance.IntelligencePoints : double.NaN;

    public static void AddIntelligencePoints(float amount, string who)
    {
        MiningOperationController.Instance?.AddIntelligencePoints(amount);
        AutoTest.Log($"{who} added {amount} IP -> {IntelligencePoints():0.00}");
    }

    /// <summary>
    /// Shared keys where a fresh capture of this machine's scene differs from the shared document it
    /// should show (host: the world; guest: its mirror), with a short diff each. Host-only simulation
    /// fields are skipped: the host advances them between commits.
    /// </summary>
    public static List<string> SceneDivergence()
    {
        var document = Session.Host != null ? Session.Host.World : Session.Client?.SyncedDocument;
        if (document == null || !GameWorld.IsReady)
        {
            return new List<string> { "no world" };
        }

        var scene = GameWorld.Capture(null, includeHardware: true);
        var result = new List<string>();
        // A host update received this frame or last is restored on the next frames (guest: capture, then restore,
        // then settle); those keys are in flight, not divergent. Every other key must match.
        var inFlight = Session.Client != null
            ? new HashSet<string>(Session.Replica.PendingKeys.Concat(Session.Replica.SettlingKeys), StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in document.Properties().Where(p => WorldKeys.IsShared(p.Name)))
        {
            var key = property.Name;
            if (inFlight.Contains(key) || WorldCanon.Equal(scene[key], property.Value, key, WorldRules.Guest))
            {
                continue;
            }

            result.Add($"{key}: {SharedDoc.Describe(JsonPatch.Diff(property.Value, scene[key], key, WorldRules.Guest), 6000)}");
        }

        return result;
    }

    public static int SceneBoxes() => UnityEngine.Object.FindObjectsByType<ShippingBoxController>(FindObjectsInactive.Exclude).Length;

    /// <summary>Boxes in the shared document: the host's authoritative world or the guest's mirror of it.</summary>
    public static int DocumentBoxes()
    {
        var layout = Session.Host != null ? Session.Host.World[WorldKeys.Hardware] : Session.Client?.SyncedValue(WorldKeys.Hardware);
        return (layout?["ShippingBoxes"] as JArray)?.Count ?? -1;
    }

    public static long Version() => Session.Host?.Version ?? Session.Client?.Version ?? 0;

    public static string WorldHash() => Session.Host?.WorldHash() ?? Session.Client?.SyncedHash() ?? "-";

    public static int Avatars() => UnityEngine.Object.FindObjectsByType<RemoteAvatar>(FindObjectsInactive.Exclude).Length;

    public static int Restores() => Session.Replica.RestoreCount;

    /// <summary>Host: conflicted or refused guest edits so far (-1 on a guest).</summary>
    public static int HostRejections() => Session.Host?.Rejections ?? -1;

    public static string HardwareCounters()
    {
        var replica = Session.Replica;
        return $"inc={replica.IncrementalHardwareRestores} full={replica.FullHardwareRestores} fallbacks={replica.IncrementalFallbacks} last=[{Hardware.Incremental.HardwareApply.LastSummary}]";
    }

    /// <summary>Compute the facility offers and what is allocated: (total CU, installed GPUs, allocated CU).</summary>
    public static (int Cu, int Gpus, float Allocated) Compute()
    {
        var mining = MiningOperationController.Instance;
        mining?.EnsureHardwareTelemetryCurrent();
        var resources = CUResourceManager.Instance;
        return (mining?.TotalComputeUnits ?? -1, mining?.InstalledGpuCount ?? -1, resources != null ? resources.GetTotalAllocatedCU() : -1f);
    }

    public static ServerRackUnit? Rack(string id) =>
        UnityEngine.Object.FindObjectsByType<ServerRackUnit>(FindObjectsInactive.Exclude).FirstOrDefault(r => r != null && r.RackId == id);

    /// <summary>GPU objects a rack holds (reference identity proves an untouched rack kept them).</summary>
    public static List<GpuBoardInteractable> RackGpus(string id)
    {
        var gpus = new List<GpuBoardInteractable>();
        Rack(id)?.CollectInstalledGpus(gpus);
        return gpus;
    }

    /// <summary>Free GPUs lying in the world (not in a rack, shelf, carrier, case or hand).</summary>
    public static List<GpuBoardInteractable> FreeGpus() =>
        UnityEngine.Object.FindObjectsByType<GpuBoardInteractable>(FindObjectsInactive.Exclude)
            .Where(g => g != null && !g.IsCarried && !g.IsInstalledInRack && g.CurrentShelfSlot == null && g.GetComponentInParent<ShippingBoxController>() == null
                && (g.GetComponent<CommonBoardInteractable>() == null || !g.GetComponent<CommonBoardInteractable>().IsInstalled) && g.GetComponentInParent<GpuWorkbenchBoardSlot>() == null)
            .ToList();

    public static string Daily()
    {
        var m = MiningOperationController.Instance;
        return m == null ? "-" : $"rev={Num(m.DailyRevenueAccumulated)}|power={Num(m.DailyPowerCostAccumulated)}|hw={Num(m.DailyHardwareExpenses)}|pending={m.HasPendingDailySettlement}";
    }

    public static int HardwareRestores() => Session.Replica.HardwareRestoreCount;

    public static bool Quiet() => !Session.Replica.HasPendingTarget && !Session.Replica.IsSettling && !Session.Replica.HardwareJobActive && (Session.Client?.PendingPatches ?? 0) == 0;

    public static string InventoryHash()
    {
        if (!GameWorld.IsReady)
        {
            return "-";
        }

        var inventory = GameWorld.CaptureKeys(new[] { WorldKeys.Inventory })[WorldKeys.Inventory];
        return inventory == null ? "-" : JsonPatch.Hash(inventory);
    }

    public static string Describe()
    {
        var clock = GameTimeManager.Instance;
        var replica = Session.Replica;
        var avatars = UnityEngine.Object.FindObjectsByType<RemoteAvatar>(FindObjectsInactive.Exclude)
            .Select(a => $"{a.PlayerId}@{a.transform.position.x:0.0},{a.transform.position.z:0.0}");
        var time = clock != null ? $"D{clock.CurrentDay} {clock.CurrentHour:0.00}h" : "-";
        var npcs = Session.Client?.NpcProxyCount ?? Npc.NpcFrame.CountActive();
        return $"state role={Session.Role} v={Version()} wallet={Wallet():0.00} time={time} boxes={SceneBoxes()} docBoxes={DocumentBoxes()} npcs={npcs} " +
            $"avatars=[{string.Join(" ", avatars)}] restores={replica.RestoreCount} hwRestores={replica.HardwareRestoreCount} " +
            $"captures={replica.CaptureCount} restoreMs={replica.LastRestoreMs:0.0} captureMs={replica.LastCaptureMs:0.0} slowestCapture={GameWorld.SlowestCapture} pending={replica.HasPendingTarget} " +
            $"hw[{HardwareCounters()}] {AissMultiplayer.Session.SyncCost.Describe()} commands={Commands.GuestCommands.Sent}/{Commands.GuestCommands.Failures}";
    }

    /// <summary>Delivers one physical product (index into the deliverable catalogue) and returns how many boxes appeared.</summary>
    public static int Deliver(int productIndex, string who)
    {
        var products = NovaMartDatabase.GetDefaultProducts()
            .Where(p => p.deliveryMode != DeliveryMode.InstantDigital && DeliveryService.CanDeliverProduct(p))
            .ToList();
        if (products.Count == 0)
        {
            AutoTest.Log($"{who} delivery skipped: no deliverable product");
            return 0;
        }

        var product = products[productIndex % products.Count];
        var before = SceneBoxes();
        try
        {
            DeliveryService.Instance.DeliverItems(new List<ProductItem> { product });
        }
        catch (Exception ex)
        {
            AutoTest.Log($"{who} delivery failed: {ex.Message}");
            return 0;
        }

        var created = SceneBoxes() - before;
        AutoTest.Log($"{who} delivered {product.id}: {created} box(es)");
        return created;
    }

    public static bool Spend(float amount, string who)
    {
        var mining = MiningOperationController.Instance;
        var before = Wallet();
        var ok = mining != null && mining.SpendMoney(amount);
        AutoTest.Log($"{who} spent {amount} ok={ok} wallet {before:0.00} -> {Wallet():0.00}");
        return ok;
    }

    public static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);

    public static string VectorText(Vector3 v) => $"{Num3(v.x)},{Num3(v.y)},{Num3(v.z)}";

    public static Vector3? ParseVector(string? text)
    {
        var parts = (text ?? string.Empty).Split(',');
        if (parts.Length != 3)
        {
            return null;
        }

        var values = parts.Select(ParseNum).ToArray();
        if (values.Any(double.IsNaN))
        {
            return null;
        }

        return new Vector3((float)values[0], (float)values[1], (float)values[2]);
    }

    /// <summary>Distance from <paramref name="point"/> to the closest shipping box in the scene (infinity when none or no point).</summary>
    public static float NearestBoxDistance(Vector3? point) =>
        point == null
            ? float.PositiveInfinity
            : UnityEngine.Object.FindObjectsByType<ShippingBoxController>(FindObjectsInactive.Exclude)
                .Select(b => Vector3.Distance(b.transform.position, point.Value))
                .DefaultIfEmpty(float.PositiveInfinity)
                .Min();

    private static string Num3(float value) => value.ToString("0.000", CultureInfo.InvariantCulture);

    public static string Num(double value) => value.ToString("0.00", CultureInfo.InvariantCulture);

    public static double ParseNum(string? text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : double.NaN;

    public static int ParseInt(string? text) => int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : -1;
}
