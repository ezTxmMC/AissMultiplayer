using System;
using Newtonsoft.Json.Linq;

namespace AissMultiplayer.World;

/// <summary>
/// Facility level and XP merge as one quantity: the total XP earned. Merged field by field, two players who
/// both level up at once conflict on the level (a guarded set) while their XP deltas (which include the reset
/// at the level-up) add up to nonsense. Every patch touching either field is rewritten into total-XP terms:
/// the sender's change of total XP is added to the world's total, and the level and remaining XP are derived
/// again with the game's own curve, exactly as its load does (<c>ApplyAccumulatedXp</c>). Penalties never take
/// a level away (the game clamps XP at 0 without levelling down), so the result never drops below the world's
/// current level. Pure: the curve and the level cap are passed in.
/// </summary>
internal static class FacilityXp
{
    public const string Level = "FacilityLevel";
    public const string Xp = "FacilityCurrentXp";
    private const int MaxLevelSteps = 100_000;

    /// <summary>
    /// Rewrites the level/XP part of <paramref name="patch"/> (in place) into guarded sets against
    /// <paramref name="world"/>'s values. Returns false when the patch touches neither field or cannot be read.
    /// </summary>
    public static bool Rewrite(JObject patch, JObject world, Func<int, int> nextLevelXp, int maxLevel)
    {
        var levelOp = patch[Level] as JObject;
        var xpOp = patch[Xp] as JObject;
        if (levelOp == null && xpOp == null)
        {
            return false;
        }

        if (!TryXpDelta(xpOp, out var xpDelta) || !TryLevels(levelOp, out var levelBefore, out var levelAfter))
        {
            return false;
        }

        var delta = xpDelta + Cumulative(levelAfter, nextLevelXp) - Cumulative(levelBefore, nextLevelXp);
        var worldLevel = Math.Max(1, ReadInt(world[Level]) ?? 1);
        var worldXp = Math.Max(0L, ReadLong(world[Xp]) ?? 0L);
        var floor = Cumulative(worldLevel, nextLevelXp);
        var total = Math.Max(floor, floor + worldXp + delta);
        var (level, xp) = Derive(total, nextLevelXp, maxLevel);
        patch[Level] = Set(new JValue(level), world[Level]);
        patch[Xp] = Set(new JValue(xp), world[Xp]);
        return true;
    }

    /// <summary>Total XP of the levels below <paramref name="level"/> (level 1 starts at 0).</summary>
    public static long Cumulative(int level, Func<int, int> nextLevelXp)
    {
        var total = 0L;
        for (var l = 1; l < level && l < MaxLevelSteps; l++)
        {
            total += Math.Max(1, nextLevelXp(l));
        }

        return total;
    }

    /// <summary>Level and XP within it for a total, capped like the demo caps them (XP stays below the next level).</summary>
    public static (int Level, long Xp) Derive(long total, Func<int, int> nextLevelXp, int maxLevel)
    {
        var level = 1;
        var rest = Math.Max(0L, total);
        while (level < maxLevel && level < MaxLevelSteps)
        {
            var next = Math.Max(1, nextLevelXp(level));
            if (rest < next)
            {
                break;
            }

            rest -= next;
            level++;
        }

        if (level >= maxLevel)
        {
            rest = Math.Min(rest, Math.Max(1, nextLevelXp(level)) - 1L);
        }

        return (level, Math.Min(int.MaxValue, rest));
    }

    private static bool TryXpDelta(JObject? op, out long delta)
    {
        delta = 0;
        if (op == null)
        {
            return true;
        }

        if (op["n"] is JValue add && WorldCanon.IsNumber(add))
        {
            delta = (long)Math.Round((double)add);
            return true;
        }

        if (op["s"] is JValue set && WorldCanon.IsNumber(set))
        {
            delta = (long)Math.Round((double)set) - (ReadLong(op["b"]) ?? 0L);
            return true;
        }

        return false;
    }

    private static bool TryLevels(JObject? op, out int before, out int after)
    {
        before = after = 1;
        if (op == null)
        {
            return true;
        }

        var to = ReadInt(op["s"]);
        if (to == null)
        {
            return false;
        }

        after = Math.Max(1, to.Value);
        before = Math.Max(1, ReadInt(op["b"]) ?? after);
        return true;
    }

    private static JObject Set(JToken value, JToken? before) => new() { ["s"] = value, ["b"] = before?.DeepClone() ?? JValue.CreateNull() };

    private static int? ReadInt(JToken? token) => WorldCanon.IsNumber(token) ? (int)Math.Round((double)token!) : null;

    private static long? ReadLong(JToken? token) => WorldCanon.IsNumber(token) ? (long)Math.Round((double)token!) : null;
}
