using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using AIStartupSimulator.DataCenter.Interaction;
using AIStartupSimulator.DataCenter.Runtime.Systems;
using Newtonsoft.Json.Linq;
using MissingReferenceException = UnityEngine.MissingReferenceException;

namespace AissMultiplayer.Hardware.Incremental;

/// <summary>
/// Applies a remote hardware change to just the objects it touches (<see cref="HardwareDiff"/>). The
/// game's hardware restore rebuilds the whole facility: every rack door closes, every module and tray
/// resets, every GPU respawns, and it costs 70 ms or more. Untouched objects are never visited here, so
/// running jobs keep their GPUs and rack state. When a step fails the caller runs the full restore,
/// which repairs whatever was applied so far.
/// </summary>
internal static class HardwareApply
{
    public static int Incremental { get; private set; }
    public static int Full { get; private set; }
    public static int Failures { get; private set; }
    public static int LastOps { get; private set; }
    public static double LastPlanMs { get; private set; }
    public static double LastApplyMs { get; private set; }
    public static double LastFullMs { get; private set; }
    public static string LastSummary { get; private set; } = "-";

    /// <summary>Time per op kind of the last incremental apply (largest first), e.g. "RebuildRack=330.1 AddPlaceable=12.0".</summary>
    public static string LastOpCosts { get; private set; } = "-";

    private static readonly Dictionary<string, double> OpMs = new(StringComparer.Ordinal);

    /// <summary>
    /// True when the scene now shows <paramref name="target"/>; false (with the reason) when the full restore must run.
    /// Synchronous: the whole plan in this frame (only the monolithic fallback path uses it; remote edits run as
    /// time-sliced <see cref="HardwareJob"/>s).
    /// </summary>
    public static bool TryApply(JToken? current, JToken? target, out string summary)
    {
        var watch = Stopwatch.StartNew();
        if (target is not JObject wanted)
        {
            summary = "no target layout";
            return false;
        }

        var job = HardwareJob.Incremental(current, wanted, out summary);
        LastPlanMs = watch.Elapsed.TotalMilliseconds;
        if (job == null)
        {
            return false;
        }

        watch.Restart();
        var status = job.RunToEnd();
        LastApplyMs = watch.Elapsed.TotalMilliseconds;
        LastOps = job.StepCount;
        if (status != HardwareJob.Status.Done)
        {
            Failures++;
            summary = $"incremental step failed: {job.Failure}";
            Plugin.Log.LogWarning($"hardware restore: {summary}; running the full restore");
            return false;
        }

        RecordJob(job);
        return true;
    }

    /// <summary>A finished incremental job (diagnostics: what each step kind cost).</summary>
    public static void RecordJob(HardwareJob job)
    {
        Incremental++;
        LastOps = job.StepCount;
        LastPlanMs = job.PlanMs;
        LastApplyMs = job.TotalMs;
        LastOpCosts = string.Join(" ", OpMs.OrderByDescending(p => p.Value).Select(p => $"{p.Key}={p.Value:0.0}"));
        LastSummary = $"incremental job {job.Describe()} ({LastOpCosts} ms)";
        OpMs.Clear();
        Plugin.Log.LogInfo($"hardware restore: {LastSummary}");
    }

    /// <summary>One step of a job and its cost, summed per kind until the job is recorded.</summary>
    public static void RecordStep(string kind, double milliseconds)
    {
        OpMs[kind] = (OpMs.TryGetValue(kind, out var sum) ? sum : 0d) + milliseconds;
        if (kind == "SceneIndex")
        {
            SceneIndexMs = milliseconds;
        }
    }

    /// <summary>A job step failed (a repair follows).</summary>
    public static void RecordFailure() => Failures++;

    /// <summary>Counts a full restore and its cost (diagnostics and the A/B measurement).</summary>
    public static void RecordFull(double milliseconds, string reason)
    {
        Full++;
        LastFullMs = milliseconds;
        LastSummary = $"full ({reason}) {milliseconds:0.0}ms";

        // The full job's step times belong to it, not to the next incremental job's breakdown.
        OpMs.Clear();
        Plugin.Log.LogInfo($"hardware restore: {LastSummary}");
    }

    /// <summary>Failures the full restore repairs; anything else is a bug and propagates.</summary>
    public static bool IsRecoverable(Exception ex) =>
        ex is NullReferenceException or InvalidOperationException or ArgumentException or MissingReferenceException
            or IndexOutOfRangeException or KeyNotFoundException or FormatException;

    /// <summary>Building the scene index of the last incremental apply.</summary>
    public static double SceneIndexMs { get; private set; }


    public static string? Step(HardwareOp op, SceneIndex index, GpuPool pool, List<(GpuBoardInteractable Gpu, string Location)> finalize) => op.Kind switch
    {
        HardwareOpKind.RemoveLooseGpu => LooseOps.Remove(index, op.Before!, pool),
        HardwareOpKind.RemoveRackGpu => RackOps.RemoveGpu(index, op.Owner, op.Before!, pool),
        HardwareOpKind.RemoveShelfGpu => RackOps.RemoveShelfGpu(index, op.Owner, op.Before!, pool),
        HardwareOpKind.RemovePlaceable => PlaceableOps.Remove(index, op.Before!),
        HardwareOpKind.AddPlaceable => PlaceableOps.Spawn(index, op.After!),
        HardwareOpKind.MovePlaceable => PlaceableOps.Move(index, op.Before!, op.After!),
        HardwareOpKind.RebuildRack => RackOps.Rebuild(index, op.Owner, op.After!),
        HardwareOpKind.AddRackGpu => RackOps.AddGpu(index, op.Owner, op.After!, pool, finalize),
        HardwareOpKind.AddShelfGpu => RackOps.AddShelfGpu(index, op.Owner, op.After!, pool, finalize),
        HardwareOpKind.MoveLooseGpu => LooseOps.Move(index, op.Before!, op.After!),
        HardwareOpKind.RemoveLooseUnit => LooseOps.RemoveUnit(op.Owner),
        HardwareOpKind.AddLooseUnit => LooseOps.AddUnit(op.After!),
        HardwareOpKind.MoveLooseUnit => LooseOps.MoveUnit(op.Owner, op.After!),
        _ => $"unexpected step {op.Kind}",
    };

    /// <summary>Cheap check of every touched rack: as many GPUs in its slots as its entry lists (the settle re-capture checks the rest).</summary>
    public static string? Verify(HardwarePlan plan, SceneIndex index, JObject target)
    {
        var touched = plan.Ops.Where(op => op.Kind is HardwareOpKind.AddRackGpu or HardwareOpKind.RemoveRackGpu or HardwareOpKind.RebuildRack)
            .Select(op => op.Owner).Distinct(StringComparer.Ordinal);
        var racks = (target["Racks"] as JArray)?.OfType<JObject>().ToDictionary(r => HardwareIdentity.Text(r, "RackId"), StringComparer.Ordinal) ?? new Dictionary<string, JObject>();
        foreach (var id in touched)
        {
            var rack = index.Rack(id);
            if (rack == null || !racks.TryGetValue(id, out var entry))
            {
                continue;
            }

            var expected = (entry["InstalledGpus"] as JArray)?.OfType<JObject>().Count(g => !HardwareIdentity.IsLegacyRackGpu(g)) ?? 0;
            var actual = RackOps.SlotGpuCount(rack);
            if (actual != expected)
            {
                return $"rack {id} holds {actual} GPUs, its entry {expected}";
            }
        }

        return null;
    }
}
