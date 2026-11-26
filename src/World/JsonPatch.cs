using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace AissMultiplayer.World;

/// <summary>
/// Three-way merge primitives over save-game JSON. A patch records what one player changed
/// relative to the state they last saw, so it can be replayed onto a newer authoritative state.
/// Accumulator numbers (wallet, XP) merge additively; every other value is a guarded set that
/// only applies if the target still holds the value the patch started from. Keyed lists merge
/// per element; unkeyed lists merge as multisets with a bounded fuzzy match for float drift.
/// Equality is noise-tolerant (<see cref="WorldCanon"/>), so capture noise produces no patch.
/// </summary>
internal static class JsonPatch
{
    private const string SetOp = "s";
    private const string SetBefore = "b";
    private const string AddOp = "n";
    private const string AddResult = "v";
    private const string ObjectOp = "o";
    private const string KeyedOp = "k";
    private const string MultisetOp = "m";
    private const string IndexedOp = "i";
    private const string RemoveList = "r";
    private const string AddList = "a";
    private const string UpdateList = "u";
    private const string Predecessors = "p";
    private const int MergeDecimals = 6;

    /// <summary>A removed element may be matched to one that drifted by at most this much per number.</summary>
    private const double FuzzyTolerance = 0.05;

    private static readonly string[] TypeKeyFragments =
    {
        "Type", "Prefab", "Product", "Sku", "Profile", "Architecture", "Selected", "Current", "Assigned",
        "Source", "Carrier", "Finish", "Track", "Wallpaper", "Model", "Coin", "Domain",
    };

    public static JObject? Diff(JToken? before, JToken? after) => Diff(before, after, string.Empty, WorldRules.Host);

    public static JObject? Diff(JToken? before, JToken? after, string path, WorldRules rules)
    {
        if (WorldCanon.Equal(before, after, path, rules))
        {
            return null;
        }

        if (before is JObject beforeObject && after is JObject afterObject)
        {
            return DiffObject(beforeObject, afterObject, path, rules);
        }

        if (WorldCanon.IsNumber(before) && WorldCanon.IsNumber(after) && WorldRules.IsAccumulator(path))
        {
            return new JObject { [AddOp] = Subtract(after!, before!), [AddResult] = after!.DeepClone() };
        }

        if (before is JArray beforeArray && after is JArray afterArray)
        {
            return DiffArray(beforeArray, afterArray, path, rules);
        }

        return Set(after, before);
    }

    public static JToken Apply(JToken? target, JObject patch, ref int conflicts) =>
        Apply(target, patch, string.Empty, WorldRules.Host, force: false, ref conflicts);

    /// <summary>
    /// Applies a patch and returns the merged value; <paramref name="target"/> may be modified in place,
    /// so pass a copy. Unresolvable edits are counted in <paramref name="conflicts"/> and leave the
    /// target's value. <paramref name="force"/> lets guarded sets win anyway (the host's own scene is truth).
    /// </summary>
    public static JToken Apply(JToken? target, JObject patch, string path, WorldRules rules, bool force, ref int conflicts)
    {
        if (patch.TryGetValue(SetOp, out var set))
        {
            return ApplySet(target, set, patch, path, rules, force, ref conflicts);
        }

        if (patch.TryGetValue(AddOp, out var delta))
        {
            return ApplyAdd(target, delta, patch[AddResult], force, ref conflicts);
        }

        if (patch.TryGetValue(ObjectOp, out var fields))
        {
            return ApplyObject(target as JObject, (JObject)fields, path, rules, force, ref conflicts);
        }

        if (patch.TryGetValue(IndexedOp, out var slots))
        {
            return ApplyIndexed(target as JArray, (JObject)slots!, path, rules, force, ref conflicts);
        }

        if (patch.TryGetValue(KeyedOp, out var key))
        {
            return ApplyKeyed(target as JArray, (string)key!, patch, path, rules, force, ref conflicts);
        }

        if (patch.ContainsKey(MultisetOp) && WorldKeys.LastWriterWinsLists.Contains(path))
        {
            return ApplyItems(target as JArray, patch, path, force, ref conflicts);
        }

        if (patch.ContainsKey(MultisetOp))
        {
            return ApplyMultiset(target as JArray, patch, force, ref conflicts);
        }

        conflicts++;
        return target ?? JValue.CreateNull();
    }

