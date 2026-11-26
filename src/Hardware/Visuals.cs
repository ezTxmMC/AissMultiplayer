using System;
using System.Collections.Generic;
using AIStartupSimulator.DataCenter.Interaction;
using AIStartupSimulator.DataCenter.Shop;
using HarmonyLib;
using UnityEngine;

namespace AissMultiplayer.Hardware;

/// <summary>
/// An inactive object that parks what a time-sliced hardware job has built but not committed yet (prewarmed board
/// visuals, GPUs taken out of a slot and not placed again). Inactive in the hierarchy: no physics, no rendering, no
/// interaction raycasts, and the game's scene captures (which skip inactive objects) never see it.
/// </summary>
internal static class Staging
{
    private static GameObject? _root;

    public static Transform Root
    {
        get
        {
            if (_root == null)
            {
                _root = new GameObject("AissMultiplayer.Staging");
                _root.SetActive(false);
            }

            return _root.transform;
        }
    }

    public static void Clear()
    {
        if (_root != null)
        {
            UnityEngine.Object.Destroy(_root);
        }

        _root = null;
        DetailedVisualPool.Forget();
    }
}

/// <summary>
/// Packed GPU boards (inside a shipping box being restored) are created without their detailed visual: the box hides
/// them anyway and the visual is built when the box is opened (from <see cref="DetailedVisualPool"/> when prewarmed).
/// </summary>
[HarmonyPatch]
internal static class PackedVisuals
{
    private static int _depth;

    public static int Deferred { get; private set; }

    public static IDisposable Defer() => new Scope();

    [HarmonyPatch(typeof(CompletedGpuBoardFactory), nameof(CompletedGpuBoardFactory.Create))]
    [HarmonyPrefix]
    private static void NoVisualWhilePacked(ref bool createVisuals)
    {
        if (_depth > 0 && createVisuals)
        {
            createVisuals = false;
            Deferred++;
        }
    }

    private sealed class Scope : IDisposable
    {
        public Scope() => _depth++;

        public void Dispose() => _depth--;
    }
}

/// <summary>
/// Detailed GPU board visuals (board, chip, up to eight memory modules: about 830 renderers, ~40 ms) built ahead
/// in frame-sized parts by a hardware job (<see cref="BuildSteps"/>) and handed out by the game's own
/// <c>CreateDetailedVisual</c>, so the frame that seats a GPU only parents a finished visual. Empty outside a
/// session (the prefix then runs the original).
/// </summary>
[HarmonyPatch]
internal static class DetailedVisualPool
{
    private const int MaxPerProduct = 8;
    private static readonly Dictionary<string, Stack<GameObject>> Ready = new(StringComparer.Ordinal);

    public static int Handed { get; private set; }
    public static int Built { get; private set; }

    public static int Count(string productId) => Ready.TryGetValue(productId, out var stack) ? stack.Count : 0;

    public static void Forget() => Ready.Clear();

    [HarmonyPatch(typeof(CompletedGpuBoardFactory), nameof(CompletedGpuBoardFactory.CreateDetailedVisual))]
    [HarmonyPrefix]
    private static bool TakePrewarmed(string productId, ref GameObject __result)
    {
        if (string.IsNullOrEmpty(productId) || !Ready.TryGetValue(productId, out var stack))
        {
            return true;
        }

        while (stack.Count > 0)
        {
            var visual = stack.Pop();
            if (visual == null)
            {
                continue;
            }

            visual.transform.SetParent(null, worldPositionStays: false);
            __result = visual;
            Handed++;
            return false;
        }

        return true;
    }

    /// <summary>
    /// The steps building one visual of <paramref name="productId"/>, as the game's <c>PopulateDetailedVisual</c> does
    /// it: the board, then the chip, then the memory modules with their labels. Each returns null when done (or when the
    /// product cannot be prewarmed: the game then builds it synchronously as before).
    /// </summary>
    public static IEnumerable<(string Kind, Func<string?> Run)> BuildSteps(string productId)
    {
        if (!CompletedGpuBoardFactory.TryResolve(productId, out var product) || !CompletedGpuBoardFactory.CanCreate(product) || Count(productId) >= MaxPerProduct)
        {
            yield break;
        }

        GameObject? root = null;
        Transform[]? sockets = null;
        yield return ("VisualBoard", () =>
        {
            var prefab = CommonBoardRuntimeFactory.LoadVisualPrefab();
            if (prefab == null)
            {
                return null;
            }

            root = UnityEngine.Object.Instantiate(prefab, Staging.Root, worldPositionStays: false);
            sockets = FindSockets(root.transform);
            if (sockets == null)
            {
                UnityEngine.Object.Destroy(root);
                root = null;
            }

            return null;
        });
        yield return ("VisualChip", () =>
        {
            if (root == null || sockets == null)
            {
                return null;
            }

            root.name = product.name;
            root.transform.localScale = Vector3.one;
            var chip = Resources.Load<GameObject>(product.prefabPath);
            if (chip == null)
            {
                UnityEngine.Object.Destroy(root);
                root = null;
                return null;
            }

            Reset(UnityEngine.Object.Instantiate(chip, sockets[0], worldPositionStays: false).transform);
            return null;
        });
        yield return ("VisualMemory", () =>
        {
            if (root == null || sockets == null)
            {
                return null;
            }

            var layout = CompletedGpuBoardFactory.ResolveMemoryLayout(product);
            var module = Resources.Load<GameObject>(layout.IsHbm ? CompletedGpuBoardFactory.HbmMemoryResource : CompletedGpuBoardFactory.MemoryResource);
            var count = Mathf.Clamp(layout.ModuleCount, 0, CompletedGpuBoardFactory.VramSocketCount);
            for (var i = 1; i <= count && module != null; i++)
            {
                var placed = UnityEngine.Object.Instantiate(module, sockets[i], worldPositionStays: false);
                Reset(placed.transform);
                CompletedGpuBoardFactory.AddMemoryLabel(placed.transform, layout);
            }

            Push(productId, root);
            return null;
        });
    }

    private static void Push(string productId, GameObject visual)
    {
        if (!Ready.TryGetValue(productId, out var stack))
        {
            stack = new Stack<GameObject>();
            Ready[productId] = stack;
        }

        stack.Push(visual);
        Built++;
    }

    private static Transform[]? FindSockets(Transform root)
    {
        var sockets = new Transform[CompletedGpuBoardFactory.VramSocketCount + 1];
        sockets[0] = CompletedGpuBoardFactory.Find(root, "SOCKET_GPU");
        for (var i = 1; i <= CompletedGpuBoardFactory.VramSocketCount; i++)
        {
            sockets[i] = CompletedGpuBoardFactory.Find(root, $"SOCKET_VRAM_{i:00}");
        }

        return Array.TrueForAll(sockets, s => s != null) ? sockets : null;
    }

    private static void Reset(Transform transform)
    {
        transform.localPosition = Vector3.zero;
        transform.localRotation = Quaternion.identity;
        transform.localScale = Vector3.one;
    }

    /// <summary>Products whose board this layout's GPU additions will show (rack, shelf and free GPUs).</summary>
    public static bool IsBoard(string productId) => CompletedGpuBoardFactory.TryResolve(productId, out ProductItem _);
}
