using System.Collections.Generic;
using System.Linq;
using AIStartupSimulator.DataCenter.Interaction;
using AIStartupSimulator.DataCenter.Runtime.Systems;
using AIStartupSimulator.DataCenter.Shop;
using UnityEngine;

namespace AissMultiplayer.Testing.Facility;

/// <summary>
/// Builds a populated test facility next to the host player with the game's own factories: three
/// 24U racks full of GPUs (one slot left free), a 6U rack with one module, a 4U carrier chassis with
/// two seated GPUs, two GPUs on the floor, a loose module and a cooler. Every cell is checked with the
/// game's placement overlap test and logged. Idempotent: an existing facility is reused.
/// </summary>
internal static class FacilityBuilder
{
    public static readonly string[] MainRacks = { "mptest-rack-0", "mptest-rack-1", "mptest-rack-2" };
    public const string SmallRack = "mptest-rack6u";
    public const string Chassis = "mptest-chassis";
    private const float CellMeters = 1.4f;
    private const string TrayModule = "rack_module_gpu_2";

    /// <summary>A raycast hit further than this from the player's feet is a table or a rack top, not the floor.</summary>
    private const float FloorTolerance = 0.1f;
    private const int GridRows = 6;
    private const int GridHalfColumns = 4;

    private static readonly HashSet<Vector3> UsedCells = new();

    public static bool Exists() => TestProbe.Rack(MainRacks[0]) != null;

    /// <summary>Builds the facility; returns a one-line description for the log.</summary>
    public static string Build()
    {
        if (Exists())
        {
            return "facility already present";
        }

        var player = GameObject.FindWithTag("Player");
        AutoTest.Log($"facility: player={(player != null ? TestProbe.VectorText(player.transform.position) : "none")} cells={Cells().Count}");
        var gpus = 0;
        foreach (var id in MainRacks)
        {
            var rack = PlaceRack("rack_tier3", id);
            gpus += rack == null ? 0 : FillRack(rack, leaveLastFree: id == MainRacks[0]);
        }

        gpus += BuildSmallRack();
        gpus += BuildChassis();
        gpus += PlaceFreeGpu("gpu_tier1") + PlaceFreeGpu("gpu_tier2");
        PlaceLooseModule();
        PlaceCooler();
        HardwareRuntimeRegistry.NotifyChanged();
        var (cu, installed, _) = TestProbe.Compute();
        return $"racks={MainRacks.Count(id => TestProbe.Rack(id) != null)} gpusPlaced={gpus} totalCu={cu} installedGpus={installed}";
    }

    /// <summary>A rack of <paramref name="productId"/> on the next free cell, with a stable id.</summary>
    public static ServerRackUnit? PlaceRack(string productId, string rackId)
    {
        var placed = PlaceProduct(productId);
        var rack = placed != null ? placed.GetComponent<ServerRackUnit>() : null;
        if (rack == null)
        {
            AutoTest.Log($"facility: {productId} {rackId} could not be placed");
            return null;
        }

        rack.SetPersistentRackId(rackId);
        HardwareRuntimeRegistry.NotifyChanged();
        return rack;
    }

    public static GpuBoardInteractable? NewGpu(string prefabId)
    {
        var manager = HardwarePersistenceManager.Instance;
        var prefab = manager != null ? manager.LoadGpuPrefab(prefabId) : null;
        var created = prefab != null ? manager!.InstantiateRestoredGpu(prefab, prefabId) : null;
        return created != null ? created.GetComponent<GpuBoardInteractable>() : null;
    }

