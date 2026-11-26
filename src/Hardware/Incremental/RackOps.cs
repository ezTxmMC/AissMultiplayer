using System.Collections.Generic;
using AIStartupSimulator.DataCenter.Interaction;
using AIStartupSimulator.DataCenter.Runtime.Systems;
using Newtonsoft.Json.Linq;

namespace AissMultiplayer.Hardware.Incremental;

/// <summary>
/// Single GPU slots of racks and shelves, and the per-rack rebuild for module changes. Nothing outside
/// the touched slot or rack is visited, so other racks keep their open doors, trays and GPU objects.
/// </summary>
internal static class RackOps
{
    /// <summary>Takes the GPU out of its rack slot into the pool. The player-facing removal refuses a closed tray; a restore must not.</summary>
    public static string? RemoveGpu(SceneIndex index, string rackId, JObject entry, GpuPool pool)
    {
        var rack = index.Rack(rackId);
        var slot = rack != null ? Slot(rack, entry) : null;
        if (slot == null)
        {
            return $"rack {rackId} has no slot {HardwareIdentity.RackGpuKey(entry)}";
        }

        var gpu = rack!.GetOccupyingGpu(slot);
        if (gpu == null)
        {
            // Already empty: the target state holds.
            return null;
        }

        if (gpu.GpuPrefabId != HardwareIdentity.Text(entry, "GpuPrefabId"))
        {
            return $"rack {rackId} slot {HardwareIdentity.RackGpuKey(entry)} holds {gpu.GpuPrefabId}, not {HardwareIdentity.Text(entry, "GpuPrefabId")}";
        }

        if (!ForceRemove(rack!, gpu))
        {
            return $"rack {rackId} has no allocation for its GPU in {HardwareIdentity.RackGpuKey(entry)}";
        }

        pool.Put(gpu);
        return null;
    }

    /// <summary>
    /// Seats one GPU in its rack slot. The game's finalize (visual refresh and its debug log, about as costly as the
    /// install itself) is queued in <paramref name="finalize"/> for the job's next step, so one frame never pays both.
    /// </summary>
    public static string? AddGpu(SceneIndex index, string rackId, JObject entry, GpuPool pool, List<(GpuBoardInteractable Gpu, string Location)> finalize)
    {
        var rack = index.Rack(rackId);
        var slot = rack != null ? Slot(rack, entry) : null;
        if (slot == null)
        {
            return $"rack {rackId} has no slot {HardwareIdentity.RackGpuKey(entry)}";
        }

        var prefab = HardwareIdentity.Text(entry, "GpuPrefabId");
        var seated = rack!.GetOccupyingGpu(slot);
        if (seated != null)
        {
            // Already there (a repair, or the same edit arrived twice): success when it is the right model.
            return seated.GpuPrefabId == prefab ? null : $"rack {rackId} slot {HardwareIdentity.RackGpuKey(entry)} is taken by {seated.GpuPrefabId}";
        }

        // Without its visual: the seat decides whether it shows (rack-hidden carriers never need one), and the
        // visual then comes from the job's prewarmed pool.
        var gpu = pool.TakeOrCreate(prefab, createVisuals: false);
        if (gpu == null)
        {
            return $"GPU {prefab} could not be created";
        }

        if (!rack.TryRestoreInstallAt(slot, gpu))
        {
            pool.Return(gpu);
            return $"GPU {prefab} does not fit rack {rackId} slot {HardwareIdentity.RackGpuKey(entry)}";
        }

        finalize.Add((gpu, $"rack:{rackId}/slot:{HardwareIdentity.RackGpuKey(entry)}"));
        return null;
    }

    /// <summary>
    /// Recreates one rack's modules, sockets and GPUs with the game's own per-rack restore. The front door
    /// keeps its state; this rack's trays reset, which only a module change can cause.
    /// </summary>
    public static string? Rebuild(SceneIndex index, string rackId, JObject entry)
    {
        var rack = index.Rack(rackId);
        var manager = HardwarePersistenceManager.Instance;
        if (rack == null || manager == null)
        {
            return $"rack {rackId} is not in the scene";
        }

        var doorOpen = rack.IsFrontDoorOpen;
        ClearRack(rack);
        var scratch = new GameSaveData { HardwareLayout = new HardwareSaveData() };
        scratch.HardwareLayout.Racks.Add(Poses.Record<RackSaveData>(entry));
        manager.deferredRestoreHadFailures = false;
        manager.deferredRestoreFailureReason = null;
        manager.RestoreRackHardwareLayout(scratch, new[] { rack });
        if (doorOpen && rack.FrontDoor != null && rack.FrontDoor.TrySetOpen(true, out _))
        {
            rack.FrontDoor.CompleteMotionImmediate();
        }

        return manager.deferredRestoreHadFailures ? $"rack {rackId}: {manager.deferredRestoreFailureReason}" : null;
    }

    public static string? RemoveShelfGpu(SceneIndex index, string shelfId, JObject entry, GpuPool pool)
    {
        var slot = index.Shelf(shelfId)?.GetSlotByIndex(HardwareIdentity.Int(entry, "StartSlotIndex"));
        if (slot != null && slot.InstalledGpu == null)
        {
            return null;
        }

        if (slot == null || slot.InstalledGpu == null || slot.InstalledGpu.GpuPrefabId != HardwareIdentity.Text(entry, "GpuPrefabId"))
        {
            return $"shelf {shelfId} slot {HardwareIdentity.ShelfGpuKey(entry)} does not hold {HardwareIdentity.Text(entry, "GpuPrefabId")}";
        }

        var gpu = slot.TryRemove();
        if (gpu == null)
        {
            return $"shelf {shelfId} slot {HardwareIdentity.ShelfGpuKey(entry)} would not release its GPU";
        }

        pool.Put(gpu);
        return null;
    }

