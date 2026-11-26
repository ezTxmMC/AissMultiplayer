using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace AissMultiplayer.World;

/// <summary>
/// Undoes one refused patch's inventory change on top of an inventory that may have changed again since
/// (a three-way revert): every field the patch changed (<c>before -&gt; after</c>) goes back to its
/// <c>before</c> value where the current inventory still has <c>after</c>; a count changed again since is
/// shifted back by the refused patch's own amount; list elements the patch added are removed and the ones it
/// removed come back. Fields the patch did not touch keep their current value. A field the patch changed and a
/// later edit changed in an incompatible way (a slot that now holds something else, or was emptied again) cannot
/// be undone safely and is reported as a conflict: the caller then asks the host to resync instead of guessing.
/// Selection and revision fields only follow the player's hands and keep their current value.
/// </summary>
internal static class InventoryRevert
{
    /// <summary>Counts that may be shifted back by the refused amount when they changed again since.</summary>
    private static readonly HashSet<string> CountFields = new() { "Quantity" };

    /// <summary>UI selection and bookkeeping: never reverted, never a conflict.</summary>
    private static readonly HashSet<string> SoftFields = new() { "SelectedSlotIndex", "SelectedGpuPrefabId", "SelectedUsbId", "SelectedBoardIndex", "Revision" };

    public static JToken Revert(JToken current, JToken before, JToken after, out int conflicts)
    {
        conflicts = 0;
        return RevertToken(current.DeepClone(), before, after, string.Empty, ref conflicts);
    }

    private static JToken RevertToken(JToken current, JToken? before, JToken? after, string name, ref int conflicts)
    {
        if (JToken.DeepEquals(before, after))
        {
            return current;
        }

        if (JToken.DeepEquals(current, after))
        {
            return before?.DeepClone() ?? JValue.CreateNull();
        }

        if (SoftFields.Contains(name))
        {
            return current;
        }

        if (current is JObject currentObject && before is JObject beforeObject && after is JObject afterObject)
        {
            RevertObject(currentObject, beforeObject, afterObject, ref conflicts);
            return currentObject;
        }

        if (current is JArray currentArray && before is JArray beforeArray && after is JArray afterArray)
        {
            return RevertArray(currentArray, beforeArray, afterArray, name, ref conflicts);
        }

        if (CountFields.Contains(name) && WorldCanon.IsNumber(current) && WorldCanon.IsNumber(before) && WorldCanon.IsNumber(after))
        {
            return Shift(current, before!, after!);
        }

        conflicts++;
        return current;
    }

    private static void RevertObject(JObject current, JObject before, JObject after, ref int conflicts)
    {
        var names = before.Properties().Select(p => p.Name).Union(after.Properties().Select(p => p.Name)).ToList();
        foreach (var name in names)
        {
            var reverted = RevertField(current[name], before[name], after[name], name, ref conflicts);
            if (reverted == null)
            {
                current.Remove(name);
            }
            else if (!ReferenceEquals(reverted, current[name]))
            {
                current[name] = reverted;
            }
        }
    }

    private static JToken? RevertField(JToken? current, JToken? before, JToken? after, string name, ref int conflicts)
    {
        if (JToken.DeepEquals(before, after))
        {
            return current;
        }

        if (current == null)
        {
            if (after == null)
            {
                return before?.DeepClone();
            }

            conflicts++;
            return null;
        }

        return RevertToken(current, before, after, name, ref conflicts);
    }

    /// <summary>
    /// Same length on all three sides: a positional list (inventory slots), reverted index by index. Otherwise the
    /// elements the patch added are removed from the current list and the ones it removed are added back.
    /// </summary>
    private static JArray RevertArray(JArray current, JArray before, JArray after, string name, ref int conflicts)
    {
        if (current.Count == before.Count && before.Count == after.Count)
        {
            for (var i = 0; i < current.Count; i++)
            {
                var reverted = RevertToken(current[i], before[i], after[i], name, ref conflicts);
                if (!ReferenceEquals(reverted, current[i]))
                {
                    current[i] = reverted;
                }
            }

            return current;
        }

        var added = Minus(after, before);
        var removed = Minus(before, after);
        foreach (var element in added)
        {
            var index = IndexOf(current, element);
            if (index < 0)
            {
                conflicts++;
                continue;
            }

            current.RemoveAt(index);
        }

        foreach (var element in removed)
        {
            current.Add(element.DeepClone());
        }

        return current;
    }

    /// <summary>Elements of <paramref name="left"/> without a matching element in <paramref name="right"/> (multiset difference).</summary>
    private static List<JToken> Minus(JArray left, JArray right)
    {
        var remaining = right.ToList();
        var result = new List<JToken>();
        foreach (var element in left)
        {
            var match = remaining.FindIndex(other => JToken.DeepEquals(other, element));
            if (match >= 0)
            {
                remaining.RemoveAt(match);
                continue;
            }

            result.Add(element);
        }

        return result;
    }

    private static int IndexOf(JArray list, JToken element)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (JToken.DeepEquals(list[i], element))
            {
                return i;
            }
        }

        return -1;
    }

    private static JValue Shift(JToken current, JToken before, JToken after)
    {
        if (current.Type == JTokenType.Integer && before.Type == JTokenType.Integer && after.Type == JTokenType.Integer)
        {
            return new JValue((long)current - ((long)after - (long)before));
        }

        return new JValue((double)current - ((double)after - (double)before));
    }
}
