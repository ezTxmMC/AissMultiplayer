using System;
using Newtonsoft.Json.Linq;

namespace AissMultiplayer.Commands;

/// <summary>Validated reads of command arguments: a guest's packet is untrusted input.</summary>
internal static class CommandArgs
{
    private const int MaxText = 200;

    public static string Text(JObject args, string name)
    {
        var value = args[name];
        if (value == null || value.Type != JTokenType.String)
        {
            throw new ArgumentException($"'{name}' must be text");
        }

        var text = (string)value!;
        return text.Length <= MaxText ? text : text.Substring(0, MaxText);
    }

    public static string? OptionalText(JObject args, string name) => args[name]?.Type == JTokenType.String ? Text(args, name) : null;

    public static float Number(JObject args, string name, float min = float.MinValue, float max = float.MaxValue)
    {
        var value = args[name];
        if (value == null || value.Type is not (JTokenType.Integer or JTokenType.Float))
        {
            throw new ArgumentException($"'{name}' must be a number");
        }

        var number = (double)value;
        if (double.IsNaN(number) || double.IsInfinity(number))
        {
            throw new ArgumentException($"'{name}' must be finite");
        }

        return (float)Math.Max(min, Math.Min(max, number));
    }

    public static int Integer(JObject args, string name, int min = int.MinValue, int max = int.MaxValue)
    {
        var value = args[name];
        if (value == null || value.Type != JTokenType.Integer)
        {
            throw new ArgumentException($"'{name}' must be an integer");
        }

        return (int)Math.Max(min, Math.Min(max, (long)value));
    }

    public static bool Flag(JObject args, string name)
    {
        var value = args[name];
        if (value == null || value.Type != JTokenType.Boolean)
        {
            throw new ArgumentException($"'{name}' must be true or false");
        }

        return (bool)value;
    }

    /// <summary>An enum value the game defines; numbers outside it are refused.</summary>
    public static T Enum<T>(JObject args, string name)
        where T : struct, System.Enum
    {
        var raw = Integer(args, name);
        if (!System.Enum.IsDefined(typeof(T), raw))
        {
            throw new ArgumentException($"'{name}' is not a valid {typeof(T).Name}");
        }

        return (T)(object)raw;
    }
}
