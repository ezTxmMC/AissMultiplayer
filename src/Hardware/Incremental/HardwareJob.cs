using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using AIStartupSimulator.DataCenter.Interaction;
using AIStartupSimulator.DataCenter.Runtime.Systems;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace AissMultiplayer.Hardware.Incremental;

/// <summary>
/// A remote hardware change applied over several frames. The steps are planned up front: prefetching and visual
/// prewarming first (no scene change), then one targeted op per step, then a cheap verification. Each frame runs
/// steps within <see cref="FrameBudget"/> (at least one), so no single frame pays for a whole rack or a burst of
/// boxes. While a job runs, hardware captures wait (the replica holds them), hardware the player could touch is
/// gated (<see cref="InFlightGate"/>), and the document already shows the target; the settle re-capture after the
/// job verifies the result. Every step is idempotent against the target (an object already gone or already there
/// is success), so a job also repairs a scene that drifted from the document it was planned against.
/// </summary>
internal sealed class HardwareJob
{
    public enum Status
    {
        Running,
        Done,
        Failed,
    }

    /// <summary>A step that is not ready yet (a prefetch still loading) returns this and runs again next frame.</summary>
    public const string Wait = "\u0001wait";

    private const float PrefetchSeconds = 3f;
    private const double SlowStepMs = 8.0;

    /// <summary>Test hook (S33): the next op step of any job fails once, so the repair path runs for real.</summary>
    public static bool FailNextOpForTest { get; set; }

    /// <summary>Cost estimates persist across jobs: the second job already knows what an AddBox costs here.</summary>
    private static readonly FrameBudget Budget = new();

    private readonly List<(string Kind, Func<string?> Run)> _steps = new();
    private readonly Stopwatch _frame = new();
    private int _next;
    private int _lastFrame = -1;
    private SceneIndex? _index;
    private BoxRestore.BoxScene? _boxes;
    private readonly GpuPool _pool = new();
    private readonly List<(GpuBoardInteractable Gpu, string Location)> _finalize = new();

    private HardwareJob(JObject target, bool full, string label)
    {
        Target = target;
        IsFull = full;
        Label = label;
        StartedAt = Time.realtimeSinceStartup;
    }

    public JObject Target { get; }
    public bool IsFull { get; }
    public string Label { get; }
    public string? Failure { get; private set; }
    public float StartedAt { get; }
    public int Frames { get; private set; }
    public int StepCount => _steps.Count;
    public double MaxFrameMs { get; private set; }
    public double MaxStepMs { get; private set; }
    public string MaxStepKind { get; private set; } = "-";
    public double TotalMs { get; private set; }

    /// <summary>Planning the job (diffing the layouts), done in the frame the remote change arrived.</summary>
    public double PlanMs { get; private init; }

    /// <summary>Plans an incremental job; null (with the reason) when the change needs the full restore.</summary>
    public static HardwareJob? Incremental(JToken? before, JObject target, out string reason)
    {
        var watch = Stopwatch.StartNew();
        var plan = HardwareDiff.Plan(before, target, sliced: true);
        var planMs = watch.Elapsed.TotalMilliseconds;
        reason = plan.Describe();
        if (Plugin.Settings.ForceFullHardwareRestore)
        {
            reason = "full restore forced by --mp-hw-full";
            return null;
        }

        if (plan.FallbackReason != null)
        {
            return null;
        }

        var job = new HardwareJob(target, full: false, plan.Describe()) { PlanMs = planMs };
        job.BuildIncremental(plan);
        return job;
    }

    /// <summary>
    /// The game's full hardware restore, section by section over frames (placeables, then each rack, shelves, loose
    /// hardware, free GPUs, then one box per step), behind a notice. Only for changes no targeted op can express.
    /// </summary>
    public static HardwareJob Full(JObject target, string reason)
    {
        var job = new HardwareJob(target, full: true, $"full ({reason})");
        job.BuildFull();
        return job;
    }

