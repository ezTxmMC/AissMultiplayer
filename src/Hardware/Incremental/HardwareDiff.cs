using System;
using System.Collections.Generic;
using System.Linq;
using AissMultiplayer.World;
using Newtonsoft.Json.Linq;

namespace AissMultiplayer.Hardware.Incremental;

/// <summary>
/// Plans how to turn the scene's hardware layout into a target layout with targeted operations instead
/// of the game's full reload (which closes every rack door, resets every module and respawns every GPU).
/// Pure: works on save JSON only. Anything it cannot express safely yields a fallback reason.
/// </summary>
internal static class HardwareDiff
{
    /// <summary>Unkeyed items (free GPUs, coolers) further apart than this are a removal plus an addition, not a move.</summary>
    private const double PairMeters = 3.0;

    /// <summary>Beyond this share of all hardware objects a full restore is no slower and simpler.</summary>
    private const double MaxChangeShare = 0.6;
    private const int SmallLayoutObjects = 12;

    private static readonly HashSet<string> HandledLists = new(StringComparer.Ordinal)
    {
        "CaptureIsAuthoritative", "Placeables", "Racks", "Shelves", "LooseGpus", "ShippingBoxes", "LooseRackUnits",
    };

    private static readonly string[] PoseFields = { "Position", "Rotation" };

    /// <summary>A seated GPU's world pose follows its rack, and its carrier's id is generated per machine; neither makes it a different GPU.</summary>
    private static readonly string[] SeatedNoise = { "Position", "Rotation", "CarrierPersistentId" };

    /// <summary>
    /// <paramref name="sliced"/>: the plan runs as a time-sliced job (one step per frame or so), so a large plan is
    /// just a longer job (no size fallback), and a rack rebuild restores its modules first and its GPUs as single
    /// slot additions afterwards (each GPU its own step, instead of the whole rack in one frame).
    /// </summary>
    public static HardwarePlan Plan(JToken? before, JToken? after, bool sliced = false)
    {
        var plan = new HardwarePlan();
        if (before is not JObject from || after is not JObject to)
        {
            plan.Fallback("no baseline");
            return plan;
        }

        if (to["CaptureIsAuthoritative"]?.Type == JTokenType.Boolean && !(bool)to["CaptureIsAuthoritative"]!)
        {
            plan.Fallback("target capture is not authoritative");
        }

        foreach (var name in Differences(from, to).Where(n => !HandledLists.Contains(n)))
        {
            plan.Fallback($"{name} changed");
        }

        var (added, removed) = DiffPlaceables(plan, Items(from, "Placeables"), Items(to, "Placeables"));
        DiffRacks(plan, from, to, added, removed, sliced);
        DiffShelves(plan, Items(from, "Shelves"), Items(to, "Shelves"), added, removed);
        DiffLooseGpus(plan, Items(from, "LooseGpus"), Items(to, "LooseGpus"));
        DiffLooseUnits(plan, from, to);
        DiffBoxes(plan, Items(from, "ShippingBoxes"), Items(to, "ShippingBoxes"));
        if (!sliced)
        {
            CheckSize(plan, to);
        }

        return plan;
    }

    /// <summary>Top-level hardware lists whose content differs (diagnostics and verification).</summary>
    public static List<string> Differences(JObject a, JObject b) =>
        a.Properties().Select(p => p.Name).Union(b.Properties().Select(p => p.Name))
            .Where(name => !WorldCanon.Equal(a[name], b[name], Path(name), WorldRules.Host))
            .ToList();

    /// <summary>
    /// Lists that differ in substance after a restore: carrier ids generated per machine and loose GPU poses
    /// (seated ones follow their rack, free ones settle under physics) are not a failed restore.
    /// </summary>
    public static List<string> SubstantialDifferences(JObject wanted, JObject scene) =>
        Differences(WithoutCarrierNoise(wanted), WithoutCarrierNoise(scene));

