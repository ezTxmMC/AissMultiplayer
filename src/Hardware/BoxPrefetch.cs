using System;
using System.Collections.Generic;
using System.Linq;
using AIStartupSimulator.DataCenter.Shop;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace AissMultiplayer.Hardware;

/// <summary>
/// Loads the prefabs of boxes a hardware restore is about to spawn in the background first. The
/// game loads them synchronously on spawn, 60-100 ms for a product this machine has not seen yet.
/// </summary>
internal static class BoxPrefetch
{
    private const float MaxWaitSeconds = 3f;
    private static readonly string[] BoxPrefabs =
    {
        "Delivery/Cardboard Box (Rigged)/Prefabs/Cardboard Box (Closed)",
        "Delivery/Cardboard Box (Rigged)/Prefabs/Cardboard Box (Opened)",
        "Delivery/GpuBoardCase/GPUBoardCase_Closed",
        "Delivery/GpuBoardCase/GPUBoardCase_Opened",
    };

    private static readonly Dictionary<string, ResourceRequest> Requests = new(StringComparer.Ordinal);
    private static Dictionary<string, string>? _prefabByProduct;
    private static float _waitingSince = -1f;

    /// <summary>True once every prefab <paramref name="layout"/>'s boxes need is loaded, or after waiting <see cref="MaxWaitSeconds"/>.</summary>
    public static bool Ready(JToken? layout)
    {
        var loading = Paths(layout).Select(Request).Count(r => !r.isDone);
        if (loading == 0)
        {
            _waitingSince = -1f;
            return true;
        }

        var now = Time.realtimeSinceStartup;
        _waitingSince = _waitingSince < 0f ? now : _waitingSince;
        if (now - _waitingSince < MaxWaitSeconds)
        {
            return false;
        }

        _waitingSince = -1f;
        return true;
    }

    private static IEnumerable<string> Paths(JToken? layout)
    {
        var ids = (layout?["ShippingBoxes"] as JArray)?.SelectMany(b => b["ProductIds"] as JArray ?? new JArray()).Select(t => (string?)t).ToList();
        if (ids == null || ids.Count == 0)
        {
            return Array.Empty<string>();
        }

        var byProduct = PrefabByProduct();
        return BoxPrefabs.Concat(ids.Where(id => id != null && byProduct.ContainsKey(id)).Select(id => byProduct[id!])).Distinct();
    }

    /// <summary>Starts loading the prefabs a box of <paramref name="productId"/> needs (a purchase: its box is collected soon).</summary>
    public static void Warm(string productId)
    {
        foreach (var path in BoxPrefabs)
        {
            Request(path);
        }

        if (PrefabByProduct().TryGetValue(productId, out var prefab))
        {
            Request(prefab);
        }
    }

    public static IEnumerable<string> PathsForBoxes(JToken? layout) => Paths(layout);

    public static ResourceRequest Request(string path)
    {
        if (!Requests.TryGetValue(path, out var request))
        {
            request = Resources.LoadAsync<GameObject>(path);
            Requests[path] = request;
        }

        return request;
    }

    private static Dictionary<string, string> PrefabByProduct()
    {
        _prefabByProduct ??= NovaMartDatabase.GetDefaultProducts()
            .Where(p => p != null && !string.IsNullOrEmpty(p.id) && !string.IsNullOrEmpty(p.prefabPath))
            .GroupBy(p => p.id)
            .ToDictionary(g => g.Key, g => g.First().prefabPath, StringComparer.Ordinal);
        return _prefabByProduct;
    }
}