    public static string? AddShelfGpu(SceneIndex index, string shelfId, JObject entry, GpuPool pool, List<(GpuBoardInteractable Gpu, string Location)> finalize)
    {
        var shelf = index.Shelf(shelfId);
        var slot = shelf?.GetSlotByIndex(HardwareIdentity.Int(entry, "StartSlotIndex"));
        if (slot == null)
        {
            return $"shelf {shelfId} has no slot {HardwareIdentity.ShelfGpuKey(entry)}";
        }

        var prefab = HardwareIdentity.Text(entry, "GpuPrefabId");
        if (slot.InstalledGpu != null)
        {
            return slot.InstalledGpu.GpuPrefabId == prefab ? null : $"shelf {shelfId} slot {HardwareIdentity.ShelfGpuKey(entry)} is taken by {slot.InstalledGpu.GpuPrefabId}";
        }

        var gpu = pool.TakeOrCreate(prefab, createVisuals: false);
        if (gpu == null)
        {
            return $"GPU {prefab} could not be created";
        }

        if (!slot.TryRestoreInstall(gpu))
        {
            pool.Return(gpu);
            return $"GPU {prefab} does not fit shelf {shelfId} slot {HardwareIdentity.ShelfGpuKey(entry)}";
        }

        finalize.Add((gpu, $"shelf:{shelfId}/slot:{HardwareIdentity.ShelfGpuKey(entry)}"));
        shelf!.NotifyChange();
        return null;
    }

    /// <summary>
    /// Shows every GPU seated since the last call. The game's own finalize does the same <c>SetVisualVisible(true)</c>
    /// but also logs a debug description that walks all of the board's renderers, now and again one frame later from a
    /// coroutine (about 9 ms per GPU, half of it in a frame no step timing sees); the visibility is its only state change.
    /// </summary>
    public static string? Finalize(List<(GpuBoardInteractable Gpu, string Location)> finalize)
    {
        foreach (var (gpu, _) in finalize)
        {
            if (gpu != null)
            {
                gpu.SetVisualVisible(isVisible: true);
            }
        }

        finalize.Clear();
        return null;
    }

    /// <summary>True when the slot <paramref name="entry"/> names already holds its GPU model (a repair, a repeated edit).</summary>
    public static bool AlreadySeated(SceneIndex index, HardwareOpKind kind, string owner, JObject entry)
    {
        var prefab = HardwareIdentity.Text(entry, "GpuPrefabId");
        if (kind == HardwareOpKind.AddShelfGpu)
        {
            var shelfSlot = index.Shelf(owner)?.GetSlotByIndex(HardwareIdentity.Int(entry, "StartSlotIndex"));
            return shelfSlot?.InstalledGpu != null && shelfSlot.InstalledGpu.GpuPrefabId == prefab;
        }

        var rack = index.Rack(owner);
        var slot = rack != null ? Slot(rack, entry) : null;
        var seated = slot != null ? rack!.GetOccupyingGpu(slot) : null;
        return seated != null && seated.GpuPrefabId == prefab;
    }

    /// <summary>Number of GPUs held directly in rack slots (not carriers), to verify a touched rack against its entry.</summary>
    public static int SlotGpuCount(ServerRackUnit rack) => rack.allocations.Count;

    private static ServerRackSlotInteractable? Slot(ServerRackUnit rack, JObject entry)
    {
        var module = HardwareIdentity.Text(entry, "ModuleId");
        var socket = HardwareIdentity.Text(entry, "SocketId");
        return module.Length > 0 && socket.Length > 0 ? rack.GetGpuSlot(module, socket) : rack.GetSlotByIndex(HardwareIdentity.Int(entry, "StartSlotIndex"));
    }

    /// <summary>The body of the rack's own GPU removal without its "tray must be open" check.</summary>
    public static bool ForceRemove(ServerRackUnit rack, GpuBoardInteractable gpu)
    {
        if (!rack.allocations.TryGetValue(gpu, out var allocation))
        {
            return false;
        }

        for (var i = allocation.StartIndex; i < allocation.StartIndex + allocation.SlotWidth && i < rack.slots.Count; i++)
        {
            rack.slotOwners[i] = null;
            rack.primarySlotIndices[i] = -1;
            rack.slots[i]?.ClearLooseGpuReference(gpu);
        }

        rack.allocations.Remove(gpu);
        gpu.ReleaseFromRack();
        return true;
    }

    /// <summary>Removes this rack's GPUs and accelerators (the module rebuild recreates them from the entry).</summary>
    private static void ClearRack(ServerRackUnit rack)
    {
        var gpus = new List<GpuBoardInteractable>(rack.allocations.Keys);
        foreach (var gpu in gpus)
        {
            ForceRemove(rack, gpu);
            Poses.Discard(gpu.gameObject);
        }

        var modules = new List<RackModule>();
        rack.CollectInstalledModules(modules);
        foreach (var module in modules)
        {
            foreach (var socket in module.HardwareSockets)
            {
                if (socket?.InstalledHardware is AcceleratorBaseboardInteractable accelerator)
                {
                    accelerator.ReleaseFromSocket();
                    Poses.Discard(accelerator.gameObject);
                }
            }
        }
    }
}
