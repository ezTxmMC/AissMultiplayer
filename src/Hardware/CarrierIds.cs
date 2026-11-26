using System.Collections.Generic;
using System.Linq;
using AIStartupSimulator.DataCenter.Interaction;
using AIStartupSimulator.DataCenter.Runtime.Systems;

namespace AissMultiplayer.Hardware;

/// <summary>
/// A carrier that a chassis spawns with itself gets a fresh random persistent id on every machine and
/// in every restore; the game saves no record for it (only loose, workbench or carried carriers are in
/// <c>HardwareLayout.Carriers</c>) and its load finds such a carrier by the mount slot instead. A GPU
/// seated in one would therefore never compare equal across machines, so the capture drops that id.
/// </summary>
internal static class CarrierIds
{
    /// <summary>Clears the carrier id of loose GPUs whose carrier has no saved record but a mount to find it by.</summary>
    public static void DropUnsaved(GameSaveData data)
    {
        var layout = data.HardwareLayout;
        if (layout?.LooseGpus == null)
        {
            return;
        }

        var saved = new HashSet<string>((layout.Carriers ?? new List<LooseCarrierSaveData>()).Where(c => c != null).Select(c => c.PersistentId ?? string.Empty));
        foreach (var gpu in layout.LooseGpus.Where(g => g != null && IsUnsaved(g, saved)))
        {
            gpu.CarrierPersistentId = string.Empty;
        }
    }

    /// <summary>The id a scene record should carry for <paramref name="carrier"/> (empty for chassis-mounted carriers).</summary>
    public static string Recorded(CarrierAssemblyInteractable? carrier)
    {
        if (carrier == null)
        {
            return string.Empty;
        }

        var mounted = carrier.CurrentMount != null && !carrier.CurrentMount.IsWorkbenchMat && !carrier.IsCarried;
        return mounted ? string.Empty : carrier.PersistentId ?? string.Empty;
    }

    private static bool IsUnsaved(LooseGpuSaveData gpu, HashSet<string> saved)
    {
        var hasMount = !string.IsNullOrEmpty(gpu.CarrierMountSlotPath) || (!string.IsNullOrEmpty(gpu.CarrierOwnerModuleId) && !string.IsNullOrEmpty(gpu.CarrierMountSlotId));
        return !string.IsNullOrEmpty(gpu.CarrierPersistentId) && hasMount && !saved.Contains(gpu.CarrierPersistentId);
    }
}