    /// <summary>Runs this frame's steps; Done or Failed once the last step ran or one failed.</summary>
    public Status Tick()
    {
        if (Failure != null)
        {
            return Status.Failed;
        }

        if (_next >= _steps.Count)
        {
            return Status.Done;
        }

        if (_lastFrame == Time.frameCount)
        {
            return Status.Running;
        }

        _lastFrame = Time.frameCount;
        Frames++;
        _frame.Restart();
        var ran = 0;
        while (_next < _steps.Count && Budget.MayStart(_steps[_next].Kind, _frame.Elapsed.TotalMilliseconds, ran))
        {
            var outcome = RunStep(_steps[_next]);
            ran++;
            if (outcome == Wait)
            {
                break;
            }

            if (outcome != null)
            {
                Failure = $"{_steps[_next].Kind}: {outcome}";
                Cleanup();
                break;
            }

            _next++;
        }

        var spent = _frame.Elapsed.TotalMilliseconds;
        MaxFrameMs = Math.Max(MaxFrameMs, spent);
        TotalMs += spent;
        if (Failure != null)
        {
            return Status.Failed;
        }

        return _next >= _steps.Count ? Status.Done : Status.Running;
    }

    /// <summary>Runs every remaining step now (leaving, a join that needs a consistent scene). Waits are skipped.</summary>
    public Status RunToEnd()
    {
        var watch = Stopwatch.StartNew();
        while (Failure == null && _next < _steps.Count)
        {
            var outcome = RunStep(_steps[_next]);
            if (outcome != null && outcome != Wait)
            {
                Failure = $"{_steps[_next].Kind}: {outcome}";
                Cleanup();
                break;
            }

            _next++;
        }

        TotalMs += watch.Elapsed.TotalMilliseconds;
        return Failure == null ? Status.Done : Status.Failed;
    }

    /// <summary>Stops without finishing: parked objects are destroyed; committed steps stay (each left the scene consistent).</summary>
    public void Abort() => Cleanup();

    public string Describe() =>
        $"{Label}: {_steps.Count} steps over {Frames} frames, {(Time.realtimeSinceStartup - StartedAt) * 1000f:0} ms to commit, worst frame {MaxFrameMs:0.0} ms, worst step {MaxStepKind}={MaxStepMs:0.0} ms, total {TotalMs:0.0} ms";

    private string? RunStep((string Kind, Func<string?> Run) step)
    {
        var watch = Stopwatch.StartNew();
        string? outcome;
        try
        {
            if (FailNextOpForTest && Enum.TryParse<HardwareOpKind>(step.Kind, out _))
            {
                FailNextOpForTest = false;
                outcome = "failure forced by the test";
            }
            else
            {
                using (World.GameWorld.RestoringScope())
                {
                    outcome = step.Run();
                }
            }
        }
        catch (Exception ex) when (HardwareApply.IsRecoverable(ex))
        {
            Plugin.Log.LogWarning($"hardware job step {step.Kind} threw: {ex}");
            outcome = ex.GetType().Name + ": " + ex.Message;
        }

        var ms = watch.Elapsed.TotalMilliseconds;
        if (outcome != Wait)
        {
            Budget.Record(step.Kind, ms);
            HardwareApply.RecordStep(step.Kind, ms);
        }

        if (ms > MaxStepMs)
        {
            MaxStepMs = ms;
            MaxStepKind = step.Kind;
        }

        if (ms >= SlowStepMs)
        {
            Plugin.Log.LogInfo($"slow hardware step {step.Kind}: {ms:0.0} ms ({Label})");
        }

        return outcome;
    }

    private void Cleanup()
    {
        RackOps.Finalize(_finalize);
        _pool.DestroyRest();
        InFlightGate.Clear();
    }

    private void Add(string kind, Func<string?> run) => _steps.Add((kind, run));

    // --- incremental ---------------------------------------------------------------------------------

