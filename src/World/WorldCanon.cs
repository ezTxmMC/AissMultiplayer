using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;

namespace AissMultiplayer.World;

/// <summary>
/// Noise-tolerant equality and a canonical text form for save documents. Re-capturing a restored
/// scene reorders lists (unsorted scene queries, set-backed collections), rounds floats through
/// float32 and lets physics settle items by millimetres; none of that counts as a change. Stored
/// documents keep their original order; the canonical form is only used for comparing.
/// </summary>
internal static class WorldCanon
{
    private const double AbsoluteTolerance = 5e-5;
    private const double Float32Range = 1e5;
    private const double PositionTolerance = 0.01;
    private const double RotationDotTolerance = 0.9998;
    private const int CanonDecimals = 4;

    private static readonly string[] VectorAxes = { "x", "y", "z" };
    private static readonly string[] QuaternionAxes = { "x", "y", "z", "w" };

    public static bool Equal(JToken? a, JToken? b, string path, WorldRules rules)
    {
        if (rules.Skips(path))
        {
            return true;
        }

        if (IsNull(a) || IsNull(b))
        {
            return IsNull(a) && IsNull(b);
        }

        if (IsNumber(a) && IsNumber(b))
        {
            return NumbersEqual((double)a!, (double)b!);
        }

        if (a is JObject objectA && b is JObject objectB)
        {
            return ObjectsEqual(objectA, objectB, path, rules);
        }

        if (a is JArray arrayA && b is JArray arrayB)
        {
            return ArraysEqual(arrayA, arrayB, path, rules);
        }

        return JToken.DeepEquals(a, b);
    }

    /// <summary>Equal within float32 precision (for values a float field can hold) or an absolute 5e-5.</summary>
    public static bool NumbersEqual(double a, double b)
    {
        if (Math.Abs(a - b) <= AbsoluteTolerance)
        {
            return true;
        }

        return Math.Max(Math.Abs(a), Math.Abs(b)) < Float32Range && (float)a == (float)b;
    }

    /// <summary>Stable text form: sorted properties, element order ignored for object and string lists, numbers rounded.</summary>
    public static string Canon(JToken? token)
    {
        var builder = new StringBuilder();
        AppendCanon(builder, token, stripNumbers: false);
        return builder.ToString();
    }

    /// <summary>Canonical form with every number replaced by '#': elements that only differ by drift share a shape.</summary>
    public static string Shape(JToken token)
    {
        var builder = new StringBuilder();
        AppendCanon(builder, token, stripNumbers: true);
        return builder.ToString();
    }

    public static string Hash(JToken token) => HashText(Canon(token));

    /// <summary>Hash over the shared top-level fields, skipping per-player and derived values.</summary>
    /// <summary>
    /// Fingerprint of the shared fields: the hash of each field's canonical text, combined in key order. Both
    /// sides compare it every few seconds, so each field's hash is cached per value object: shared documents
    /// replace a field's value when it changes (merges work on copies) and never edit it in place, so an
    /// unchanged object has an unchanged hash and only the fields that changed are canonicalised again.
    /// </summary>
    public static string SharedHash(JObject doc)
    {
        var builder = new StringBuilder();
        foreach (var property in doc.Properties().OrderBy(p => p.Name, StringComparer.Ordinal))
        {
            if (!WorldKeys.IsShared(property.Name) || WorldRules.Host.Skips(property.Name))
            {
                continue;
            }

            builder.Append(property.Name).Append('=').Append(FieldHash(property.Value)).Append(';');
        }

        return HashText(builder.ToString());
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<JToken, string> FieldHashes = new();

    private static string FieldHash(JToken value)
    {
        if (FieldHashes.TryGetValue(value, out var cached))
        {
            return cached;
        }

        var builder = new StringBuilder();
        AppendCanon(builder, value, stripNumbers: false);
        var hash = HashText(builder.ToString());
        FieldHashes.Add(value, hash);
        return hash;
    }

    public static bool IsNumber(JToken? token) => token is { Type: JTokenType.Integer or JTokenType.Float };

    public static bool IsNull(JToken? token) => token == null || token.Type is JTokenType.Null or JTokenType.Undefined;

    public static bool IsPrimitive(JToken token) => token is JValue;

    /// <summary>String lists merge and compare as sets unless their path says order matters.</summary>
    public static bool IsSetLike(string path, JArray before, JArray after) =>
        !WorldRules.IsPositional(path) && before.Concat(after).All(t => t.Type == JTokenType.String);

    private static bool ObjectsEqual(JObject a, JObject b, string path, WorldRules rules)
    {
        var field = WorldRules.LastSegment(path);
        if (WorldKeys.PositionFields.Contains(field) && IsVector(a) && IsVector(b))
        {
            return VectorsEqual(a, b);
        }

        if (field.EndsWith("Rotation", StringComparison.Ordinal) && IsQuaternion(a) && IsQuaternion(b))
        {
            return QuaternionsEqual(a, b);
        }

        foreach (var property in a.Properties())
        {
            if (!Equal(property.Value, b[property.Name], WorldRules.Child(path, property.Name), rules))
            {
                return false;
            }
        }

        return b.Properties().All(p => a.ContainsKey(p.Name) || Equal(null, p.Value, WorldRules.Child(path, p.Name), rules));
    }

    private static bool ArraysEqual(JArray a, JArray b, string path, WorldRules rules)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        var elementPath = WorldRules.Element(path);
        if (a.All(IsPrimitive) && b.All(IsPrimitive))
        {
            return IsSetLike(path, a, b)
                ? a.Select(Canon).OrderBy(s => s, StringComparer.Ordinal).SequenceEqual(b.Select(Canon).OrderBy(s => s, StringComparer.Ordinal))
                : a.Zip(b, (x, y) => Equal(x, y, elementPath, rules)).All(equal => equal);
        }

        if (WorldRules.IsPositional(path))
        {
            return a.Zip(b, (x, y) => Equal(x, y, elementPath, rules)).All(equal => equal);
        }

        var key = JsonPatch.ElementKey(path, a, b);
        return key == null ? MultisetEqual(a, b, elementPath, rules) : KeyedEqual(a, b, key, elementPath, rules);
    }