    private static JObject WithoutCarrierNoise(JObject layout)
    {
        var copy = (JObject)layout.DeepClone();
        // Free GPUs are physics objects like boxes: settling a few centimetres is not a failed restore.
        foreach (var gpu in Items(copy, "LooseGpus"))
        {
            foreach (var field in SeatedNoise)
            {
                gpu.Remove(field);
            }
        }

        foreach (var carrier in Items(copy, "Carriers"))
        {
            carrier.Remove("PersistentId");
        }

        // A loose module is a physics object too: placed down, it settles.
        foreach (var unit in Items(copy, "LooseRackUnits"))
        {
            unit.Remove("Position");
            unit.Remove("Rotation");
        }

        return copy;
    }

    private static (HashSet<string> Added, HashSet<string> Removed) DiffPlaceables(HardwarePlan plan, List<JObject> before, List<JObject> after)
    {
        var added = new HashSet<string>(StringComparer.Ordinal);
        var removed = new HashSet<string>(StringComparer.Ordinal);
        var beforeKeyed = Keyed(plan, before.Where(p => HardwareIdentity.PlaceableKey(p).Length > 0), HardwareIdentity.PlaceableKey, "placeable RackId");
        var afterKeyed = Keyed(plan, after.Where(p => HardwareIdentity.PlaceableKey(p).Length > 0), HardwareIdentity.PlaceableKey, "placeable RackId");
        foreach (var (id, gone) in beforeKeyed.Where(kv => !afterKeyed.ContainsKey(kv.Key)))
        {
            RemovePlaceable(plan, gone, id);
            removed.Add(id);
        }

        foreach (var (id, fresh) in afterKeyed.Where(kv => !beforeKeyed.ContainsKey(kv.Key)))
        {
            AddPlaceable(plan, fresh, id);
            added.Add(id);
        }

        foreach (var (id, old) in beforeKeyed.Where(kv => afterKeyed.ContainsKey(kv.Key)))
        {
            ComparePlaceable(plan, old, afterKeyed[id], id);
        }

        PairUnkeyed(plan, before.Where(p => HardwareIdentity.PlaceableKey(p).Length == 0).ToList(), after.Where(p => HardwareIdentity.PlaceableKey(p).Length == 0).ToList());
        return (added, removed);
    }

    private static void ComparePlaceable(HardwarePlan plan, JObject old, JObject fresh, string id)
    {
        if (!WorldCanon.Equal(Strip(old, PoseFields), Strip(fresh, PoseFields), Element("Placeables"), WorldRules.Host))
        {
            plan.Fallback($"placeable {id} changed beyond its position");
            return;
        }

        if (!WorldCanon.Equal(old, fresh, Element("Placeables"), WorldRules.Host))
        {
            plan.Add(HardwareOpKind.MovePlaceable, old, fresh, id);
        }
    }

    private static void RemovePlaceable(HardwarePlan plan, JObject gone, string id)
    {
        if (IsSceneAuthored(gone))
        {
            plan.Fallback($"scene placeable {id} {HardwareIdentity.Text(gone, "ProductId")} removed");
            return;
        }

        plan.Add(HardwareOpKind.RemovePlaceable, gone, null, id);
    }

    private static void AddPlaceable(HardwarePlan plan, JObject fresh, string id)
    {
        if (IsSceneAuthored(fresh))
        {
            plan.Fallback($"scene placeable {id} {HardwareIdentity.Text(fresh, "ProductId")} added");
            return;
        }

        plan.Add(HardwareOpKind.AddPlaceable, null, fresh, id);
    }