    private void BuildIncremental(HardwarePlan plan)
    {
        var ops = plan.Ops;
        AddPrefetch(ops);
        foreach (var op in ops.Where(NeedsVisual))
        {
            foreach (var step in DetailedVisualPool.BuildSteps(HardwareIdentity.Text(op.After!, "GpuPrefabId")))
            {
                Add(step.Kind, step.Run);
            }
        }

        // An opened GPU case shows its boards: their detailed visuals (about 40 ms each, built lazily when the restored
        // case makes them visible) are prewarmed the same way, so the AddBox step only parents finished visuals.
        foreach (var op in ops.Where(op => op.Kind == HardwareOpKind.AddBox && op.After != null && ShowsBoards(op.After)))
        {
            foreach (var product in (op.After!["ProductIds"] as JArray)?.Select(t => (string?)t ?? string.Empty) ?? Enumerable.Empty<string>())
            {
                foreach (var step in DetailedVisualPool.BuildSteps(product))
                {
                    Add(step.Kind, step.Run);
                }
            }
        }

        Add("SceneIndex", () =>
        {
            _index = SceneIndex.Build();
            // Every rack, shelf, GPU and placeable waits, not only the ones the job touches: a hardware signal during a job
            // is then known to be the job's own echo (the settle re-capture covers it, no second full capture).
            InFlightGate.Begin(ops.Any(op => op.Kind is HardwareOpKind.RemoveBox or HardwareOpKind.MoveBox or HardwareOpKind.AddBox));
            return HardwarePersistenceManager.Instance == null ? "no hardware persistence manager" : null;
        });

        var targetBoxes = BoxRestore.Boxes(Target).GroupBy(HardwareIdentity.BoxIdentity).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var addedBoxes = ops.Where(op => op.Kind == HardwareOpKind.AddBox).GroupBy(op => HardwareIdentity.BoxIdentity(op.After!)).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        int Wanted(JObject box) => targetBoxes.TryGetValue(HardwareIdentity.BoxIdentity(box), out var count) ? count : 0;
        int Keep(JObject box) => Wanted(box) - (addedBoxes.TryGetValue(HardwareIdentity.BoxIdentity(box), out var adds) ? adds : 0);

        // A GPU case only opened or closed (a removal and an addition of the same case in the same place, same boards):
        // changed in place, before any other removal can take it for another entry.
        var reopened = ReopenPairs(ops);
        foreach (var (before, after) in reopened)
        {
            Add("ReopenBox", () =>
            {
                if (BoxRestore.TryReopen(Boxes(), before.Before!, after.After!))
                {
                    return null;
                }

                return BoxRestore.Remove(Boxes(), before.Before!, Keep(before.Before!)) ?? BoxRestore.Add(Boxes(), after.After!, Wanted(after.After!));
            });
        }

        var paired = new HashSet<HardwareOp>(reopened.SelectMany(p => new[] { p.Before, p.After }));

        // Removals of boxes first (as before), then structure and slots, then free GPUs, then box moves and additions.
        foreach (var op in ops.Where(op => op.Kind == HardwareOpKind.RemoveBox && !paired.Contains(op)))
        {
            Add(op.Kind.ToString(), () => BoxRestore.Remove(Boxes(), op.Before!, Keep(op.Before!)));
        }

        // A slot GPU is added in three steps (create into the pool, seat, show): the creation alone is several ms,
        // so it never shares its frame's start with the seat; the cheap show step packs into a frame with others.
        foreach (var op in ops.Where(op => op.Kind is not (HardwareOpKind.RemoveBox or HardwareOpKind.AddLooseGpu or HardwareOpKind.AddBox or HardwareOpKind.MoveBox)))
        {
            var slotGpu = op.After != null && op.Kind is HardwareOpKind.AddRackGpu or HardwareOpKind.AddShelfGpu;
            if (slotGpu)
            {
                // A slot that already holds the model (a repair re-planned from the scene) needs no new GPU.
                Add("PrepareGpu", () => _index != null && RackOps.AlreadySeated(_index, op.Kind, op.Owner, op.After!) ? null : _pool.Prepare(HardwareIdentity.Text(op.After!, "GpuPrefabId")));
            }

            Add(op.Kind.ToString(), () => HardwareApply.Step(op, _index!, _pool, _finalize));
            if (slotGpu)
            {
                Add("FinalizeGpu", () => RackOps.Finalize(_finalize));
            }
        }

        foreach (var op in ops.Where(op => op.Kind == HardwareOpKind.AddLooseGpu))
        {
            Add(op.Kind.ToString(), () => LooseOps.AddAll(new[] { op.After! }, _pool));
        }

        foreach (var op in ops.Where(op => op.Kind == HardwareOpKind.MoveBox))
        {
            Add(op.Kind.ToString(), () => BoxRestore.Move(Boxes(), op.Before!, op.After!));
        }

        foreach (var op in ops.Where(op => op.Kind == HardwareOpKind.AddBox && !paired.Contains(op)))
        {
            Add(op.Kind.ToString(), () => BoxRestore.Add(Boxes(), op.After!, Wanted(op.After!)));
        }

        Add("Verify", () =>
        {
            RackOps.Finalize(_finalize);
            _pool.DestroyRest();
            HardwareRuntimeRegistry.NotifyChanged();
            InFlightGate.Clear();
            return HardwareApply.Verify(plan, _index!, Target);
        });
    }