    public static string Hash(JToken token) => WorldCanon.Hash(token);

    [ThreadStatic]
    private static int _sameValueRaces;

    /// <summary>
    /// Guarded sets applied since <see cref="ResetRaces"/> whose target had already moved to exactly the
    /// patch's value (two players made the same change concurrently). Not conflicts: as state both agree.
    /// </summary>
    public static int SameValueRaces => _sameValueRaces;

    public static void ResetRaces() => _sameValueRaces = 0;

    /// <summary>Instance key for a list: the configured one or a detected unique *Id field, if every element has a unique value.</summary>
    public static string? ElementKey(string listPath, JArray before, JArray after)
    {
        var elements = before.Concat(after).ToList();
        if (elements.Count == 0 || elements.Any(e => e is not JObject))
        {
            return null;
        }

        var configured = WorldRules.ListKey(listPath);
        if (configured != null)
        {
            return IsUniqueKey(before, configured) && IsUniqueKey(after, configured) ? configured : null;
        }

        var candidates = ((JObject)elements[0]).Properties()
            .Select(p => p.Name)
            .Where(IsInstanceKeyName)
            .OrderBy(name => name, StringComparer.Ordinal);
        return candidates.FirstOrDefault(name => IsUniqueKey(before, name) && IsUniqueKey(after, name));
    }

    /// <summary>
    /// Element id as text: non-empty strings and integers qualify. A composite key (<c>A+B</c>, for lists whose
    /// elements are identified by several fields) joins every part's id and is null when any part is missing.
    /// </summary>
    /// <summary>
    /// True when <paramref name="patch"/> only adds to accumulator numbers (no set, no element added or removed):
    /// such a difference is always a quantity someone changed, never a lossy round trip of a value.
    /// </summary>
    public static bool OnlyAdds(JToken? patch)
    {
        if (patch is not JObject op)
        {
            return false;
        }

        if (op.ContainsKey(AddOp))
        {
            return true;
        }

        if (op[ObjectOp] is JObject fields)
        {
            return fields.Count > 0 && fields.Properties().All(f => OnlyAdds(f.Value));
        }

        if (op.ContainsKey(KeyedOp))
        {
            return op[RemoveList] is JArray { Count: 0 } && op[AddList] is JArray { Count: 0 } && op[UpdateList] is JObject { Count: > 0 } updates
                && updates.Properties().All(u => OnlyAdds(u.Value));
        }

        return false;
    }

    public static string? IdOf(JObject element, string key)
    {
        if (key == WorldKeys.DatasetPackIdentity)
        {
            return DatasetPackId(element);
        }

        if (key.IndexOf('+') < 0)
        {
            return PartIdOf(element, key);
        }

        var parts = key.Split('+').Select(part => PartIdOf(element, part)).ToList();
        return parts.Any(part => part == null) ? null : string.Join("+", parts);
    }

    /// <summary>
    /// The game's own identity of a dataset pack (<c>DatasetInventoryManager.FindMergeTarget</c>): a unique pack is
    /// itself, every other pack is the one pack of its stage, source kind, domain and profile. Two players creating
    /// "the" pack for the same data at the same time thus create one element, whose amounts add up.
    /// </summary>
    private static string? DatasetPackId(JObject element)
    {
        if (element["IsUnique"] is JValue { Type: JTokenType.Boolean } unique && (bool)unique)
        {
            return PartIdOf(element, "Id") is { } id ? "unique:" + id : null;
        }

        var parts = new[] { "Stage", "SourceKind", "LegacyDomain" }.Select(part => PartIdOf(element, part)).ToList();
        if (parts.Any(part => part == null))
        {
            return null;
        }

        var profile = element["ProfileId"] is JValue { Type: JTokenType.String } text ? ((string?)text ?? string.Empty).ToLowerInvariant() : string.Empty;
        return "merge:" + string.Join("+", parts) + "+" + profile;
    }

    private static string? PartIdOf(JObject element, string key) => element[key] switch
    {
        JValue { Type: JTokenType.String } text when !string.IsNullOrEmpty((string?)text) => (string?)text,
        JValue { Type: JTokenType.Integer } number => ((long)number).ToString(System.Globalization.CultureInfo.InvariantCulture),
        _ => null,
    };