    /// <summary>Exact pairs first, then same kind within <see cref="PairMeters"/> as moves; the rest are removals and additions.</summary>
    private static void PairUnkeyed(HardwarePlan plan, List<JObject> before, List<JObject> after)
    {
        var (moves, gone, fresh) = Pair(before, after, Element("Placeables"), HardwareIdentity.PlaceableKind);
        foreach (var (old, moved) in moves)
        {
            plan.Add(HardwareOpKind.MovePlaceable, old, moved);
        }

        foreach (var item in gone)
        {
            RemovePlaceable(plan, item, string.Empty);
        }

        foreach (var item in fresh)
        {
            AddPlaceable(plan, item, string.Empty);
        }
    }

    private static void DiffRacks(HardwarePlan plan, JObject from, JObject to, HashSet<string> placed, HashSet<string> removed, bool sliced)
    {
        var before = Keyed(plan, Items(from, "Racks"), r => HardwareIdentity.Text(r, "RackId"), "RackId");
        var after = Keyed(plan, Items(to, "Racks"), r => HardwareIdentity.Text(r, "RackId"), "RackId");
        var loose = Items(from, "LooseGpus").Concat(Items(to, "LooseGpus")).ToList();
        foreach (var id in after.Keys.Where(id => !before.ContainsKey(id)))
        {
            Require(plan, placed.Contains(id), $"rack {id} appeared without its placeable");
            AddRebuild(plan, id, null, after[id], sliced);
        }

        foreach (var id in before.Keys.Where(id => !after.ContainsKey(id)))
        {
            Require(plan, removed.Contains(id), $"rack {id} vanished but its placeable did not");
        }

        foreach (var id in before.Keys.Where(after.ContainsKey))
        {
            DiffRack(plan, id, before[id], after[id], loose, sliced);
        }
    }

    /// <summary>
    /// A rack rebuild; sliced, its GPUs are stripped from the rebuild and added one slot at a time afterwards
    /// (ops run in kind order: every rebuild before every slot addition). Legacy carrier records stay in the rebuild.
    /// </summary>
    private static void AddRebuild(HardwarePlan plan, string id, JObject? before, JObject after, bool sliced)
    {
        var gpus = Items(after, "InstalledGpus");
        if (!sliced || gpus.Count == 0 || gpus.Any(HardwareIdentity.IsLegacyRackGpu))
        {
            plan.Add(HardwareOpKind.RebuildRack, before, after, id);
            return;
        }

        var modules = (JObject)after.DeepClone();
        modules["InstalledGpus"] = new JArray();
        plan.Add(HardwareOpKind.RebuildRack, before, modules, id);
        foreach (var gpu in gpus)
        {
            plan.Add(HardwareOpKind.AddRackGpu, null, gpu, id);
        }
    }

    private static void DiffRack(HardwarePlan plan, string id, JObject before, JObject after, List<JObject> loose, bool sliced)
    {
        var structure = new[] { "Position", "Rotation", "InstalledGpus" };
        if (WorldCanon.Equal(Strip(before, structure), Strip(after, structure), Element("Racks"), WorldRules.Host))
        {
            DiffSlots(plan, id, Items(before, "InstalledGpus"), Items(after, "InstalledGpus"), HardwareIdentity.RackGpuKey, HardwareOpKind.RemoveRackGpu, HardwareOpKind.AddRackGpu, "Racks[].InstalledGpus");
            return;
        }

        var modules = new HashSet<string>(HardwareIdentity.ModuleIds(before).Concat(HardwareIdentity.ModuleIds(after)), StringComparer.Ordinal);
        Require(plan, !loose.Any(g => modules.Contains(HardwareIdentity.Text(g, "CarrierOwnerModuleId"))), $"rack {id} changed modules that hold carrier GPUs");
        AddRebuild(plan, id, before, after, sliced);
    }