    /// <summary>Removal/addition pairs that describe one GPU case opened or closed in place (same boards, within half a metre).</summary>
    private static List<(HardwareOp Before, HardwareOp After)> ReopenPairs(IReadOnlyList<HardwareOp> ops)
    {
        var pairs = new List<(HardwareOp, HardwareOp)>();
        var adds = ops.Where(op => op.Kind == HardwareOpKind.AddBox && op.After != null && (bool?)op.After["IsGpuBoardStockBox"] == true).ToList();
        foreach (var removal in ops.Where(op => op.Kind == HardwareOpKind.RemoveBox && op.Before != null && (bool?)op.Before["IsGpuBoardStockBox"] == true))
        {
            var (bx, by, bz) = HardwareIdentity.Position(removal.Before!);
            var match = adds.FirstOrDefault(add =>
            {
                var (ax, ay, az) = HardwareIdentity.Position(add.After!);
                var near = ((ax - bx) * (ax - bx)) + ((ay - by) * (ay - by)) + ((az - bz) * (az - bz)) <= 0.25;
                return near && (bool?)add.After!["IsOpened"] != (bool?)removal.Before!["IsOpened"]
                    && JToken.DeepEquals(add.After["ProductIds"], removal.Before["ProductIds"]) && JToken.DeepEquals(add.After["GpuBoards"], removal.Before["GpuBoards"]);
            });
            if (match != null)
            {
                adds.Remove(match);
                pairs.Add((removal, match));
            }
        }

        return pairs;
    }

    private static bool ShowsBoards(JObject box) => (bool?)box["IsGpuBoardStockBox"] == true && (bool?)box["IsOpened"] == true;

    private BoxRestore.BoxScene Boxes() => _boxes ??= BoxRestore.BoxScene.Capture();

    private static bool NeedsVisual(HardwareOp op) =>
        op.After != null && op.Kind is HardwareOpKind.AddRackGpu or HardwareOpKind.AddShelfGpu
        || (op.Kind == HardwareOpKind.AddLooseGpu && op.After != null && HardwareIdentity.LooseGpuKey(op.After) == HardwareIdentity.Free);

