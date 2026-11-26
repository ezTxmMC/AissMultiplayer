using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace AissMultiplayer.World;

/// <summary>Operations on the shared (non per-player) part of a save document.</summary>
internal static class SharedDoc
{
    /// <summary>Patch for every shared key of <paramref name="after"/> that differs from <paramref name="before"/>.</summary>
    public static JObject? Diff(JObject before, JObject after, WorldRules rules)
    {
        var patch = new JObject();
        foreach (var property in after.Properties())
        {
            if (!WorldKeys.IsShared(property.Name))
            {
                continue;
            }

            var sub = JsonPatch.Diff(before[property.Name], property.Value, property.Name, rules);
            if (sub != null)
            {
                patch[property.Name] = sub;
            }
        }

        return patch.Count == 0 ? null : patch;
    }

    /// <summary>Shared keys of <paramref name="after"/> whose value is not noise-equal to <paramref name="before"/>.</summary>
    public static List<string> ChangedKeys(JObject before, JObject after, WorldRules rules) =>
        after.Properties()
            .Where(p => WorldKeys.IsShared(p.Name) && !WorldCanon.Equal(before[p.Name], p.Value, p.Name, rules))
            .Select(p => p.Name)
            .ToList();

    public static JObject Pick(JObject doc, IEnumerable<string> keys)
    {
        var result = new JObject();
        foreach (var key in keys)
        {
            result[key] = doc[key]?.DeepClone();
        }

        return result;
    }

    public static string SharedHash(JObject doc) => WorldCanon.SharedHash(doc);

    /// <summary>Short one-line form of a patch for logs.</summary>
    public static string Describe(JToken? patch, int maxLength = 300)
    {
        var text = patch?.ToString(Newtonsoft.Json.Formatting.None) ?? "null";
        return text.Length <= maxLength ? text : text.Substring(0, maxLength) + "...";
    }
}
