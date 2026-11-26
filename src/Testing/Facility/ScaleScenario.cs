using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using AissMultiplayer.Hardware.Incremental;
using AissMultiplayer.Session;
using AissMultiplayer.World;
using AIStartupSimulator.DataCenter.Interaction;
using UnityEngine;

namespace AissMultiplayer.Testing.Facility;

/// <summary>
/// S18 (after S11's facility): the host moves the loose rack module, which the guest must apply as one
/// targeted move (no full rebuild, no frame over 100 ms). Then the host adds as many full racks as the free
/// floor cells take (up to 20) and both sides report what sync costs at that size: the hardware capture,
/// one incremental edit and one forced full restore on the guest.
/// </summary>
internal static class ScaleScenario
{
    private const string S = "S18";
    private const int ExtraRacks = 20;
    private const float HitchBudgetMs = 100f;
    private const float EditBudgetMs = 100f;
    private const int CaptureSamples = 3;

    public static IEnumerator Run(TestRun run)
    {
        yield return run.Begin(S);
        yield return TestRun.Settle(4f);
        yield return MoveLooseModule(run);
        yield return BuildLarge(run);
        yield return TimedEdit(run, "edit", forceFull: false);
        yield return TimedEdit(run, "full", forceFull: true);
        yield return TimedPlacement(run, "rack");
        yield return TimedPlacement(run, "box");
        yield return TestRun.Settle(5f);
        SyncScenarios.CheckScene(run, S);
        yield return run.IsHost ? SyncScenarios.PublishHashes(run, S) : SyncScenarios.CompareHashes(run, S);
    }

    private static IEnumerator MoveLooseModule(TestRun run)
    {
        if (run.IsHost)
        {
            var module = LooseModules().FirstOrDefault();
            if (module != null)
            {
                module.PlaceDown(module.transform.position + (Vector3.right * 1.2f), module.transform.rotation);
                MpSession.Instance!.NotifyLocalChange(hardware: true);
            }

            TestLink.Publish("S18.moved", module != null ? $"{module.ModuleId}|{TestProbe.VectorText(module.transform.position)}" : "none");
            // The next step's edits must not ride in the same patch as the move.
            yield return TestLink.Await("S18.movedSeen", TestRun.StepTimeout, new TestValue());
            yield break;
        }

        var before = Counters();
        AutoTest.Scenario.Clear();
        var moved = new TestValue();
        yield return TestLink.Await("S18.moved", TestRun.StepTimeout, moved);
        var parts = (moved.Text ?? "none").Split('|');
        var target = parts.Length == 2 ? TestProbe.ParseVector(parts[1]) : null;
        yield return TestRun.WaitUntil(() => target != null && LooseModules().Any(m => m.ModuleId == parts[0] && Vector3.Distance(m.transform.position, target.Value) < 0.3f),
            30f, "loose module moved on the guest", new TestValue());
        yield return TestRun.Settle(3f);
        var after = Counters();
        run.Check(S, "H6 loose module move applied on the guest as a targeted move", target != null && after.Inc > before.Inc && after.Full == before.Full && after.Fallbacks == before.Fallbacks
            && HardwareApply.LastSummary.Contains("MoveLooseUnit"), $"module={moved.Text} incremental+{after.Inc - before.Inc} full+{after.Full - before.Full} fallbacks+{after.Fallbacks - before.Fallbacks} {HardwareApply.LastSummary}");
        run.Check(S, $"H6 no guest frame over {HitchBudgetMs:0} ms while the module moved", AutoTest.Scenario.WorstMs < HitchBudgetMs, AutoTest.Scenario.Describe());
        TestLink.Publish("S18.movedSeen", "1");
    }