    private static JObject Set(JToken? after, JToken? before) =>
        new() { [SetOp] = after?.DeepClone() ?? JValue.CreateNull(), [SetBefore] = before?.DeepClone() ?? JValue.CreateNull() };

    private static JObject? DiffObject(JObject before, JObject after, string path, WorldRules rules)
    {
        var fields = new JObject();
        foreach (var property in after.Properties())
        {
            var sub = Diff(before[property.Name], property.Value, WorldRules.Child(path, property.Name), rules);
            if (sub != null)
            {
                fields[property.Name] = sub;
            }
        }

        return fields.Count == 0 ? null : new JObject { [ObjectOp] = fields };
    }

    private static JObject? DiffArray(JArray before, JArray after, string path, WorldRules rules)
    {
        if (before.All(WorldCanon.IsPrimitive) && after.All(WorldCanon.IsPrimitive))
        {
            return WorldCanon.IsSetLike(path, before, after) ? DiffMultiset(before, after, path, rules) : Set(after, before);
        }

        if (WorldRules.IsPositional(path))
        {
            return DiffIndexed(before, after, path, rules);
        }

        var key = ElementKey(path, before, after);
        return key == null ? DiffMultiset(before, after, path, rules) : DiffKeyed(before, after, key, path, rules);
    }

    /// <summary>
    /// A list whose index is meaningful (store slots): elements are diffed per index, so the element path's rules
    /// still apply to their fields; a change of length replaces the list whole.
    /// </summary>
    private static JObject? DiffIndexed(JArray before, JArray after, string path, WorldRules rules)
    {
        if (before.Count != after.Count)
        {
            return Set(after, before);
        }

        var slots = new JObject();
        for (var i = 0; i < after.Count; i++)
        {
            AddIfPresent(slots, i.ToString(System.Globalization.CultureInfo.InvariantCulture), Diff(before[i], after[i], WorldRules.Element(path), rules));
        }

        return slots.Count == 0 ? null : new JObject { [IndexedOp] = slots };
    }

    private static JToken ApplyIndexed(JArray? target, JObject slots, string path, WorldRules rules, bool force, ref int conflicts)
    {
        if (target == null)
        {
            conflicts++;
            return JValue.CreateNull();
        }

        foreach (var slot in slots.Properties())
        {
            var index = int.Parse(slot.Name, System.Globalization.CultureInfo.InvariantCulture);
            if (index < 0 || index >= target.Count)
            {
                conflicts++;
                continue;
            }

            var merged = Apply(target[index], (JObject)slot.Value, WorldRules.Element(path), rules, force, ref conflicts);
            if (!ReferenceEquals(merged, target[index]))
            {
                target[index] = merged;
            }
        }

        return target;
    }

    private static JObject? DiffKeyed(JArray before, JArray after, string key, string path, WorldRules rules)
    {
        var beforeById = before.Children<JObject>().ToDictionary(e => IdOf(e, key)!, StringComparer.Ordinal);
        var afterIds = new HashSet<string>(StringComparer.Ordinal);
        var updates = new JObject();
        var added = new JArray();
        var predecessors = new JObject();
        var previous = string.Empty;
        foreach (var element in after.Children<JObject>())
        {
            var id = IdOf(element, key)!;
            afterIds.Add(id);
            if (!beforeById.TryGetValue(id, out var old))
            {
                added.Add(element.DeepClone());
                predecessors[id] = previous;
                previous = id;
                continue;
            }

            AddIfPresent(updates, id, Diff(old, element, WorldRules.Element(path), rules));
            previous = id;
        }

        var removed = new JArray(beforeById.Keys.Where(id => !afterIds.Contains(id)));
        if (removed.Count == 0 && updates.Count == 0 && added.Count == 0)
        {
            return null;
        }

        return new JObject { [KeyedOp] = key, [RemoveList] = removed, [UpdateList] = updates, [AddList] = added, [Predecessors] = predecessors };
    }

    private static void AddIfPresent(JObject target, string name, JObject? value)
    {
        if (value != null)
        {
            target[name] = value;
        }
    }