    /// <summary>First empty slot of a rack, or -1.</summary>
    public static int FreeSlot(ServerRackUnit rack)
    {
        for (var i = 0; i < rack.slots.Count; i++)
        {
            if (rack.GetSlotByIndex(i) != null && rack.GetOccupyingGpu(rack.GetSlotByIndex(i)) == null)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>Installs a new GPU into a free slot the way a load restores one; returns the GPU or null.</summary>
    public static GpuBoardInteractable? InstallGpu(ServerRackUnit rack, int slot, string prefabId)
    {
        var gpu = NewGpu(prefabId);
        if (gpu == null)
        {
            return null;
        }

        if (!rack.TryRestoreInstallAt(rack.GetSlotByIndex(slot), gpu))
        {
            Object.Destroy(gpu.gameObject);
            return null;
        }

        HardwarePersistenceManager.Instance?.FinalizeRestoredInstalledGpu(gpu, $"test:{rack.RackId}/{slot}");
        return gpu;
    }

    /// <summary>A free floor spot near the facility; the cell is reserved so the next call returns another one.</summary>
    public static Vector3 FreeSpot()
    {
        var free = Cells().Where(c => !UsedCells.Contains(c) && !Physics.CheckSphere(c + (Vector3.up * 0.6f), 0.4f, ~0, QueryTriggerInteraction.Ignore)).ToList();
        if (free.Count == 0)
        {
            // Out of floor: the player's spot is at least on the floor (never the world origin).
            var player = GameObject.FindWithTag("Player");
            AutoTest.Log("facility: no free floor cell left, using the player's position");
            return player != null ? player.transform.position + (player.transform.forward * 0.8f) : Vector3.zero;
        }

        UsedCells.Add(free[0]);
        return free[0];
    }

    /// <summary>Frees the used floor cell nearest to <paramref name="position"/> (an object placed there was removed).</summary>
    public static bool ReleaseCellNear(Vector3 position)
    {
        var cell = UsedCells.OrderBy(c => Vector3.Distance(new Vector3(c.x, position.y, c.z), position)).Cast<Vector3?>().FirstOrDefault();
        return cell != null && UsedCells.Remove(cell.Value);
    }

    /// <summary>Lays a GPU on the floor like a player putting it down.</summary>
    public static void LayDown(GpuBoardInteractable gpu, Vector3 position)
    {
        CommonBoardRuntimeFactory.EnsureInteractable(gpu.gameObject, gpu.DisplayName);
        gpu.transform.SetParent(null, worldPositionStays: true);
        gpu.SetLooseState(isLoose: true);
        gpu.SetVisualVisible(isVisible: true);
        Hardware.Incremental.Poses.Pin(gpu.transform, position + (Vector3.up * 0.05f), Quaternion.identity);
        HardwareRuntimeRegistry.NotifyChanged();
    }

    public static int FillRack(ServerRackUnit rack, bool leaveLastFree)
    {
        var installed = 0;
        var last = rack.slots.Count - 1;
        for (var i = 0; i < rack.slots.Count; i++)
        {
            if ((leaveLastFree && i == last) || rack.GetOccupyingGpu(rack.GetSlotByIndex(i)) != null)
            {
                continue;
            }

            installed += InstallGpu(rack, i, i % 2 == 0 ? "gpu_tier1" : "gpu_tier2") != null ? 1 : 0;
        }

        AutoTest.Log($"facility: {rack.RackId} slots={rack.slots.Count} gpus={installed}");
        return installed;
    }

    private static int BuildSmallRack()
    {
        var rack = PlaceRack("rack_6u", SmallRack);
        var bay = rack != null ? rack.GetUnitBayByIndex(0) : null;
        var module = bay != null ? ModularRackRuntimeFactory.CreateModule(TrayModule, "GpuTrayModule_01") : null;
        if (module == null || !rack!.TryInstallModule(bay, module))
        {
            AutoTest.Log("facility: the 6U rack module could not be installed");
            return 0;
        }

        return rack.slots.Count > 0 && InstallGpu(rack, 0, "gpu_tier1") != null ? 1 : 0;
    }

    private static int BuildChassis()
    {
        var placed = PlaceProduct("rack_tier1");
        var chassis = placed != null ? placed.GetComponent<ServerRackUnit>() : null;
        if (chassis == null)
        {
            return 0;
        }

        chassis.SetPersistentRackId(Chassis);
        var seated = 0;
        foreach (var mount in placed!.GetComponentsInChildren<CarrierMountSlot>(true).Where(m => m.InstalledCarrier != null && m.InstalledCarrier.BoardSlot != null).Take(2))
        {
            var gpu = NewGpu("gpu_tier1");
            var board = gpu != null ? CommonBoardRuntimeFactory.EnsureInteractable(gpu.gameObject, gpu.DisplayName) : null;
            if (board == null || !board.InstallInto(mount.InstalledCarrier.BoardSlot))
            {
                continue;
            }

            gpu!.SetLooseState(isLoose: false);
            seated++;
        }

        AutoTest.Log($"facility: chassis seated={seated}");
        return seated;
    }

    private static int PlaceFreeGpu(string prefabId)
    {
        var gpu = NewGpu(prefabId);
        if (gpu == null)
        {
            return 0;
        }

        LayDown(gpu, FreeSpot());
        return 1;
    }

    private static void PlaceLooseModule()
    {
        var module = ModularRackRuntimeFactory.CreateModule(TrayModule, "LooseRackModule");
        if (module == null)
        {
            return;
        }

        module.PlaceDown(FreeSpot() + (Vector3.up * 0.05f), Quaternion.identity);
    }

    private static void PlaceCooler()
    {
        if (PlaceProduct("cool_tier1") == null)
        {
            AutoTest.Log("facility: cooler could not be placed");
        }
    }

    /// <summary>Creates a product on the first cell where the game's overlap test lets it stand; logs the cell.</summary>
    private static GameObject? PlaceProduct(string productId)
    {
        var item = NovaMartDatabase.GetDefaultProducts().Find(p => p != null && p.id == productId);
        var player = GameObject.FindWithTag("Player");
        if (item == null || player == null)
        {
            return null;
        }

        var rotation = Quaternion.Euler(0f, player.transform.eulerAngles.y + 180f, 0f);
        foreach (var cell in Cells().Where(c => !UsedCells.Contains(c)))
        {
            if (!DeliveryService.ResolveOrCreate().TryCreateDirectPurchase(item, cell, rotation, out var created) || created == null)
            {
                return null;
            }

            var placeable = created.GetComponent<PlaceableObjectInteractable>();
            if (placeable != null && !StandOnFloor(placeable, cell))
            {
                Hardware.Incremental.Poses.Discard(created);
                UsedCells.Add(cell);
                continue;
            }

            UsedCells.Add(cell);
            placeable?.RefreshNavMeshObstacle();
            AutoTest.Log($"facility: {productId} at {TestProbe.VectorText(cell)}");
            return created;
        }

        return null;
    }

    /// <summary>
    /// Stands a placeable with its base on <paramref name="floor"/> the way the game's floor placement does
    /// (position = base + baseOffsetY - rotation * pivotOffset) and runs the game's overlap test with the box
    /// lifted by half the preview height, as <c>PlaceablePlacementValidator.CanPlace</c> does.
    /// </summary>
    private static bool StandOnFloor(PlaceableObjectInteractable placeable, Vector3 floor)
    {
        var rotation = placeable.transform.rotation;
        placeable.ApplyPlacement(floor + (Vector3.up * placeable.BaseOffsetY) - (rotation * placeable.pivotOffset), rotation);
        Physics.SyncTransforms();
        var probe = floor + (Vector3.up * Mathf.Max(0f, placeable.PreviewHeight * 0.5f));
        return !placeable.HasBlockingPlacementOverlap(probe, rotation, floor);
    }

    /// <summary>Floor cells (at the floor height under the player) on a 1.4 m grid in front of the host player, nearest first.</summary>
    /// <summary>
    /// The host's spawn in the new test game. The floor grid is laid out from it rather than from wherever the
    /// player stands when the facility is built (earlier scenarios move the player), so every run gets the same cells.
    /// </summary>
    private static (Vector3 Position, Vector3 Forward)? _anchor;

    public static void RememberAnchor()
    {
        var player = GameObject.FindWithTag("Player");
        _anchor = player == null ? null : (player.transform.position, player.transform.forward);
    }

    private static List<Vector3> Cells()
    {
        var player = GameObject.FindWithTag("Player");
        var (position, facing) = _anchor ?? (player != null ? (player.transform.position, player.transform.forward) : (Vector3.zero, Vector3.forward));
        if ((_anchor == null && player == null) || !Physics.Raycast(position + Vector3.up, Vector3.down, out var under, 3f, ~0, QueryTriggerInteraction.Ignore))
        {
            return new List<Vector3>();
        }

        var forward = Vector3.ProjectOnPlane(facing, Vector3.up).normalized;
        var right = Vector3.Cross(Vector3.up, forward);
        var origin = position + (forward * 3f);
        var cells = new List<Vector3>();
        for (var row = 0; row < GridRows; row++)
        {
            for (var column = -GridHalfColumns; column <= GridHalfColumns; column++)
            {
                var top = origin + (right * (column * CellMeters)) + (forward * (row * CellMeters)) + (Vector3.up * 2f);
                if (Physics.Raycast(top, Vector3.down, out var hit, 6f, ~0, QueryTriggerInteraction.Ignore) && Mathf.Abs(hit.point.y - under.point.y) < FloorTolerance)
                {
                    cells.Add(new Vector3(Mathf.Round(hit.point.x * 100f) / 100f, hit.point.y, Mathf.Round(hit.point.z * 100f) / 100f));
                }
            }
        }

        return cells.OrderBy(c => Vector3.Distance(c, origin)).ToList();
    }
}