    private static IEnumerator BuildLarge(TestRun run)
    {
        if (run.IsHost)
        {
            var watch = Stopwatch.StartNew();
            var placed = 0;
            var gpus = 0;
            for (var i = 0; i < ExtraRacks; i++)
            {
                var rack = FacilityBuilder.PlaceRack("rack_tier3", $"mptest-big-{i}");
                placed += rack != null ? 1 : 0;
                gpus += rack != null ? FacilityBuilder.FillRack(rack, leaveLastFree: false) : 0;
            }

            MpSession.Instance!.NotifyLocalChange(hardware: true);
            AutoTest.Log($"{S} host placed {placed} extra racks with {gpus} GPUs in {watch.Elapsed.TotalMilliseconds:0} ms");
            yield return TestRun.Settle(8f);
            TestLink.Publish("S18.built", Totals());
            yield return TestLink.Await("S18.guestBuilt", TestRun.StepTimeout * 2f, new TestValue());
            ReportCost(run);
            yield break;
        }

        var before = Counters();
        var built = new TestValue();
        yield return TestLink.Await("S18.built", TestRun.StepTimeout * 2f, built);
        AutoTest.Scenario.Clear();
        yield return TestRun.WaitUntil(() => Totals() == built.Text, 90f, "large facility on the guest", new TestValue());
        yield return TestRun.Settle(4f);
        var after = Counters();
        run.Check(S, "the large facility reached the guest", Totals() == built.Text, $"host={built.Text} guest={Totals()}");
        AutoTest.Log($"{S} guest applied the large facility: incremental+{after.Inc - before.Inc} full+{after.Full - before.Full} fallbacks+{after.Fallbacks - before.Fallbacks} {HardwareApply.LastSummary} frames[{AutoTest.Scenario.Describe()}]");
        TestLink.Publish("S18.guestBuilt", "1");
        ReportCost(run);
    }

    /// <summary>
    /// The host takes the GPU out of slot 0 of a full rack (then puts one back in the second round); the guest
    /// times how it applies, forced to the full restore in the second round. Rack slots have no physics, so
    /// both paths must land on exactly the same layout.
    /// </summary>
    private static IEnumerator TimedEdit(TestRun run, string key, bool forceFull)
    {
        var rackId = TestProbe.Rack("mptest-big-0") != null ? "mptest-big-0" : FacilityBuilder.MainRacks[2];
        if (run.IsHost)
        {
            yield return TestLink.Await($"S18.{key}.ready", TestRun.StepTimeout, new TestValue());
            var rack = TestProbe.Rack(rackId);
            var gpu = rack != null ? rack.GetOccupyingGpu(rack.GetSlotByIndex(0)) : null;
            var action = gpu != null ? "remove" : "install";
            var done = gpu != null ? RackOps.ForceRemove(rack!, gpu) : rack != null && FacilityBuilder.InstallGpu(rack, 0, "gpu_tier1") != null;
            if (gpu != null && done)
            {
                Poses.Discard(gpu.gameObject);
            }

            HardwareRuntimeRegistry.NotifyChanged();
            MpSession.Instance!.NotifyLocalChange(hardware: true);
            yield return TestRun.Settle(3f);
            // The flush that carried this edit included the layout; LastCaptureMs would be whatever ran last (a sweep, the simulation commit).
            AutoTest.Log($"{S} COST host hardware capture for the {key} edit ({action} {rackId}/0): {MpSession.Instance.Replica.LastHardwareCaptureMs:0.0} ms");
            TestLink.Publish($"S18.{key}.placed", done ? "1" : "0");
            yield return TestLink.Await($"S18.{key}.done", TestRun.StepTimeout, new TestValue());
            yield break;
        }

        Plugin.Settings.ForceFullHardwareRestore = forceFull;
        var count = TestProbe.RackGpus(rackId).Count;
        var before = Counters();
        var replica = MpSession.Instance!.Replica;
        var edits = replica.HardwareEditCount;
        TestLink.Publish($"S18.{key}.ready", "1");
        yield return TestLink.Await($"S18.{key}.placed", TestRun.StepTimeout, new TestValue());
        yield return TestRun.WaitUntil(() => TestProbe.RackGpus(rackId).Count != count, 30f, $"{key} edit on the guest", new TestValue());
        // The cost is read from the edit that carried the layout, once it closed (its settle capture ran).
        yield return TestRun.WaitUntil(() => replica.HardwareEditCount > edits, 30f, $"{key} hardware edit closed", new TestValue());
        Plugin.Settings.ForceFullHardwareRestore = false;
        var after = Counters();
        var size = Size();
        var cost = replica.LastHardwareEditCostMs;
        AutoTest.Log($"{S} COST guest full per-edit cost for the {key} edit at {size}: {cost:0.0} ms (pre-restore capture + restore + settle capture)");
        if (forceFull)
        {
            AutoTest.Log($"{S} COST guest forced full restore at {size}: {HardwareApply.LastFullMs:0.0} ms");
            run.Check(S, "forced full restore ran for the A/B figure", after.Full > before.Full, $"full+{after.Full - before.Full} {HardwareApply.LastSummary}");
            // The full restore runs as a sliced job: its cost is the job's own total (spread over frames), measured
            // apart from the edit's capture and restore bookkeeping, and the edit closes only once the job is done.
            run.Check(S, "the forced full restore's cost was measured by its job and the edit closed after it", replica.HardwareEditCount > edits && HardwareApply.LastFullMs > 0d && replica.MaxJobFrameMs <= HardwareApply.LastFullMs,
                $"edit={cost:0.0} ms full job total={HardwareApply.LastFullMs:0.0} ms worst job frame={replica.MaxJobFrameMs:0.0} ms");
        }
        else
        {
            AutoTest.Log($"{S} COST guest incremental edit at {size}: plan={HardwareApply.LastPlanMs:0.00} ms apply={HardwareApply.LastApplyMs:0.00} ms");
            run.Check(S, $"one edit at {size} applies incrementally within {EditBudgetMs:0} ms", after.Inc > before.Inc && after.Full == before.Full && HardwareApply.LastPlanMs + HardwareApply.LastApplyMs < EditBudgetMs,
                $"incremental+{after.Inc - before.Inc} full+{after.Full - before.Full} {HardwareApply.LastSummary}");
            run.Check(S, "the measured per-edit cost covers its plan and apply", replica.HardwareEditCount > edits && cost >= HardwareApply.LastPlanMs + HardwareApply.LastApplyMs,
                $"edit={cost:0.0} ms plan+apply={HardwareApply.LastPlanMs + HardwareApply.LastApplyMs:0.0} ms");
        }

        TestLink.Publish($"S18.{key}.done", "1");
    }