    /// <summary>Exact matches pair up first, then elements equal within tolerance; only the rest is removed or added.</summary>
    private static JObject? DiffMultiset(JArray before, JArray after, string path, WorldRules rules)
    {
        var afterUsed = new bool[after.Count];
        var byCanon = new Dictionary<string, Queue<int>>(StringComparer.Ordinal);
        for (var i = 0; i < after.Count; i++)
        {
            var canon = WorldCanon.Canon(after[i]);
            if (!byCanon.TryGetValue(canon, out var queue))
            {
                queue = new Queue<int>();
                byCanon[canon] = queue;
            }

            queue.Enqueue(i);
        }

        var leftover = new List<JToken>();
        foreach (var element in before)
        {
            if (byCanon.TryGetValue(WorldCanon.Canon(element), out var queue) && queue.Count > 0)
            {
                afterUsed[queue.Dequeue()] = true;
                continue;
            }

            leftover.Add(element);
        }

        var elementPath = WorldRules.Element(path);
        var removed = new JArray();
        foreach (var element in leftover)
        {
            var match = FindUnused(after, afterUsed, element, elementPath, rules);
            if (match >= 0)
            {
                afterUsed[match] = true;
                continue;
            }

            removed.Add(element.DeepClone());
        }

        var added = new JArray(after.Where((_, i) => !afterUsed[i]).Select(e => e.DeepClone()));
        if (removed.Count == 0 && added.Count == 0)
        {
            return null;
        }

        return new JObject { [MultisetOp] = 1, [RemoveList] = removed, [AddList] = added };
    }

    private static int FindUnused(JArray items, bool[] used, JToken wanted, string elementPath, WorldRules rules)
    {
        for (var i = 0; i < items.Count; i++)
        {
            if (!used[i] && WorldCanon.Equal(wanted, items[i], elementPath, rules))
            {
                return i;
            }
        }

        return -1;
    }

    private static JToken ApplySet(JToken? target, JToken set, JObject patch, string path, WorldRules rules, bool force, ref int conflicts)
    {
        if (WorldRules.IsMax(path) && WorldCanon.IsNumber(set) && WorldCanon.IsNumber(target))
        {
            // A record that only grows: the larger value wins, whoever sent it and whatever the base was.
            return (double)set >= (double)target! ? set.DeepClone() : target!;
        }

        var guarded = patch.TryGetValue(SetBefore, out var expected);
        if (force || !guarded || WorldCanon.Equal(target, expected, path, rules))
        {
            return set.DeepClone();
        }

        if (WorldCanon.Equal(target, set, path, rules))
        {
            // Someone else made the very same change since this patch's base: harmless as state, but the
            // same purchase made twice (see Merge.PurchaseCheck).
            _sameValueRaces++;
            return set.DeepClone();
        }

        conflicts++;
        return target ?? JValue.CreateNull();
    }

    private static JToken ApplyAdd(JToken? target, JToken delta, JToken? expected, bool force, ref int conflicts)
    {
        if (!WorldCanon.IsNumber(target))
        {
            if (force && expected != null)
            {
                return expected.DeepClone();
            }

            conflicts++;
            return target ?? JValue.CreateNull();
        }

        if (target!.Type == JTokenType.Integer && delta.Type == JTokenType.Integer)
        {
            return new JValue((long)target + (long)delta);
        }

        var sum = (double)target + (double)delta;
        if (expected != null && WorldCanon.IsNumber(expected) && WorldCanon.NumbersEqual(sum, (double)expected))
        {
            return expected.DeepClone();
        }

        return new JValue(Math.Round(sum, MergeDecimals));
    }

    private static JObject ApplyObject(JObject? target, JObject fields, string path, WorldRules rules, bool force, ref int conflicts)
    {
        var result = target ?? new JObject();
        foreach (var property in fields.Properties())
        {
            var current = result[property.Name];
            var merged = Apply(current, (JObject)property.Value, WorldRules.Child(path, property.Name), rules, force, ref conflicts);
            if (!ReferenceEquals(current, merged))
            {
                result[property.Name] = merged;
            }
        }

        return result;
    }