    private static void DiffShelves(HardwarePlan plan, List<JObject> beforeList, List<JObject> afterList, HashSet<string> placed, HashSet<string> removed)
    {
        var before = Keyed(plan, beforeList, s => HardwareIdentity.Text(s, "ShelfId"), "ShelfId");
        var after = Keyed(plan, afterList, s => HardwareIdentity.Text(s, "ShelfId"), "ShelfId");
        foreach (var id in after.Keys.Where(id => !before.ContainsKey(id)))
        {
            Require(plan, placed.Contains(id), $"shelf {id} appeared without its placeable");
            DiffSlots(plan, id, new List<JObject>(), Items(after[id], "InstalledGpus"), HardwareIdentity.ShelfGpuKey, HardwareOpKind.RemoveShelfGpu, HardwareOpKind.AddShelfGpu, "Shelves[].InstalledGpus");
        }

        foreach (var id in before.Keys.Where(id => !after.ContainsKey(id)))
        {
            Require(plan, removed.Contains(id), $"shelf {id} vanished but its placeable did not");
        }

        foreach (var id in before.Keys.Where(after.ContainsKey))
        {
            DiffSlots(plan, id, Items(before[id], "InstalledGpus"), Items(after[id], "InstalledGpus"), HardwareIdentity.ShelfGpuKey, HardwareOpKind.RemoveShelfGpu, HardwareOpKind.AddShelfGpu, "Shelves[].InstalledGpus");
        }
    }

    private static void DiffSlots(HardwarePlan plan, string owner, List<JObject> beforeList, List<JObject> afterList, Func<JObject, string> key, HardwareOpKind remove, HardwareOpKind add, string list)
    {
        if (beforeList.Concat(afterList).Any(HardwareIdentity.IsLegacyRackGpu) && remove == HardwareOpKind.RemoveRackGpu)
        {
            plan.Fallback($"rack {owner} holds a legacy carrier GPU record");
            return;
        }

        var before = Keyed(plan, beforeList, key, list);
        var after = Keyed(plan, afterList, key, list);
        var path = Path(list) + "[]";
        foreach (var (slot, old) in before)
        {
            if (after.TryGetValue(slot, out var fresh) && WorldCanon.Equal(old, fresh, path, WorldRules.Host))
            {
                continue;
            }

            plan.Add(remove, old, null, owner);
        }

        foreach (var (slot, fresh) in after)
        {
            if (before.TryGetValue(slot, out var old) && WorldCanon.Equal(old, fresh, path, WorldRules.Host))
            {
                continue;
            }

            plan.Add(add, null, fresh, owner);
        }
    }

    /// <summary>GPUs in carriers or workbench slots are keyed by where they sit (their pose follows the rack); free ones pair by kind and distance.</summary>
    private static void DiffLooseGpus(HardwarePlan plan, List<JObject> beforeList, List<JObject> afterList)
    {
        var before = Keyed(plan, beforeList.Where(IsSeated), HardwareIdentity.LooseGpuKey, "LooseGpus location");
        var after = Keyed(plan, afterList.Where(IsSeated), HardwareIdentity.LooseGpuKey, "LooseGpus location");
        foreach (var (slot, old) in before)
        {
            if (after.TryGetValue(slot, out var fresh) && WorldCanon.Equal(Strip(old, SeatedNoise), Strip(fresh, SeatedNoise), Element("LooseGpus"), WorldRules.Host))
            {
                continue;
            }

            plan.Add(HardwareOpKind.RemoveLooseGpu, old, null);
        }

        foreach (var (slot, fresh) in after)
        {
            if (before.TryGetValue(slot, out var old) && WorldCanon.Equal(Strip(old, SeatedNoise), Strip(fresh, SeatedNoise), Element("LooseGpus"), WorldRules.Host))
            {
                continue;
            }

            plan.Add(HardwareOpKind.AddLooseGpu, null, fresh);
        }

        var (moves, gone, added) = Pair(beforeList.Where(g => !IsSeated(g)).ToList(), afterList.Where(g => !IsSeated(g)).ToList(), Element("LooseGpus"), HardwareIdentity.LooseGpuKind);
        moves.ForEach(m => plan.Add(HardwareOpKind.MoveLooseGpu, m.Before, m.After));
        gone.ForEach(g => plan.Add(HardwareOpKind.RemoveLooseGpu, g, null));
        added.ForEach(g => plan.Add(HardwareOpKind.AddLooseGpu, null, g));
    }

