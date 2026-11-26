using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace AissMultiplayer.World;

[Flags]
internal enum PathFlags
{
    None = 0,
    Ignored = 1,
    HostOnly = 2,
    Accumulator = 4,
    Positional = 8,
    GuestDelta = 16,
    CommandOnly = 32,
    Max = 64,
}

/// <summary>
/// Per-path treatment of the save document (see <see cref="WorldKeys"/>). An instance decides which
/// paths a comparison or diff skips: the host skips only derived values, a guest also skips
/// the host's simulation state so it never sends it back.
/// </summary>
internal sealed class WorldRules
{
    private static readonly (Regex Pattern, PathFlags Flag)[] Patterns = BuildPatterns();
    private static readonly Dictionary<string, PathFlags> Cache = new(StringComparer.Ordinal);

    private readonly PathFlags _skipped;
    private readonly bool _sendsDeltas;

    public static readonly WorldRules Host = new(PathFlags.Ignored);

    /// <summary>What a guest's edit may touch without being urgent for others: host simulation state is skipped.</summary>
    public static readonly WorldRules Guest = new(PathFlags.Ignored | PathFlags.HostOnly);

    /// <summary>What a guest sends: no host simulation state, no command-only state, but its own deltas of host counters.</summary>
    public static readonly WorldRules GuestOutbound = new(PathFlags.Ignored | PathFlags.HostOnly | PathFlags.CommandOnly, sendsDeltas: true);

    /// <summary>Compares everything, including derived values.</summary>
    public static readonly WorldRules Exact = new(PathFlags.None);

    private WorldRules(PathFlags skipped, bool sendsDeltas = false)
    {
        _skipped = skipped;
        _sendsDeltas = sendsDeltas;
    }

    public bool Skips(string path)
    {
        var flags = Flags(path);
        if (_sendsDeltas && (flags & PathFlags.GuestDelta) != 0 && (flags & PathFlags.Ignored) == 0)
        {
            return false;
        }

        return (flags & _skipped) != 0;
    }

    public static PathFlags Flags(string path)
    {
        if (Cache.TryGetValue(path, out var cached))
        {
            return cached;
        }

        var flags = PathFlags.None;
        foreach (var (pattern, flag) in Patterns)
        {
            if (pattern.IsMatch(path))
            {
                flags |= flag;
            }
        }

        Cache[path] = flags;
        return flags;
    }

    public static bool IsAccumulator(string path) => (Flags(path) & PathFlags.Accumulator) != 0;

    public static bool IsMax(string path) => (Flags(path) & PathFlags.Max) != 0;

    public static bool IsHostOnly(string path) => (Flags(path) & PathFlags.HostOnly) != 0;

    public static bool IsPositional(string path) => (Flags(path) & PathFlags.Positional) != 0;

    public static string? ListKey(string listPath) => WorldKeys.ListKeys.TryGetValue(listPath, out var key) ? key : null;

    public static string Child(string parent, string name) => parent.Length == 0 ? name : parent + "." + name;

    public static string Element(string listPath) => listPath + "[]";

    public static string LastSegment(string path)
    {
        var dot = path.LastIndexOf('.');
        return dot < 0 ? path : path.Substring(dot + 1);
    }

    private static (Regex, PathFlags)[] BuildPatterns() =>
        WorldKeys.IgnoredPaths.Select(p => (Compile(p), PathFlags.Ignored))
            .Concat(WorldKeys.HostOnlyPaths.Select(p => (Compile(p), PathFlags.HostOnly)))
            .Concat(WorldKeys.AccumulatorPaths.Select(p => (Compile(p), PathFlags.Accumulator)))
            .Concat(WorldKeys.PositionalArrayPaths.Select(p => (Compile(p), PathFlags.Positional)))
            .Concat(WorldKeys.GuestDeltaPaths.Select(p => (Compile(p), PathFlags.GuestDelta)))
            .Concat(WorldKeys.CommandOnlyPaths.Select(p => (Compile(p), PathFlags.CommandOnly)))
            .Concat(WorldKeys.MaxPaths.Select(p => (Compile(p), PathFlags.Max)))
            .ToArray();

    /// <summary>A pattern matches its own path and everything below it.</summary>
    private static Regex Compile(string pattern)
    {
        var body = Regex.Escape(pattern).Replace("\\*", "[^.\\[]*");
        return new Regex("^" + body + "(?:[.\\[].*)?$", RegexOptions.CultureInvariant);
    }
}
