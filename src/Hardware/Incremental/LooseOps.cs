using System.Collections.Generic;
using System.Linq;
using AIStartupSimulator.DataCenter.Interaction;
using AIStartupSimulator.DataCenter.Runtime.Systems;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace AissMultiplayer.Hardware.Incremental;

/// <summary>
/// Hardware outside racks and shelves. GPUs on the floor, in a carrier, or packed on the workbench: a GPU
/// leaving one place goes to the pool and the next placement of that model reuses it. Loose rack modules
/// (unboxed chassis): moved in place, or replaced through the game's own per-entry load.
/// </summary>
internal static class LooseOps
{
    public static string? Remove(SceneIndex index, JObject entry, GpuPool pool)
    {
        var gpu = index.TakeLooseGpu(entry);
        if (gpu == null)
        {
            // Already gone: the target state holds (the settle check still compares the whole layout).
            return null;
        }

        Detach(gpu);
        pool.Put(gpu);
        return null;
    }

    public static string? Move(SceneIndex index, JObject before, JObject after)
    {
        var gpu = index.TakeLooseGpu(before);
        if (gpu == null)
        {
            return $"free GPU {HardwareIdentity.Text(before, "GpuPrefabId")} is not in the scene";
        }

        ApplyBoardState(gpu, after);
        Poses.Pin(gpu.transform, Poses.Position(after), Poses.Rotation(after));
        return null;
    }

    /// <summary>
    /// Places free GPUs and pooled GPUs directly; seated GPUs without a pooled object go through the game's
    /// own loose-GPU restore in one batch.
    /// </summary>
    public static string? AddAll(IReadOnlyList<JObject> entries, GpuPool pool)
    {
        var batch = new List<JObject>();
        foreach (var entry in entries)
        {
            var failure = HardwareIdentity.LooseGpuKey(entry) == HardwareIdentity.Free ? PlaceFree(entry, pool) : TrySeatPooled(entry, pool, batch);
            if (failure != null)
            {
                return failure;
            }
        }

        return batch.Count == 0 ? null : RestoreBatch(batch);
    }

    private static string? PlaceFree(JObject entry, GpuPool pool)
    {
        var prefab = HardwareIdentity.Text(entry, "GpuPrefabId");
        var gpu = pool.TakeOrCreate(prefab, createVisuals: false);
        if (gpu == null)
        {
            return $"GPU {prefab} could not be created";
        }

        ApplyBoardState(gpu, entry);
        CommonBoardRuntimeFactory.EnsureInteractable(gpu.gameObject, gpu.DisplayName);
        gpu.transform.SetParent(null, worldPositionStays: true);
        gpu.SetLooseState(isLoose: true);
        gpu.SetVisualVisible(isVisible: true);
        Poses.Pin(gpu.transform, Poses.Position(entry), Poses.Rotation(entry));
        return null;
    }

    private static string? TrySeatPooled(JObject entry, GpuPool pool, List<JObject> batch)
    {
        var gpu = pool.Take(HardwareIdentity.Text(entry, "GpuPrefabId"));
        if (gpu == null)
        {
            batch.Add(entry);
            return null;
        }

        ApplyBoardState(gpu, entry);
        if (Seat(gpu, entry))
        {
            return null;
        }

        pool.Return(gpu);
        batch.Add(entry);
        return null;
    }

    private static bool Seat(GpuBoardInteractable gpu, JObject entry)
    {
        var workbenchPath = HardwareIdentity.Text(entry, "WorkbenchSlotPath");
        if (HardwareIdentity.LooseGpuKey(entry).StartsWith("wb:", System.StringComparison.Ordinal))
        {
            var bench = Object.FindObjectsByType<GpuWorkbenchBoardSlot>(FindObjectsInactive.Include)
                .FirstOrDefault(s => s != null && HardwarePersistenceManager.BuildTransformPath(s.transform) == workbenchPath);
            return bench != null && bench.TryStore(gpu);
        }

        var slot = HardwarePersistenceManager.ResolveSavedCarrierBoardSlot(Poses.Record<LooseGpuSaveData>(entry));
        var board = CommonBoardRuntimeFactory.EnsureInteractable(gpu.gameObject, gpu.DisplayName);
        if (slot == null || board == null || !board.InstallInto(slot))
        {
            return false;
        }

        gpu.SetLooseState(isLoose: false);
        return true;
    }

