using System.Collections.Generic;
using AIStartupSimulator.DataCenter.Interaction;
using AIStartupSimulator.DataCenter.Runtime.Systems;

namespace AissMultiplayer.Hardware.Incremental;

/// <summary>
/// GPUs taken out of their slot during one incremental restore. An addition of the same model reuses
/// one, so a GPU that moved (rack to floor, floor to carrier) stays the same object; leftovers are
/// destroyed when the restore ends.
/// </summary>
internal sealed class GpuPool
{
    private readonly List<GpuBoardInteractable> _gpus = new();

    public int Reused { get; private set; }

    /// <summary>
    /// Parks the GPU under the inactive staging object until an addition reuses it: a time-sliced job may take several
    /// frames to get there, and a GPU left active at the scene root would fall, be grabbed or be seen as a free GPU.
    /// </summary>
    public void Put(GpuBoardInteractable gpu)
    {
        gpu.transform.SetParent(Staging.Root, worldPositionStays: true);
        _gpus.Add(gpu);
    }

    public GpuBoardInteractable? Take(string prefabId)
    {
        var index = _gpus.FindIndex(g => g != null && g.GpuPrefabId == prefabId);
        if (index < 0)
        {
            return null;
        }

        var gpu = _gpus[index];
        _gpus.RemoveAt(index);
        gpu.transform.SetParent(null, worldPositionStays: true);
        Reused++;
        return gpu;
    }

    /// <summary>A pooled GPU or a freshly restored one, the way the game's load instantiates them.</summary>
    public GpuBoardInteractable? TakeOrCreate(string prefabId, bool createVisuals = true)
    {
        var pooled = Take(prefabId);
        return pooled != null ? pooled : Create(prefabId, createVisuals);
    }

    private static GpuBoardInteractable? Create(string prefabId, bool createVisuals = false)
    {
        var manager = HardwarePersistenceManager.Instance;
        var prefab = manager != null ? manager.LoadGpuPrefab(prefabId) : null;
        if (prefab == null)
        {
            return null;
        }

        var created = manager!.InstantiateRestoredGpu(prefab, prefabId, createVisuals);
        var gpu = created != null ? created.GetComponent<GpuBoardInteractable>() : null;
        if (gpu == null)
        {
            Poses.Discard(created);
        }

        return gpu;
    }

    /// <summary>
    /// Creates a <paramref name="prefabId"/> GPU ahead into the pool unless one is already parked there (a GPU the job
    /// took out is reused instead), so the step that seats it only seats. A failed creation is left to that step to report.
    /// </summary>
    public string? Prepare(string prefabId)
    {
        if (_gpus.Exists(g => g != null && g.GpuPrefabId == prefabId))
        {
            return null;
        }

        var gpu = Create(prefabId);
        if (gpu != null)
        {
            Put(gpu);
        }

        return null;
    }

    /// <summary>Returns a GPU an addition could not use.</summary>
    public void Return(GpuBoardInteractable gpu) => Put(gpu);

    public int DestroyRest()
    {
        var count = 0;
        foreach (var gpu in _gpus)
        {
            if (gpu != null)
            {
                Poses.Discard(gpu.gameObject);
                count++;
            }
        }

        _gpus.Clear();
        return count;
    }
}