    private static JArray ApplyKeyed(JArray? target, string key, JObject patch, string path, WorldRules rules, bool force, ref int conflicts)
    {
        var result = target ?? new JArray();
        var byId = IndexById(result, key);
        foreach (var id in patch[RemoveList]!.Values<string>())
        {
            if (id == null || !byId.TryGetValue(id, out var gone))
            {
                conflicts++;
                continue;
            }

            gone.ForEach(element => element.Remove());
            byId.Remove(id);
        }

        foreach (var update in ((JObject)patch[UpdateList]!).Properties())
        {
            if (!byId.TryGetValue(update.Name, out var matches))
            {
                conflicts++;
                continue;
            }

            matches[0] = ReplaceWith(matches[0], Apply(matches[0], (JObject)update.Value, WorldRules.Element(path), rules, force, ref conflicts));
            RemoveDuplicates(matches);
        }

        foreach (var added in patch[AddList]!.Children<JObject>())
        {
            // Both players filled the same slot: the second addition is a conflict, not a silent replacement
            // (two GPUs taken for one slot would otherwise leave one of them nowhere).
            var id = IdOf(added, key);
            if (id != null && WorldKeys.AccumulatingLists.Contains(path) && byId.TryGetValue(id, out var same))
            {
                // Both players created the same element (the game merges them the same way): its quantities add up.
                AccumulateInto(same[0], added, WorldRules.Element(path));
                continue;
            }

            if (!force && id != null && byId.TryGetValue(id, out var existing) && !WorldCanon.Equal(existing[0], added, WorldRules.Element(path), rules))
            {
                conflicts++;
                continue;
            }

            InsertKeyed(result, byId, (JObject)added.DeepClone(), key, patch[Predecessors] as JObject);
        }

        return result;
    }

    private static void AccumulateInto(JObject existing, JObject added, string elementPath)
    {
        foreach (var property in added.Properties())
        {
            var current = existing[property.Name];
            if (WorldRules.IsAccumulator(WorldRules.Child(elementPath, property.Name)) && WorldCanon.IsNumber(current) && WorldCanon.IsNumber(property.Value))
            {
                var ignored = 0;
                existing[property.Name] = ApplyAdd(current, property.Value, null, force: false, ref ignored);
            }
        }
    }

    private static Dictionary<string, List<JObject>> IndexById(JArray items, string key)
    {
        var byId = new Dictionary<string, List<JObject>>(StringComparer.Ordinal);
        foreach (var element in items.Children<JObject>())
        {
            var id = IdOf(element, key);
            if (id == null)
            {
                continue;
            }

            if (!byId.TryGetValue(id, out var list))
            {
                list = new List<JObject>();
                byId[id] = list;
            }

            list.Add(element);
        }

        return byId;
    }

    private static JObject ReplaceWith(JObject current, JToken merged)
    {
        if (ReferenceEquals(current, merged) || merged is not JObject replacement)
        {
            return current;
        }

        current.Replace(replacement);
        return replacement;
    }

    /// <summary>Ids must be unique; extra copies (left by an earlier lossy merge) are dropped so they cannot linger.</summary>
    private static void RemoveDuplicates(List<JObject> matches)
    {
        for (var i = matches.Count - 1; i > 0; i--)
        {
            matches[i].Remove();
            matches.RemoveAt(i);
        }
    }

    /// <summary>New elements go after the element that preceded them on the sender's side, so insert-at-front lists keep their order.</summary>
    private static void InsertKeyed(JArray result, Dictionary<string, List<JObject>> byId, JObject element, string key, JObject? predecessors)
    {
        var id = IdOf(element, key);
        if (id != null && byId.TryGetValue(id, out var existing))
        {
            existing[0] = ReplaceWith(existing[0], element);
            return;
        }

        Place(result, byId, element, id == null ? null : (string?)predecessors?[id]);
        if (id != null)
        {
            byId[id] = new List<JObject> { element };
        }
    }

    private static void Place(JArray result, Dictionary<string, List<JObject>> byId, JObject element, string? predecessor)
    {
        if (predecessor == string.Empty)
        {
            result.AddFirst(element);
            return;
        }

        if (predecessor != null && byId.TryGetValue(predecessor, out var anchor))
        {
            anchor[0].AddAfterSelf(element);
            return;
        }

        result.Add(element);
    }