    private static string? RestoreBatch(List<JObject> entries)
    {
        var manager = HardwarePersistenceManager.Instance;
        if (manager == null)
        {
            return "no hardware persistence manager";
        }

        var scratch = new GameSaveData { HardwareLayout = new HardwareSaveData() };
        scratch.HardwareLayout.LooseGpus.AddRange(entries.Select(Poses.Record<LooseGpuSaveData>));
        manager.deferredRestoreHadFailures = false;
        manager.deferredRestoreFailureReason = null;
        manager.RestoreLooseGpuLayout(scratch);
        return manager.deferredRestoreHadFailures ? $"seated GPUs: {manager.deferredRestoreFailureReason}" : null;
    }

    public static string? RemoveUnit(string moduleId)
    {
        var module = FindLooseModule(moduleId);
        if (module == null)
        {
            return null;
        }

        // A docked module keeps its workbench mount occupied until it is really gone: release the mount and
        // destroy it now, or re-adding it in the same restore (a changed docked module is remove + add) finds the
        // mount taken, stays undocked and the settle check falls back to a full restore.
        var mount = module.GetComponentInParent<GpuWorkbenchChassisMountSlot>();
        if (mount != null)
        {
            mount.Release(module.transform);
            module.transform.SetParent(null, worldPositionStays: true);
        }

        module.gameObject.SetActive(false);
        Object.DestroyImmediate(module.gameObject);
        return null;
    }

    public static string? MoveUnit(string moduleId, JObject after)
    {
        var module = FindLooseModule(moduleId);
        if (module == null)
        {
            return $"loose module {moduleId} is not in the scene";
        }

        module.PlaceDown(Poses.Position(after), Poses.Rotation(after));
        return null;
    }

    /// <summary>The game's loose-module load for this one entry (module, empty carrier slots, workbench dock, its GPUs).</summary>
    public static string? AddUnit(JObject entry)
    {
        var existing = FindLooseModule(HardwareIdentity.UnitKey(entry));
        if (existing != null && HardwareIdentity.Text(entry, "WorkbenchMountPath").Length == 0)
        {
            // Already loose in the scene: placing it is all that is left.
            existing.PlaceDown(Poses.Position(entry), Poses.Rotation(entry));
            return null;
        }

        var manager = HardwarePersistenceManager.Instance;
        if (manager == null)
        {
            return "no hardware persistence manager";
        }

        var scratch = new GameSaveData { HardwareLayout = new HardwareSaveData() };
        scratch.HardwareLayout.LooseRackUnits.Add(Poses.Record<LooseRackUnitSaveData>(entry));
        manager.deferredRestoreHadFailures = false;
        manager.deferredRestoreFailureReason = null;
        manager.RestoreLooseRackHardware(scratch);
        return manager.deferredRestoreHadFailures ? $"loose module: {manager.deferredRestoreFailureReason}" : null;
    }

    /// <summary>A module being carried is not loose for the restore: the carrier's own capture decides where it ends up.</summary>
    private static RackModule? FindLooseModule(string moduleId) =>
        Object.FindObjectsByType<RackModule>(FindObjectsInactive.Exclude).FirstOrDefault(m => m != null && !m.IsInstalled && !m.IsCarried && m.ModuleId == moduleId);

    private static void Detach(GpuBoardInteractable gpu)
    {
        var board = gpu.GetComponent<CommonBoardInteractable>();
        if (board != null && board.IsInstalled)
        {
            board.ReleaseFromSlot();
        }

        var bench = gpu.GetComponentInParent<GpuWorkbenchBoardSlot>();
        if (bench != null)
        {
            bench.ReleasePackedBoard(gpu);
        }
    }

    private static void ApplyBoardState(GpuBoardInteractable gpu, JObject entry)
    {
        if (entry["BoardState"] is JObject state && HardwareIdentity.Text(state, "GpuPrefabId").Length > 0 && gpu.GetComponent<CompletedGpuBoard>() != null)
        {
            CompletedGpuBoardFactory.ApplyState(gpu, Poses.Record<GpuInventoryStackSaveData>(state));
        }
    }
}
