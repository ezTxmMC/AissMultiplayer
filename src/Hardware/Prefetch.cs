using System.Collections.Generic;
using System.Linq;
using AIStartupSimulator.DataCenter.Interaction;
using Newtonsoft.Json.Linq;

namespace AissMultiplayer.Hardware;

/// <summary>
/// Background loads of what a hardware job is about to instantiate: GPU chip prefabs, the board and memory
/// prefabs, box and GPU-case prefabs. The requests stay referenced (<see cref="BoxPrefetch.Request"/>), so the
/// game's later synchronous loads of the same paths hit the cache instead of the disk.
/// </summary>
internal static class Prefetch
{
    public static List<string> PathsFor(IEnumerable<JObject> added, bool boxes)
    {
        var paths = new HashSet<string>(System.StringComparer.Ordinal);
        foreach (var entry in added)
        {
            var id = entry["GpuPrefabId"]?.Type == JTokenType.String ? (string?)entry["GpuPrefabId"] : null;
            if (id != null && CompletedGpuBoardFactory.TryResolve(id, out var product) && !string.IsNullOrEmpty(product.prefabPath))
            {
                paths.Add(product.prefabPath);
                paths.Add(CompletedGpuBoardFactory.BoardResource);
                paths.Add(CompletedGpuBoardFactory.MemoryResource);
                paths.Add(CompletedGpuBoardFactory.HbmMemoryResource);
            }

            if (boxes && entry["ProductIds"] is JArray)
            {
                paths.UnionWith(BoxPrefetch.PathsForBoxes(new JObject { ["ShippingBoxes"] = new JArray(entry.DeepClone()) }));
            }
        }

        return paths.ToList();
    }

    public static bool Ready(IEnumerable<string> paths) => paths.All(path => BoxPrefetch.Request(path).isDone);
}