    /// <summary>Background loads of every prefab the steps will instantiate, waited for (bounded) before the first scene step.</summary>
    private void AddPrefetch(IReadOnlyList<HardwareOp> ops)
    {
        var paths = Prefetch.PathsFor(ops.Select(op => op.After).Where(a => a != null).Select(a => a!), ops.Any(op => op.Kind is HardwareOpKind.AddBox or HardwareOpKind.MoveBox));
        if (paths.Count == 0)
        {
            return;
        }

        var since = -1f;
        Add("Prefetch", () =>
        {
            since = since < 0f ? Time.realtimeSinceStartup : since;
            return Prefetch.Ready(paths) || Time.realtimeSinceStartup - since >= PrefetchSeconds ? null : Wait;
        });
    }

    // --- sliced full restore -----------------------------------------------------------------------------

    private void BuildFull()
    {
        var manager = HardwarePersistenceManager.Instance;
        GameSaveData? save = null;
        ServerRackUnit[] racks = Array.Empty<ServerRackUnit>();
        RustyShelfUnit[] shelves = Array.Empty<RustyShelfUnit>();
        AddPrefetch(Array.Empty<HardwareOp>());
        Add("FullWrite", () =>
        {
            if (manager == null || SaveManager.Instance == null)
            {
                return "no hardware persistence manager";
            }

            InFlightGate.Begin(gateBoxes: true);
            save = SaveManager.Instance.CurrentSaveData;
            JsonUtility.FromJsonOverwrite(new JObject { [World.WorldKeys.Hardware] = Target }.ToString(Newtonsoft.Json.Formatting.None), save);
            manager.deferredRestoreHadFailures = false;
            manager.deferredRestoreFailureReason = null;
            return null;
        });
        Add("FullPlaceables", () =>
        {
            manager!.RestoreRuntimePlaceables(save!.HardwareLayout);
            return null;
        });
        Add("FullPrepare", () =>
        {
            HardwarePersistenceManager.ClearRuntimeShippingBoxes();
            racks = HardwarePersistenceManager.PrepareHardwareRestoreScene(out shelves);
            return null;
        });

        // One rack per step: each step restores the racks of one target entry.
        foreach (var rackEntry in (Target["Racks"] as JArray)?.OfType<JObject>() ?? Enumerable.Empty<JObject>())
        {
            var id = HardwareIdentity.Text(rackEntry, "RackId");
            Add("FullRack", () =>
            {
                var rack = racks.FirstOrDefault(r => r != null && r.RackId == id);
                if (rack == null)
                {
                    Plugin.Log.LogWarning($"sliced full restore: rack {id} is not in the scene");
                    return null;
                }

                var scratch = new GameSaveData { HardwareLayout = new HardwareSaveData() };
                scratch.HardwareLayout.Racks.Add(Poses.Record<RackSaveData>(rackEntry));
                manager!.RestoreRackHardwareLayout(scratch, new[] { rack });
                return null;
            });
        }

        Add("FullShelves", () =>
        {
            manager!.RestoreShelfHardwareLayout(save!, shelves);
            return null;
        });
        Add("FullLooseUnits", () =>
        {
            manager!.RestoreLooseRackHardware(save!);
            manager.RestoreWorkbenchCarriers(save!.HardwareLayout);
            return null;
        });
        Add("FullLooseGpus", () =>
        {
            var loose = manager!.RestoreLooseGpuLayout(save!);
            manager.ReattachLooseGpusToShelfSlots(loose);
            foreach (var shelf in UnityEngine.Object.FindObjectsByType<RustyShelfUnit>(FindObjectsInactive.Exclude))
            {
                shelf?.NotifyChange();
            }

            return null;
        });
        foreach (var box in BoxRestore.Boxes(Target))
        {
            Add("AddBox", () => BoxRestore.Spawn(box) ? null : "a box could not be spawned");
        }

        Add("FullFinish", () =>
        {
            BoxRestore.PinAll(Target);
            HardwareRuntimeRegistry.NotifyChanged();
            InFlightGate.Clear();
            if (manager!.deferredRestoreHadFailures)
            {
                Plugin.Log.LogWarning($"sliced full restore reported: {manager.deferredRestoreFailureReason}");
            }

            return null;
        });
    }
}