    /// <summary>
    /// Loose rack modules by module id: a plain move on the floor is placed down again; any other change (GPUs,
    /// workbench mount) replaces the module through the game's per-entry load. A module that holds carrier GPUs
    /// can only move: those GPUs are restored with the full layout.
    /// </summary>
    private static void DiffLooseUnits(HardwarePlan plan, JObject from, JObject to)
    {
        var before = Keyed(plan, Items(from, "LooseRackUnits"), HardwareIdentity.UnitKey, "LooseRackUnits module id");
        var after = Keyed(plan, Items(to, "LooseRackUnits"), HardwareIdentity.UnitKey, "LooseRackUnits module id");
        var carrying = new HashSet<string>(Items(from, "LooseGpus").Concat(Items(to, "LooseGpus")).Select(g => HardwareIdentity.Text(g, "CarrierOwnerModuleId")), StringComparer.Ordinal);
        var path = Element("LooseRackUnits");
        foreach (var (id, old) in before)
        {
            var fresh = after.TryGetValue(id, out var found) ? found : null;
            if (fresh != null && WorldCanon.Equal(old, fresh, path, WorldRules.Host))
            {
                continue;
            }

            if (fresh != null && IsPlainMove(old, fresh, path))
            {
                plan.Add(HardwareOpKind.MoveLooseUnit, old, fresh, id);
                continue;
            }

            Require(plan, !carrying.Contains(id), $"loose module {id} holding carrier GPUs changed");
            plan.Add(HardwareOpKind.RemoveLooseUnit, old, null, id);
            if (fresh != null)
            {
                plan.Add(HardwareOpKind.AddLooseUnit, null, fresh, id);
            }
        }

        foreach (var (id, fresh) in after.Where(kv => !before.ContainsKey(kv.Key)))
        {
            Require(plan, !carrying.Contains(id), $"loose module {id} holding carrier GPUs appeared");
            plan.Add(HardwareOpKind.AddLooseUnit, null, fresh, id);
        }
    }

    private static bool IsPlainMove(JObject old, JObject fresh, string path) =>
        HardwareIdentity.Text(old, "WorkbenchMountPath").Length == 0 && HardwareIdentity.Text(fresh, "WorkbenchMountPath").Length == 0
        && WorldCanon.Equal(Strip(old, PoseFields), Strip(fresh, PoseFields), path, WorldRules.Host);

    /// <summary>
    /// Equal boxes pair first; a box that only changed its pose (moved, carried and put down) is a move, paired with
    /// the nearest box of the same identity, so it is placed again instead of destroyed and respawned. A changed dock
    /// or content is still a removal plus an addition.
    /// </summary>
    private static void DiffBoxes(HardwarePlan plan, List<JObject> before, List<JObject> after)
    {
        var path = Element("ShippingBoxes");
        var pool = after.ToList();
        var gone = new List<JObject>();
        foreach (var box in before)
        {
            var index = pool.FindIndex(other => WorldCanon.Equal(box, other, path, WorldRules.Host));
            if (index >= 0)
            {
                pool.RemoveAt(index);
                continue;
            }

            gone.Add(box);
        }

        // Closest pairs first over all candidates, so one box never takes the new place of a box that moved less.
        var pairs = new List<(int Gone, int Fresh, double Distance)>();
        for (var g = 0; g < gone.Count; g++)
        {
            var shape = Strip(gone[g], PoseFields);
            for (var f = 0; f < pool.Count; f++)
            {
                if (WorldCanon.Equal(shape, Strip(pool[f], PoseFields), path, WorldRules.Host))
                {
                    pairs.Add((g, f, HardwareIdentity.Distance(gone[g], pool[f])));
                }
            }
        }

        var goneUsed = new bool[gone.Count];
        var freshUsed = new bool[pool.Count];
        foreach (var (g, f, _) in pairs.OrderBy(p => p.Distance))
        {
            if (goneUsed[g] || freshUsed[f])
            {
                continue;
            }

            goneUsed[g] = freshUsed[f] = true;
            plan.Add(HardwareOpKind.MoveBox, gone[g], pool[f]);
        }

        for (var g = 0; g < gone.Count; g++)
        {
            if (!goneUsed[g])
            {
                plan.Add(HardwareOpKind.RemoveBox, gone[g], null);
            }
        }

        for (var f = 0; f < pool.Count; f++)
        {
            if (!freshUsed[f])
            {
                plan.Add(HardwareOpKind.AddBox, null, pool[f]);
            }
        }
    }

