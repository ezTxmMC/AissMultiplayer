using System.Collections.Generic;
using System.Linq;
using AIStartupSimulator.DataCenter.Interaction;
using AIStartupSimulator.DataCenter.Runtime.Systems;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace AissMultiplayer.Hardware.Incremental;

/// <summary>
/// The live objects an incremental restore addresses, looked up once per restore: racks and shelves by
/// their stable ids, placeables by id or kind and position, loose GPUs by where they sit.
/// </summary>
internal sealed class SceneIndex
{
    /// <summary>A scene object must be this close to its saved position to count as that entry (the scene matches the baseline within 1 cm).</summary>
    private const float MatchMeters = 0.5f;

    private readonly Dictionary<string, ServerRackUnit> _racks = new();
    private readonly Dictionary<string, RustyShelfUnit> _shelves = new();
    private readonly List<PlaceableObjectInteractable> _placeables;
    private readonly List<(GpuBoardInteractable Gpu, JObject Entry)> _looseGpus;

    private SceneIndex(List<PlaceableObjectInteractable> placeables, List<(GpuBoardInteractable, JObject)> looseGpus)
    {
        _placeables = placeables;
        _looseGpus = looseGpus;
    }

    public static SceneIndex Build()
    {
        var placeables = Object.FindObjectsByType<PlaceableObjectInteractable>(FindObjectsInactive.Exclude)
            .Where(p => p != null && p.GetComponent<RackModule>() == null && !string.IsNullOrWhiteSpace(p.ProductId))
            .ToList();
        var index = new SceneIndex(placeables, LooseGpus());
        foreach (var rack in Object.FindObjectsByType<ServerRackUnit>(FindObjectsInactive.Exclude))
        {
            index.Register(rack);
        }

        foreach (var shelf in Object.FindObjectsByType<RustyShelfUnit>(FindObjectsInactive.Exclude))
        {
            index.Register(shelf);
        }

        return index;
    }

    public void Register(ServerRackUnit? rack)
    {
        if (rack != null && !string.IsNullOrWhiteSpace(rack.RackId))
        {
            _racks[rack.RackId] = rack;
        }
    }

    public void Register(RustyShelfUnit? shelf)
    {
        if (shelf != null && !string.IsNullOrWhiteSpace(shelf.ShelfId))
        {
            _shelves[shelf.ShelfId] = shelf;
        }
    }

    public ServerRackUnit? Rack(string id) => _racks.TryGetValue(id, out var rack) && rack != null ? rack : null;

    public RustyShelfUnit? Shelf(string id) => _shelves.TryGetValue(id, out var shelf) && shelf != null ? shelf : null;

    /// <summary>The placeable a saved entry describes, taken out of the index so it is matched only once.</summary>
    public PlaceableObjectInteractable? TakePlaceable(JObject entry)
    {
        var id = HardwareIdentity.PlaceableKey(entry);
        var found = id.Length > 0 ? ById(id) : Nearest(entry);
        if (found != null)
        {
            _placeables.Remove(found);
        }

        return found;
    }

    /// <summary>The loose GPU a saved entry describes (same location key and model; free ones also near the saved position).</summary>
    public GpuBoardInteractable? TakeLooseGpu(JObject entry)
    {
        var key = HardwareIdentity.LooseGpuKey(entry);
        var prefab = HardwareIdentity.Text(entry, "GpuPrefabId");
        var position = Poses.Position(entry);
        var best = -1;
        var bestDistance = float.MaxValue;
        for (var i = 0; i < _looseGpus.Count; i++)
        {
            var (gpu, scene) = _looseGpus[i];
            if (gpu == null || HardwareIdentity.LooseGpuKey(scene) != key || HardwareIdentity.Text(scene, "GpuPrefabId") != prefab)
            {
                continue;
            }

            var distance = key == HardwareIdentity.Free ? Vector3.Distance(gpu.transform.position, position) : 0f;
            if (distance <= MatchMeters && distance < bestDistance)
            {
                best = i;
                bestDistance = distance;
            }
        }

        if (best < 0)
        {
            return null;
        }

        var taken = _looseGpus[best].Gpu;
        _looseGpus.RemoveAt(best);
        return taken;
    }

    private PlaceableObjectInteractable? ById(string id)
    {
        var rack = Rack(id);
        if (rack != null)
        {
            return rack.GetComponent<PlaceableObjectInteractable>();
        }

        var shelf = Shelf(id);
        return shelf != null ? shelf.GetComponentInParent<PlaceableObjectInteractable>() : null;
    }

    private PlaceableObjectInteractable? Nearest(JObject entry)
    {
        var product = HardwareIdentity.Text(entry, "ProductId");
        var position = Poses.Position(entry);
        return _placeables
            .Where(p => p != null && p.ProductId == product && p.GetComponent<ServerRackUnit>() == null)
            .Select(p => (Placeable: p, Distance: Vector3.Distance(p.transform.position, position)))
            .Where(c => c.Distance <= MatchMeters)
            .OrderBy(c => c.Distance)
            .Select(c => c.Placeable)
            .FirstOrDefault();
    }

    /// <summary>Loose GPUs as the hardware capture would record them (carrier, workbench or free), with their location fields.</summary>
    private static List<(GpuBoardInteractable, JObject)> LooseGpus()
    {
        var result = new List<(GpuBoardInteractable, JObject)>();
        foreach (var gpu in Object.FindObjectsByType<GpuBoardInteractable>(FindObjectsInactive.Exclude))
        {
            if (gpu == null || gpu.IsCarried || gpu.IsPickupTransition || gpu.IsInstalledInRack || gpu.CurrentShelfSlot != null
                || gpu.GetComponentInParent<ShippingBoxController>() != null || string.IsNullOrWhiteSpace(gpu.GpuPrefabId))
            {
                continue;
            }

            result.Add((gpu, Describe(gpu)));
        }

        return result;
    }

    private static JObject Describe(GpuBoardInteractable gpu)
    {
        var board = gpu.GetComponent<CommonBoardInteractable>();
        var installed = board != null && board.IsInstalled;
        var carrier = installed ? board!.InstalledSlot.GetComponentInParent<CarrierAssemblyInteractable>() : null;
        var mount = carrier != null ? carrier.CurrentMount : null;
        var workbench = gpu.GetComponentInParent<GpuWorkbenchBoardSlot>();
        return new JObject
        {
            ["GpuPrefabId"] = gpu.GpuPrefabId,
            ["WorkbenchSlotPath"] = workbench != null ? HardwarePersistenceManager.BuildTransformPath(workbench.transform) : string.Empty,
            ["CarrierBoardSlotPath"] = installed ? HardwarePersistenceManager.BuildTransformPath(board!.InstalledSlot.transform) : string.Empty,
            ["CarrierPersistentId"] = CarrierIds.Recorded(carrier),
            ["CarrierMountSlotPath"] = mount != null ? HardwarePersistenceManager.BuildTransformPath(mount.transform) : string.Empty,
            ["CarrierOwnerModuleId"] = mount?.OwnerModule != null ? mount.OwnerModule.ModuleId : string.Empty,
            ["CarrierMountSlotId"] = mount != null ? mount.SlotId : string.Empty,
        };
    }
}