    /// <summary>
    /// Removals match exactly, then within float drift; a forced (host scene) removal finally takes the
    /// closest element with the same content wherever it is. An addition whose paired removal found
    /// nothing is an edit of an element the target no longer has: it is skipped, never duplicated.
    /// </summary>
    private static JArray ApplyMultiset(JArray? target, JObject patch, bool force, ref int conflicts)
    {
        var result = target ?? new JArray();
        var byCanon = new Dictionary<string, List<JToken>>(StringComparer.Ordinal);
        foreach (var item in result)
        {
            var canon = WorldCanon.Canon(item);
            if (!byCanon.TryGetValue(canon, out var list))
            {
                list = new List<JToken>();
                byCanon[canon] = list;
            }

            list.Add(item);
        }

        var unmatched = new List<string>();
        foreach (var removed in patch[RemoveList]!)
        {
            var match = TakeExact(byCanon, removed)
                ?? TakeFuzzy(result, byCanon, removed, FuzzyTolerance)
                ?? (force ? TakeFuzzy(result, byCanon, removed, double.MaxValue) : null);
            if (match == null)
            {
                conflicts++;
                unmatched.Add(WorldCanon.Shape(removed));
                continue;
            }

            match.Remove();
        }

        foreach (var added in patch[AddList]!)
        {
            if (unmatched.Remove(WorldCanon.Shape(added)))
            {
                continue;
            }

            result.Add(added.DeepClone());
        }

        return result;
    }

    /// <summary>Loose physical items: moves are last-writer-wins, contents merge as counted deltas (<see cref="Merge.ItemMerge"/>).</summary>
    private static JArray ApplyItems(JArray? target, JObject patch, string path, bool force, ref int conflicts)
    {
        var result = target ?? new JArray();
        var removed = patch[RemoveList]!.OfType<JObject>().ToList();
        var added = patch[AddList]!.OfType<JObject>().ToList();
        Merge.ItemMerge.Apply(result, removed, added, WorldRules.Element(path), force, ref conflicts);
        return result;
    }

    private static JToken? TakeExact(Dictionary<string, List<JToken>> byCanon, JToken wanted)
    {
        if (!byCanon.TryGetValue(WorldCanon.Canon(wanted), out var list) || list.Count == 0)
        {
            return null;
        }

        var match = list[list.Count - 1];
        list.RemoveAt(list.Count - 1);
        return match;
    }

    /// <summary>Same element with drifted floats (physics settle, re-capture noise): equal shape and every number within tolerance.</summary>
    private static JToken? TakeFuzzy(JArray items, Dictionary<string, List<JToken>> byCanon, JToken wanted, double tolerance)
    {
        var shape = WorldCanon.Shape(wanted);
        var wantedNumbers = Numbers(wanted);
        JToken? best = null;
        var bestDistance = double.MaxValue;
        foreach (var item in items)
        {
            if (WorldCanon.Shape(item) != shape)
            {
                continue;
            }

            var distance = MaxDistance(Numbers(item), wantedNumbers);
            if (distance <= tolerance && distance < bestDistance)
            {
                best = item;
                bestDistance = distance;
            }
        }

        if (best != null && byCanon.TryGetValue(WorldCanon.Canon(best), out var list))
        {
            list.Remove(best);
        }

        return best;
    }

    private static bool IsUniqueKey(JArray items, string name)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var element in items)
        {
            if (element is not JObject obj || IdOf(obj, name) is not { } id || !seen.Add(id))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Names like ProductId or GpuPrefabId describe a kind of thing, not one instance, and must not key a merge.</summary>
    private static bool IsInstanceKeyName(string name)
    {
        if (!name.EndsWith("Id", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return !TypeKeyFragments.Any(fragment => name.IndexOf(fragment, StringComparison.OrdinalIgnoreCase) >= 0);
    }

    private static JValue Subtract(JToken after, JToken before)
    {
        if (after.Type == JTokenType.Integer && before.Type == JTokenType.Integer)
        {
            return new JValue((long)after - (long)before);
        }

        return new JValue((double)after - (double)before);
    }

    private static List<double> Numbers(JToken token)
    {
        var leaves = token is JContainer container ? container.DescendantsAndSelf() : new[] { token };
        return leaves.Where(WorldCanon.IsNumber).Select(leaf => (double)leaf).ToList();
    }

    private static double MaxDistance(List<double> left, List<double> right)
    {
        if (left.Count != right.Count)
        {
            return double.MaxValue;
        }

        var max = 0.0;
        for (var i = 0; i < left.Count; i++)
        {
            max = Math.Max(max, Math.Abs(left[i] - right[i]));
        }

        return max;
    }
}