    /// <summary>
    /// The host places one more fully populated rack ("rack") or has one box delivered ("box"); the guest times the
    /// whole edit that applies it (the incremental spawn and rebuild of a rack is the expensive path) against the
    /// per-edit budget, with the per-op split of the apply.
    /// </summary>
    private static IEnumerator TimedPlacement(TestRun run, string key)
    {
        if (run.IsHost)
        {
            yield return TestLink.Await($"S18.{key}.ready", TestRun.StepTimeout, new TestValue());
            var placed = "0";
            if (key == "rack")
            {
                // The floor is full after BuildLarge: one extra rack is taken away first (its own, cheap edit) to free a cell.
                var old = TestProbe.Rack("mptest-big-0");
                var freed = old != null && FacilityBuilder.ReleaseCellNear(old.transform.position);
                if (old != null)
                {
                    Poses.Discard(old.gameObject);
                    HardwareRuntimeRegistry.NotifyChanged();
                    MpSession.Instance!.NotifyLocalChange(hardware: true);
                }

                yield return TestRun.Settle(3f);
                TestLink.Publish($"S18.{key}.freed", freed ? "1" : "0");
                yield return TestLink.Await($"S18.{key}.ready2", TestRun.StepTimeout, new TestValue());
                var rack = FacilityBuilder.PlaceRack("rack_tier3", "mptest-big-timed");
                var gpus = rack != null ? FacilityBuilder.FillRack(rack, leaveLastFree: false) : 0;
                placed = rack != null ? $"rack with {gpus} GPUs" : "0";
            }
            else
            {
                var boxes = TestProbe.SceneBoxes();
                TestProbe.Deliver(0, "host");
                yield return TestRun.WaitUntil(() => TestProbe.SceneBoxes() > boxes, 30f, "box delivered on the host", new TestValue());
                placed = TestProbe.SceneBoxes() > boxes ? "box" : "0";
            }

            MpSession.Instance!.NotifyLocalChange(hardware: true);
            yield return TestRun.Settle(3f);
            TestLink.Publish($"S18.{key}.placed", placed);
            yield return TestLink.Await($"S18.{key}.done", TestRun.StepTimeout, new TestValue());
            yield break;
        }

        var replica = MpSession.Instance!.Replica;
        TestLink.Publish($"S18.{key}.ready", "1");
        if (key == "rack")
        {
            yield return TestLink.Await($"S18.{key}.freed", TestRun.StepTimeout, new TestValue());
            yield return TestRun.WaitUntil(() => TestProbe.Rack("mptest-big-0") == null, 30f, "freed rack gone on the guest", new TestValue());
            yield return TestRun.Settle(3f);
            TestLink.Publish($"S18.{key}.ready2", "1");
        }

        var edits = replica.HardwareEditCount;
        var before = Counters();
        AutoTest.Scenario.Clear();
        SyncCost.BeginPhase();
        var what = new TestValue();
        yield return TestLink.Await($"S18.{key}.placed", TestRun.StepTimeout, what);
        yield return TestRun.WaitUntil(() => replica.HardwareEditCount > edits && !replica.IsSettling && !replica.HardwareJobActive && replica.PendingKeys.Count == 0, 60f, $"{key} edit closed on the guest", new TestValue());
        var after = Counters();
        var cost = replica.LastHardwareEditCostMs;
        AutoTest.Log($"{S} COST guest {key} placement ({what.Text}) at {Size()}: edit={cost:0.0} ms incremental+{after.Inc - before.Inc} full+{after.Full - before.Full} {HardwareApply.LastSummary} frames[{AutoTest.Scenario.Describe()}]");
        // A single edit in normal play: its work is spread over frames, so the measure is the worst frame of sync work
        // while it applied (the edit's total CPU is reported above).
        run.Check(S, $"placing one {(key == "rack" ? "populated rack" : "delivered box")}: no guest frame of sync work over {SyncCost.BudgetMs:0} ms",
            what.Text != "0" && replica.HardwareEditCount > edits && SyncCost.PhaseMaxMs <= SyncCost.BudgetMs,
            $"worstFrame={SyncCost.PhaseMaxMs:0.0} ms {SyncCost.DescribePhase()} editTotal={cost:0.0} ms {HardwareApply.LastSummary}");
        TestLink.Publish($"S18.{key}.done", "1");
    }

