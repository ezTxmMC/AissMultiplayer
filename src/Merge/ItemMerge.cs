using System;
using System.Collections.Generic;
using System.Linq;
using AissMultiplayer.World;
using Newtonsoft.Json.Linq;

namespace AissMultiplayer.Merge;

/// <summary>
/// Merges edits of loose physical items (shipping boxes) that both players may touch at once.
/// An item is the same item wherever it stands: its pose (position, rotation, dock) is last-writer
/// state, and its contents (the GPUs in a stock case) merge as counted removals and additions, so
/// two players taking a GPU from the same case leave it two GPUs lighter instead of duplicating one.
/// </summary>
internal static class ItemMerge
{
    /// <summary>Where an item is, not what it is.</summary>
    private static readonly string[] PoseFields = { "Position", "Rotation", "Scale", "WorkbenchBoxDockPath", "SelectedGpuStockIndex" };

    /// <summary>Child lists holding the item's contents; parallel lists (one entry per GPU) are merged as pairs.</summary>
    private static readonly string[] ContentLists = { "ProductIds", "GpuBoards" };

    /// <summary>
    /// The item without pose (and, for a container, without contents): two entries with the same identity
    /// can be the same physical item. A plain shipping box is what it holds, so its products stay in.
    /// </summary>
    public static string Identity(JObject item)
    {
        var copy = (JObject)item.DeepClone();
        foreach (var field in IsContainer(item) ? PoseFields.Concat(ContentLists) : PoseFields)
        {
            copy.Remove(field);
        }

        return WorldCanon.Canon(copy);
    }

    /// <summary>A GPU stock case: players take GPUs out of it and pack them in, so its contents change while it stays the same case.</summary>
    public static bool IsContainer(JObject item) => item["IsGpuBoardStockBox"]?.Type == JTokenType.Boolean && (bool)item["IsGpuBoardStockBox"]!;

    /// <summary>Equal in everything but pose (a pure move).</summary>
    /// <summary>How far from the sender's last known place a removed item may be found (drift and physics settle).</summary>
    public const double RemovalMeters = 3.0;

    public static bool SameItem(JObject a, JObject b, string elementPath, WorldRules rules) =>
        WorldCanon.Equal(StripPose(a), StripPose(b), elementPath, rules);

    /// <summary>
    /// Replays the sender's change <paramref name="before"/> -> <paramref name="after"/> onto the target's
    /// version <paramref name="current"/> of the same item. Content removals must still be present in
    /// <paramref name="current"/>; null when one is not (both players took the last GPU).
    /// </summary>
    public static JObject? Rebase(JObject before, JObject after, JObject current, string elementPath)
    {
        var result = (JObject)after.DeepClone();
        if (!Moved(before, after, elementPath))
        {
            CopyPose(current, result);
        }

        if (!IsContainer(after))
        {
            return result;
        }

        return MergeContents(before, after, current, result) ? result : null;
    }

    /// <summary>
    /// Applies removals and additions of an unkeyed item list with item semantics. Each removal is paired
    /// with the addition describing the same item after the edit (if any); a removal that finds no
    /// matching item in <paramref name="target"/> is a conflict and its paired addition is dropped.
    /// </summary>
    public static void Apply(JArray target, IReadOnlyList<JObject> removed, IReadOnlyList<JObject> added, string elementPath, bool force, ref int conflicts)
    {
        var additions = added.ToList();
        foreach (var gone in removed)
        {
            var successor = TakeSuccessor(additions, gone);
            if (!ApplyOne(target, gone, successor, elementPath, force))
            {
                conflicts++;
            }
        }

        foreach (var fresh in additions)
        {
            target.Add(fresh.DeepClone());
        }
    }

    private static bool ApplyOne(JArray target, JObject gone, JObject? successor, string elementPath, bool force)
    {
        var exact = FindExact(target, gone, elementPath);
        if (exact != null)
        {
            Replace(exact, successor);
            return true;
        }

        // A removal (a pickup) takes the same item near where the sender saw it. Identical items are interchangeable,
        // so without this bound a pickup of an item another player already took would delete a different one elsewhere
        // (the sender's scene still showing it): a race is a conflict instead, even for the host's own scene.
        // (Nearest only considers items of the same identity: same kind, and for a GPU case whatever its contents now.)
        var candidate = Nearest(target, gone, c => successor != null ? Rebase(gone, successor, c, elementPath) != null : Distance(Position(c), Position(gone)) <= RemovalMeters);
        if (candidate != null)
        {
            Replace(candidate, successor == null ? null : Rebase(gone, successor, candidate, elementPath));
            return true;
        }

        if (!force || successor == null)
        {
            return false;
        }

        // The host's own scene is truth: take the closest item of the same kind, whatever its contents.
        var fallback = Nearest(target, gone, _ => true);
        if (fallback == null)
        {
            if (successor != null)
            {
                target.Add(successor.DeepClone());
            }

            return true;
        }

        Replace(fallback, successor);
        return true;
    }

    private static void Replace(JObject current, JObject? replacement)
    {
        if (replacement == null)
        {
            current.Remove();
            return;
        }

        current.Replace(replacement.DeepClone());
    }