    private static void CheckSize(HardwarePlan plan, JObject to)
    {
        var objects = Items(to, "Placeables").Count + Items(to, "LooseGpus").Count + Items(to, "ShippingBoxes").Count + Items(to, "LooseRackUnits").Count
            + Items(to, "Racks").Sum(r => Items(r, "InstalledGpus").Count) + Items(to, "Shelves").Sum(s => Items(s, "InstalledGpus").Count);
        var ops = plan.Ops.Count;
        if (ops > SmallLayoutObjects && ops > objects * MaxChangeShare)
        {
            plan.Fallback($"{ops} changes of {objects} objects");
        }
    }

    private static (List<(JObject Before, JObject After)> Moves, List<JObject> Gone, List<JObject> Added) Pair(List<JObject> before, List<JObject> after, string path, Func<JObject, string> kind)
    {
        var gone = new List<JObject>();
        var fresh = after.ToList();
        foreach (var item in before)
        {
            var index = fresh.FindIndex(other => WorldCanon.Equal(item, other, path, WorldRules.Host));
            if (index >= 0)
            {
                fresh.RemoveAt(index);
                continue;
            }

            gone.Add(item);
        }

        var moves = new List<(JObject, JObject)>();
        foreach (var item in gone.ToList())
        {
            var nearest = fresh.Where(other => kind(other) == kind(item)).OrderBy(other => HardwareIdentity.Distance(item, other)).FirstOrDefault();
            if (nearest == null || HardwareIdentity.Distance(item, nearest) > PairMeters)
            {
                continue;
            }

            moves.Add((item, nearest));
            gone.Remove(item);
            fresh.Remove(nearest);
        }

        return (moves, gone, fresh);
    }

    private static Dictionary<string, JObject> Keyed(HardwarePlan plan, IEnumerable<JObject> items, Func<JObject, string> key, string what)
    {
        var result = new Dictionary<string, JObject>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            var id = key(item);
            if (id.Length == 0 || result.ContainsKey(id))
            {
                plan.Fallback($"missing or duplicate {what} '{id}'");
                continue;
            }

            result[id] = item;
        }

        return result;
    }

    private static void Require(HardwarePlan plan, bool condition, string reason)
    {
        if (!condition)
        {
            plan.Fallback(reason);
        }
    }

    private static bool IsSeated(JObject gpu) => HardwareIdentity.LooseGpuKey(gpu) != HardwareIdentity.Free;

    private static bool IsSceneAuthored(JObject placeable) => placeable["HasSceneAuthoredPose"]?.Type == JTokenType.Boolean && (bool)placeable["HasSceneAuthoredPose"]!;

    private static JObject Strip(JObject item, IEnumerable<string> fields)
    {
        var copy = (JObject)item.DeepClone();
        foreach (var field in fields)
        {
            copy.Remove(field);
        }

        return copy;
    }

    private static List<JObject> Items(JObject owner, string list) => (owner[list] as JArray)?.OfType<JObject>().ToList() ?? new List<JObject>();

    private static string Path(string list) => HardwareIdentity.Layout + "." + list;

    private static string Element(string list) => Path(list) + "[]";
}