    /// <summary>Times the hardware-layout capture (what every hardware edit costs the editing side) at the current size.</summary>
    private static void ReportCost(TestRun run)
    {
        var samples = new List<double>();
        for (var i = 0; i < CaptureSamples; i++)
        {
            var watch = Stopwatch.StartNew();
            GameWorld.CaptureKeys(new[] { WorldKeys.Hardware });
            samples.Add(watch.Elapsed.TotalMilliseconds);
        }

        samples.Sort();
        AutoTest.Log($"{S} COST {run.Side} hardware-layout capture at {Size()}: median={samples[samples.Count / 2]:0.0} ms max={samples[samples.Count - 1]:0.0} ms (timed here, {CaptureSamples} samples); last hardware capture by the sync path {MpSession.Instance!.Replica.LastHardwareCaptureMs:0.0} ms");
    }

    private static string Size()
    {
        var racks = Object.FindObjectsByType<ServerRackUnit>(FindObjectsInactive.Exclude).Length;
        var (_, gpus, _) = TestProbe.Compute();
        return $"racks={racks} installedGpus={gpus} freeGpus={TestProbe.FreeGpus().Count}";
    }

    private static IEnumerable<RackModule> LooseModules() =>
        Object.FindObjectsByType<RackModule>(FindObjectsInactive.Exclude).Where(m => m != null && !m.IsInstalled && !m.IsCarried);

    private static (int Inc, int Full, int Fallbacks) Counters()
    {
        var replica = MpSession.Instance!.Replica;
        return (replica.IncrementalHardwareRestores, replica.FullHardwareRestores, replica.IncrementalFallbacks);
    }

    private static string Totals()
    {
        var (cu, gpus, _) = TestProbe.Compute();
        var racks = Object.FindObjectsByType<ServerRackUnit>(FindObjectsInactive.Exclude).Length;
        return $"{cu}|{gpus}|{racks}";
    }
}