    private static JObject? TakeSuccessor(List<JObject> additions, JObject gone)
    {
        var identity = Identity(gone);
        var position = Position(gone);
        var best = -1;
        var bestDistance = double.MaxValue;
        for (var i = 0; i < additions.Count; i++)
        {
            if (Identity(additions[i]) != identity)
            {
                continue;
            }

            var distance = Distance(Position(additions[i]), position);
            if (distance < bestDistance)
            {
                best = i;
                bestDistance = distance;
            }
        }

        if (best < 0)
        {
            return null;
        }

        var successor = additions[best];
        additions.RemoveAt(best);
        return successor;
    }

    private static JObject? FindExact(JArray target, JObject wanted, string elementPath) =>
        target.OfType<JObject>().FirstOrDefault(item => WorldCanon.Equal(item, wanted, elementPath, WorldRules.Host));

    private static JObject? Nearest(JArray target, JObject wanted, Func<JObject, bool> accept)
    {
        var identity = Identity(wanted);
        var position = Position(wanted);
        JObject? best = null;
        var bestDistance = double.MaxValue;
        foreach (var item in target.OfType<JObject>())
        {
            if (Identity(item) != identity || !accept(item))
            {
                continue;
            }

            var distance = Distance(Position(item), position);
            if (distance < bestDistance)
            {
                best = item;
                bestDistance = distance;
            }
        }

        return best;
    }

    private static bool Moved(JObject before, JObject after, string elementPath) =>
        PoseFields.Where(f => f != "SelectedGpuStockIndex")
            .Any(field => !WorldCanon.Equal(before[field], after[field], WorldRules.Child(elementPath, field), WorldRules.Host));

    private static void CopyPose(JObject from, JObject to)
    {
        foreach (var field in PoseFields.Where(f => from[f] != null))
        {
            to[field] = from[field]!.DeepClone();
        }
    }

    private static JObject StripPose(JObject item)
    {
        var copy = (JObject)item.DeepClone();
        foreach (var field in PoseFields)
        {
            copy.Remove(field);
        }

        return copy;
    }

    private static bool MergeContents(JObject before, JObject after, JObject current, JObject result)
    {
        var lists = ContentLists.Where(name => before[name] is JArray || after[name] is JArray || current[name] is JArray).ToList();
        if (lists.Count == 0)
        {
            return true;
        }

        var zipped = new[] { before, after, current }.All(item => IsParallel(item, lists));
        var merged = zipped
            ? MergeMultiset(Zip(before, lists), Zip(after, lists), Zip(current, lists))
            : MergeEach(before, after, current, lists);
        if (merged == null)
        {
            return false;
        }

        if (zipped)
        {
            Unzip(merged, lists, result);
            return true;
        }

        for (var i = 0; i < lists.Count; i++)
        {
            result[lists[i]] = merged[i];
        }

        return true;
    }

    private static JArray? MergeEach(JObject before, JObject after, JObject current, List<string> lists)
    {
        var result = new JArray();
        foreach (var name in lists)
        {
            var merged = MergeMultiset(List(before, name), List(after, name), List(current, name));
            if (merged == null)
            {
                return null;
            }

            result.Add(merged);
        }

        return result;
    }

    /// <summary><paramref name="current"/> minus what the sender removed plus what it added; null if a removal is missing.</summary>
    private static JArray? MergeMultiset(JArray before, JArray after, JArray current)
    {
        var remaining = after.Select(WorldCanon.Canon).ToList();
        var removed = new List<string>();
        foreach (var item in before)
        {
            var canon = WorldCanon.Canon(item);
            if (!remaining.Remove(canon))
            {
                removed.Add(canon);
            }
        }

        var result = (JArray)current.DeepClone();
        foreach (var canon in removed)
        {
            var match = result.FirstOrDefault(item => WorldCanon.Canon(item) == canon);
            if (match == null)
            {
                return null;
            }

            match.Remove();
        }

        var addedCanons = remaining;
        foreach (var item in after)
        {
            if (addedCanons.Remove(WorldCanon.Canon(item)))
            {
                result.Add(item.DeepClone());
            }
        }

        return result;
    }

    private static bool IsParallel(JObject item, List<string> lists)
    {
        var counts = lists.Select(name => List(item, name).Count).Distinct().ToList();
        return lists.Count > 1 && counts.Count == 1;
    }

    private static JArray Zip(JObject item, List<string> lists)
    {
        var columns = lists.Select(name => List(item, name)).ToList();
        var rows = new JArray();
        for (var i = 0; i < columns[0].Count; i++)
        {
            rows.Add(new JArray(columns.Select(column => column[i].DeepClone())));
        }

        return rows;
    }

    private static void Unzip(JArray rows, List<string> lists, JObject result)
    {
        for (var c = 0; c < lists.Count; c++)
        {
            result[lists[c]] = new JArray(rows.Select(row => row[c]!.DeepClone()));
        }
    }

    private static JArray List(JObject item, string name) => item[name] as JArray ?? new JArray();

    private static (double X, double Y, double Z) Position(JObject item)
    {
        var p = item["Position"] as JObject;
        return ((double?)p?["x"] ?? 0d, (double?)p?["y"] ?? 0d, (double?)p?["z"] ?? 0d);
    }

    private static double Distance((double X, double Y, double Z) a, (double X, double Y, double Z) b) =>
        Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2) + Math.Pow(a.Z - b.Z, 2));
}