    private static bool KeyedEqual(JArray a, JArray b, string key, string elementPath, WorldRules rules)
    {
        var byId = b.Children<JObject>().ToDictionary(e => JsonPatch.IdOf(e, key)!, StringComparer.Ordinal);
        foreach (var element in a.Children<JObject>())
        {
            if (!byId.TryGetValue(JsonPatch.IdOf(element, key)!, out var other) || !Equal(element, other, elementPath, rules))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Same elements in any order: same-index pairs first, then a greedy search for the rest.</summary>
    private static bool MultisetEqual(JArray a, JArray b, string elementPath, WorldRules rules)
    {
        var unmatchedA = new List<JToken>();
        var unmatchedB = new List<JToken>();
        for (var i = 0; i < a.Count; i++)
        {
            if (Equal(a[i], b[i], elementPath, rules))
            {
                continue;
            }

            unmatchedA.Add(a[i]);
            unmatchedB.Add(b[i]);
        }

        foreach (var element in unmatchedA)
        {
            var index = unmatchedB.FindIndex(other => Equal(element, other, elementPath, rules));
            if (index < 0)
            {
                return false;
            }

            unmatchedB.RemoveAt(index);
        }

        return true;
    }

    private static bool IsVector(JObject value) => IsNumber(value["x"]) && IsNumber(value["y"]) && IsNumber(value["z"]);

    private static bool IsQuaternion(JObject value) => IsVector(value) && IsNumber(value["w"]);

    private static bool VectorsEqual(JObject a, JObject b) =>
        VectorAxes.All(axis => Math.Abs((double)a[axis]! - (double)b[axis]!) <= PositionTolerance);

    /// <summary>q and -q are the same rotation; tiny settle wobble is ignored.</summary>
    private static bool QuaternionsEqual(JObject a, JObject b)
    {
        var axes = QuaternionAxes;
        if (axes.All(axis => NumbersEqual((double)a[axis]!, (double)b[axis]!)))
        {
            return true;
        }

        var dot = axes.Sum(axis => (double)a[axis]! * (double)b[axis]!);
        var norms = Math.Sqrt(axes.Sum(axis => Math.Pow((double)a[axis]!, 2)) * axes.Sum(axis => Math.Pow((double)b[axis]!, 2)));
        return norms > 0.25 && Math.Abs(dot) / norms >= RotationDotTolerance;
    }

    private static string HashText(string text)
    {
#pragma warning disable CA5350 // Content fingerprint only, not security.
        using var sha = System.Security.Cryptography.SHA1.Create();
#pragma warning restore CA5350
        var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(text));
        return BitConverter.ToString(bytes, 0, 8).Replace("-", string.Empty);
    }

    private static void AppendCanon(StringBuilder builder, JToken? token, bool stripNumbers)
    {
        switch (token)
        {
            case null:
                builder.Append("null");
                return;
            case JObject obj:
                builder.Append('{');
                foreach (var property in obj.Properties().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    builder.Append(property.Name).Append(':');
                    AppendCanon(builder, property.Value, stripNumbers);
                    builder.Append(',');
                }

                builder.Append('}');
                return;
            case JArray array:
                AppendArray(builder, array, stripNumbers);
                return;
        }

        if (IsNumber(token))
        {
            builder.Append(stripNumbers ? "#" : NumberText((double)token));
            return;
        }

        builder.Append(token.ToString(Newtonsoft.Json.Formatting.None));
    }

    private static void AppendArray(StringBuilder builder, JArray array, bool stripNumbers)
    {
        var items = array.Select(item =>
        {
            var inner = new StringBuilder();
            AppendCanon(inner, item, stripNumbers);
            return inner.ToString();
        });
        var unordered = array.All(item => item is JObject || item.Type == JTokenType.String);
        builder.Append('[');
        foreach (var item in unordered ? items.OrderBy(s => s, StringComparer.Ordinal) : items)
        {
            builder.Append(item).Append(',');
        }

        builder.Append(']');
    }

    private static string NumberText(double value)
    {
        var quantised = Math.Abs(value) < Float32Range ? (double)(float)value : value;
        var text = Math.Round(quantised, CanonDecimals).ToString("R", CultureInfo.InvariantCulture);
        return text == "-0" ? "0" : text;
    }
}
