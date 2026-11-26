using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace AissMultiplayer.Hardware.Incremental;

internal enum HardwareOpKind
{
    RemoveBox,
    RemoveLooseGpu,
    RemoveRackGpu,
    RemoveShelfGpu,
    RemoveLooseUnit,
    RemovePlaceable,
    AddPlaceable,
    MovePlaceable,
    RebuildRack,
    AddLooseUnit,
    MoveLooseUnit,
    AddRackGpu,
    AddShelfGpu,
    AddLooseGpu,
    MoveLooseGpu,
    MoveBox,
    AddBox,
}

/// <summary>
/// One targeted change. <see cref="Before"/> is the entry as the scene shows it now (to find the object),
/// <see cref="After"/> the entry it must become; <see cref="Owner"/> is the rack or shelf id for slot changes.
/// </summary>
internal sealed class HardwareOp
{
    public HardwareOp(HardwareOpKind kind, JObject? before, JObject? after, string owner = "")
    {
        Kind = kind;
        Before = before;
        After = after;
        Owner = owner;
    }

    public HardwareOpKind Kind { get; }
    public JObject? Before { get; }
    public JObject? After { get; }
    public string Owner { get; }

    public override string ToString() => Owner.Length == 0 ? Kind.ToString() : $"{Kind}({Owner})";
}

/// <summary>
/// The changes between two hardware layouts as targeted operations, in the order the game's own load
/// uses (removals first so slots free up, then structure, then contents), or the reason only a full
/// restore can apply them.
/// </summary>
internal sealed class HardwarePlan
{
    private readonly List<HardwareOp> _ops = new();

    public IReadOnlyList<HardwareOp> Ops => _ops.OrderBy(op => (int)op.Kind).ToList();

    public string? FallbackReason { get; private set; }

    public bool IsEmpty => _ops.Count == 0 && FallbackReason == null;

    public int Count(HardwareOpKind kind) => _ops.Count(op => op.Kind == kind);

    public void Add(HardwareOpKind kind, JObject? before, JObject? after, string owner = "") => _ops.Add(new HardwareOp(kind, before, after, owner));

    /// <summary>The first reason wins; once set, the plan is only a fallback.</summary>
    public void Fallback(string reason) => FallbackReason ??= reason;

    public string Describe() =>
        FallbackReason != null
            ? $"full ({FallbackReason})"
            : string.Join(" ", _ops.GroupBy(op => op.Kind).OrderBy(g => (int)g.Key).Select(g => $"{g.Key}x{g.Count()}"));
}
