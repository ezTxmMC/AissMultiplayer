using System.Collections;
using System.Collections.Generic;
using System.Linq;
using AissMultiplayer.Hardware.Incremental;
using AissMultiplayer.Session;
using AIStartupSimulator.DataCenter.Interaction;
using AIStartupSimulator.DataCenter.Shop;
using UnityEngine;

namespace AissMultiplayer.Testing.Facility;

/// <summary>
/// S11: a facility built with the game's factories, then single hardware edits on either side must be
/// applied on the other machine incrementally (no full rebuild): untouched GPUs keep their objects,
/// open doors and trays stay open, compute totals move by exactly the edit, a running CU task keeps
/// its allocation; plus an A/B timing of incremental vs full restore.
/// S12: both players take a GPU from the same stock case at once; nothing is duplicated.
/// </summary>
internal static class HardwareScenarios
{
    private const string S11 = "S11";
    private const string S12 = "S12";
    private const string JobTask = "MPTEST_JOB";
    private const float ApplyTimeout = 30f;
    private const int TimingRounds = 3;

    public static IEnumerator Facility(TestRun run)
    {
        yield return run.Begin(S11);
        yield return TestRun.Settle(3f);
        var rejections = TestProbe.HostRejections();
        yield return run.IsHost ? HostBuild(run) : GuestSeesBuild(run);
        yield return InstallWithDoorOpen(run);
        yield return RackToFloor(run);
        yield return MoveRack(run);
        yield return PlaceRacks(run);
        yield return OpenCase(run);
        yield return Timing(run);
        yield return TestRun.Settle(5f);
        SyncScenarios.CheckScene(run, S11);
        yield return run.IsHost ? SyncScenarios.PublishHashes(run, S11) : SyncScenarios.CompareHashes(run, S11);
        if (run.IsHost)
        {
            run.Check(S11, "no guest hardware edit was refused or conflicted", TestProbe.HostRejections() == rejections, $"rejections={TestProbe.HostRejections() - rejections}");
            CheckJobKept(run);
        }

        AutoTest.Log($"{S11} {run.Side} hardware counters {TestProbe.HardwareCounters()}");
    }

    private static IEnumerator HostBuild(TestRun run)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        AutoTest.Log($"{S11} facility: {FacilityBuilder.Build()} in {watch.Elapsed.TotalMilliseconds:0} ms");
        RegisterJob();
        yield return TestRun.Settle(8f);
        var (cu, gpus, _) = TestProbe.Compute();
        TestLink.Publish("S11.built", $"{cu}|{gpus}");
        var guest = new TestValue();
        yield return TestLink.Await("S11.guestBuilt", TestRun.StepTimeout * 2f, guest);
        run.Check(S11, "guest shows the facility the host built", guest.Text == $"{cu}|{gpus}", $"host={cu}|{gpus} guest={guest.Text}");
    }

    private static IEnumerator GuestSeesBuild(TestRun run)
    {
        var built = new TestValue();
        yield return TestLink.Await("S11.built", TestRun.StepTimeout * 2f, built);
        yield return TestRun.WaitUntil(() => FacilityBuilder.Exists() && Totals() == built.Text, TestRun.StepTimeout, "facility on the guest", new TestValue());
        yield return TestRun.Settle(4f);
        TestLink.Publish("S11.guestBuilt", Totals());
        AutoTest.Log($"{S11} guest applied the facility: {TestProbe.HardwareCounters()}");
        SyncScenarios.CheckScene(run, S11);
    }

    /// <summary>H1: the host's rack 0 has its door open and a tray out; the guest installs a GPU into that rack.</summary>
    private static IEnumerator InstallWithDoorOpen(TestRun run)
    {
        if (!run.IsHost)
        {
            yield return TestLink.Await("S11.h1.ready", TestRun.StepTimeout, new TestValue());
            var rack = TestProbe.Rack(FacilityBuilder.MainRacks[0]);
            var slot = rack != null ? FacilityBuilder.FreeSlot(rack) : -1;
            var gpu = slot >= 0 ? FacilityBuilder.InstallGpu(rack!, slot, "gpu_tier1") : null;
            run.Check(S11, "H1 guest installed a GPU", gpu != null, $"slot={slot}");
            TestLink.Publish("S11.h1.done", gpu != null ? TestProbe.Text(gpu.ComputeUnits) : "0");
            yield break;
        }

        var rack0 = TestProbe.Rack(FacilityBuilder.MainRacks[0]);
        var module = OpenServiceAccess(rack0);
        var untouched = TestProbe.RackGpus(FacilityBuilder.MainRacks[1]);
        var before = Counters();
        var (cuBefore, _, _) = TestProbe.Compute();
        var count = TestProbe.RackGpus(FacilityBuilder.MainRacks[0]).Count;
        TestLink.Publish("S11.h1.ready", "1");
        var done = new TestValue();
        yield return TestLink.Await("S11.h1.done", TestRun.StepTimeout, done);
        yield return AppliedOnHost(() => TestProbe.RackGpus(FacilityBuilder.MainRacks[0]).Count == count + 1, "H1 install");
        var (cuAfter, _, _) = TestProbe.Compute();
        CheckIncremental(run, "H1", before);
        run.Check(S11, "H1 rack door stayed open", rack0 != null && rack0.IsFrontDoorOpen, $"open={rack0?.IsFrontDoorOpen}");
        run.Check(S11, "H1 extended tray stayed out", module != null && module.ServiceState != RackModuleServiceState.Stowed, $"tray={module?.ServiceState}");
        run.Check(S11, "H1 untouched rack kept its GPU objects", SameObjects(untouched, TestProbe.RackGpus(FacilityBuilder.MainRacks[1])), $"gpus={untouched.Count}");
        run.Check(S11, "H1 compute grew by exactly the installed GPU", cuAfter - cuBefore == TestProbe.ParseInt(done.Text), $"before={cuBefore} after={cuAfter} gpuCu={done.Text}");
    }

    /// <summary>H2: the host takes a GPU out of rack 1 and lays it on the floor; on the guest the same object moves.</summary>
    private static IEnumerator RackToFloor(TestRun run)
    {
        if (run.IsHost)
        {
            yield return TestLink.Await("S11.h2.ready", TestRun.StepTimeout, new TestValue());
            var rack = TestProbe.Rack(FacilityBuilder.MainRacks[1]);
            var gpu = rack != null ? rack.GetOccupyingGpu(rack.GetSlotByIndex(0)) : null;
            var spot = FacilityBuilder.FreeSpot();
            var removed = gpu != null && RackOps.ForceRemove(rack!, gpu);
            if (removed)
            {
                FacilityBuilder.LayDown(gpu!, spot);
            }

            run.Check(S11, "H2 host moved a GPU from a rack to the floor", removed, $"spot={TestProbe.VectorText(spot)}");
            TestLink.Publish("S11.h2.done", TestProbe.VectorText(spot));
            yield break;
        }

        var guestRack = TestProbe.Rack(FacilityBuilder.MainRacks[1]);
        var tracked = guestRack != null ? guestRack.GetOccupyingGpu(guestRack.GetSlotByIndex(0)) : null;
        var before = Counters();
        var count = TestProbe.RackGpus(FacilityBuilder.MainRacks[1]).Count;
        TestLink.Publish("S11.h2.ready", "1");
        var done = new TestValue();
        yield return TestLink.Await("S11.h2.done", TestRun.StepTimeout, done);
        yield return AppliedOnHost(() => TestProbe.RackGpus(FacilityBuilder.MainRacks[1]).Count == count - 1, "H2 removal");
        var spot2 = TestProbe.ParseVector(done.Text);
        var distance = tracked != null && spot2 != null ? Vector3.Distance(tracked.transform.position, spot2.Value) : float.PositiveInfinity;
        CheckIncremental(run, "H2", before);
        run.Check(S11, "H2 the same GPU object moved to the floor", tracked != null && distance < 0.3f && TestProbe.FreeGpus().Contains(tracked), $"distance={distance:0.000}m");
    }

    /// <summary>H3: the guest moves rack 2; on the host the rack follows with its children untouched.</summary>
    private static IEnumerator MoveRack(TestRun run)
    {
        if (!run.IsHost)
        {
            yield return TestLink.Await("S11.h3.ready", TestRun.StepTimeout, new TestValue());
            var rack = TestProbe.Rack(FacilityBuilder.MainRacks[2]);
            var placeable = rack != null ? rack.GetComponent<PlaceableObjectInteractable>() : null;
            var target = rack != null ? rack.transform.position + (rack.transform.right * 0.4f) : Vector3.zero;
            placeable?.ApplyPlacement(target, rack!.transform.rotation);
            placeable?.RefreshNavMeshObstacle();
            HardwareRuntimeRegistry.NotifyChanged();
            run.Check(S11, "H3 guest moved a rack", placeable != null, $"to={TestProbe.VectorText(target)}");
            TestLink.Publish("S11.h3.done", TestProbe.VectorText(target));
            yield break;
        }

        var gpus = TestProbe.RackGpus(FacilityBuilder.MainRacks[2]);
        var before = Counters();
        TestLink.Publish("S11.h3.ready", "1");
        var done = new TestValue();
        yield return TestLink.Await("S11.h3.done", TestRun.StepTimeout, done);
        var target2 = TestProbe.ParseVector(done.Text) ?? Vector3.zero;
        yield return AppliedOnHost(() => TestProbe.Rack(FacilityBuilder.MainRacks[2]) is { } r && Vector3.Distance(r.transform.position, target2) < 0.05f, "H3 move");
        CheckIncremental(run, "H3", before);
        run.Check(S11, "H3 moved rack kept its GPU objects", SameObjects(gpus, TestProbe.RackGpus(FacilityBuilder.MainRacks[2])), $"gpus={gpus.Count}");
        run.Check(S11, "H3 rack 0's door is still open", TestProbe.Rack(FacilityBuilder.MainRacks[0])?.IsFrontDoorOpen == true, "after an unrelated rack moved");
    }

    /// <summary>H4: each side places a new rack; the other spawns just that rack.</summary>
    private static IEnumerator PlaceRacks(TestRun run)
    {
        yield return PlaceOne(run, actorIsHost: false, "mptest-guest-rack");
        yield return PlaceOne(run, actorIsHost: true, "mptest-host-rack");
    }

    private static IEnumerator PlaceOne(TestRun run, bool actorIsHost, string rackId)
    {
        var key = $"S11.h4.{rackId}";
        if (run.IsHost == actorIsHost)
        {
            yield return TestLink.Await($"{key}.ready", TestRun.StepTimeout, new TestValue());
            var rack = FacilityBuilder.PlaceRack("rack_6u", rackId);
            run.Check(S11, $"H4 {run.Side} placed rack {rackId}", rack != null, rackId);
            TestLink.Publish($"{key}.done", rack != null ? "1" : "0");
            yield break;
        }

        var before = Counters();
        TestLink.Publish($"{key}.ready", "1");
        yield return TestLink.Await($"{key}.done", TestRun.StepTimeout, new TestValue());
        yield return AppliedOnHost(() => TestProbe.Rack(rackId) != null, $"H4 {rackId}");
        CheckIncremental(run, $"H4 {rackId}", before);
        run.Check(S11, $"H4 rack 0's door is still open on the {run.Side}", !run.IsHost || TestProbe.Rack(FacilityBuilder.MainRacks[0])?.IsFrontDoorOpen == true, "after a rack was placed");
    }

    /// <summary>H5: the host delivers a GPU case; the guest opens it; the host applies the opening as a box change.</summary>
    private static IEnumerator OpenCase(TestRun run)
    {
        if (run.IsHost)
        {
            var spot = FacilityBuilder.FreeSpot();
            var made = MakeCase(spot, 4);
            yield return TestRun.Settle(6f);
            var before = Counters();
            SyncCost.BeginPhase();
            TestLink.Publish("S11.h5.ready", made != null ? TestProbe.VectorText(made.transform.position) : "none");
            yield return TestLink.Await("S11.h5.done", TestRun.StepTimeout, new TestValue());
            yield return AppliedOnHost(() => FindCase(made != null ? made.transform.position : spot) is { IsOpened: true }, "H5 case opened");
            CheckIncremental(run, "H5", before);
            CheckSingleEdit(run, "H5 the guest opening one GPU case");
            yield break;
        }

        var ready = new TestValue();
        yield return TestLink.Await("S11.h5.ready", TestRun.StepTimeout, ready);
        yield return TestRun.Settle(3f);
        var box = FindCase(TestProbe.ParseVector(ready.Text) ?? Vector3.zero);
        SyncCost.BeginPhase();
        box?.SetGpuStockOpened(true);
        run.Check(S11, "H5 guest opened the GPU case", box != null && box.IsOpened, $"gpus={box?.GpuStockCount}");
        TestLink.Publish("S11.h5.done", "1");
        yield return TestRun.Settle(3f);
        CheckSingleEdit(run, "H5 opening one GPU case");
    }

    /// <summary>H7: the same edit applied incrementally and with the forced full restore; the full one closes the open door.</summary>
    private static IEnumerator Timing(TestRun run)
    {
        var incremental = new List<double>();
        var full = new List<double>();
        for (var round = 0; round < TimingRounds * 2; round++)
        {
            var forceFull = round >= TimingRounds;
            yield return TimedEdit(run, round, forceFull, incremental, full);
        }

        if (!run.IsHost)
        {
            yield break;
        }

        var doorAfterFull = TestProbe.Rack(FacilityBuilder.MainRacks[0])?.IsFrontDoorOpen ?? true;
        AutoTest.Log($"{S11} H7 restore ms incremental=[{string.Join(",", incremental.Select(TestProbe.Num))}] full=[{string.Join(",", full.Select(TestProbe.Num))}]");
        run.Check(S11, "H7 incremental restore is faster than the full restore", incremental.Count > 0 && full.Count > 0 && Median(incremental) < Median(full),
            $"medianIncremental={Median(incremental):0.00}ms maxIncremental={(incremental.Count > 0 ? incremental.Max() : 0):0.00}ms medianFull={Median(full):0.00}ms maxFull={(full.Count > 0 ? full.Max() : 0):0.00}ms");
        run.Check(S11, "H7 the full restore closes the open rack door (the old behaviour)", !doorAfterFull, $"doorOpenAfterFull={doorAfterFull}");
    }

    private static IEnumerator TimedEdit(TestRun run, int round, bool forceFull, List<double> incremental, List<double> full)
    {
        var key = $"S11.h7.{round}";
        if (!run.IsHost)
        {
            yield return TestLink.Await($"{key}.ready", TestRun.StepTimeout, new TestValue());
            var rack = TestProbe.Rack(FacilityBuilder.MainRacks[0]);
            var gpu = rack != null ? rack.GetOccupyingGpu(rack.GetSlotByIndex(0)) : null;
            var toggled = round % 2 == 0 ? gpu != null && RackOps.ForceRemove(rack!, gpu) : rack != null && FacilityBuilder.InstallGpu(rack, 0, "gpu_tier1") != null;
            if (round % 2 == 0 && toggled)
            {
                Hardware.Incremental.Poses.Discard(gpu!.gameObject);
                HardwareRuntimeRegistry.NotifyChanged();
            }

            TestLink.Publish($"{key}.done", toggled ? "1" : "0");
            yield return TestLink.Await($"{key}.ack", TestRun.StepTimeout, new TestValue());
            yield break;
        }

        Plugin.Settings.ForceFullHardwareRestore = forceFull;
        var count = TestProbe.RackGpus(FacilityBuilder.MainRacks[0]).Count;
        var before = Counters();
        TestLink.Publish($"{key}.ready", "1");
        yield return TestLink.Await($"{key}.done", TestRun.StepTimeout, new TestValue());
        yield return AppliedOnHost(() => TestProbe.RackGpus(FacilityBuilder.MainRacks[0]).Count != count, $"H7 round {round}");
        var after = Counters();
        if (after.Inc > before.Inc)
        {
            incremental.Add(HardwareApply.LastApplyMs);
        }

        if (after.Full > before.Full)
        {
            full.Add(HardwareApply.LastFullMs);
        }

        Plugin.Settings.ForceFullHardwareRestore = false;
        TestLink.Publish($"{key}.ack", "1");
    }

    /// <summary>S12: both players take one GPU from the same opened case at once and lay it down; the case ends two lighter.</summary>
    public static IEnumerator SameCase(TestRun run)
    {
        yield return run.Begin(S12);
        yield return TestRun.Settle(4f);
        var rejections = TestProbe.HostRejections();
        var box = UnityEngine.Object.FindObjectsByType<ShippingBoxController>(FindObjectsInactive.Exclude).FirstOrDefault(b => b.IsGpuBoardStockBox && b.IsOpened && b.GpuStockCount >= 2);
        var start = box != null ? box.GpuStockCount : -1;
        var free = TestProbe.FreeGpus().Count;
        var position = box != null ? box.transform.position : Vector3.zero;
        AutoTest.Log($"{S12} {run.Side} case={(box != null)} gpus={start} free={free}");
        yield return run.Begin("S12.go");
        GpuBoardInteractable? gpu = null;
        var took = box != null && box.TryTakeGpuStock(out gpu) && gpu != null;
        if (took)
        {
            FacilityBuilder.LayDown(gpu!, position + ((run.IsHost ? Vector3.right : Vector3.left) * 0.7f));
        }

        run.Check(S12, $"{run.Side} took a GPU from the shared case", took, $"before={start}");
        yield return TestRun.Settle(15f);
        var caseNow = FindCase(position);
        var counts = $"{caseNow?.GpuStockCount ?? -1}|{TestProbe.FreeGpus().Count - free}";
        TestLink.Publish($"S12.{run.Side}", counts);
        var other = new TestValue();
        yield return TestLink.Await($"S12.{(run.IsHost ? "guest" : "host")}", TestRun.StepTimeout, other);
        run.Check(S12, $"{run.Side} case is two GPUs lighter, none duplicated", caseNow != null && caseNow.GpuStockCount == start - 2, $"start={start} now={caseNow?.GpuStockCount}");
        run.Check(S12, $"{run.Side} both taken GPUs lie on the floor", TestProbe.FreeGpus().Count - free == 2, $"newFree={TestProbe.FreeGpus().Count - free}");
        run.Check(S12, "both sides count the same", other.Text == counts, $"mine={counts} other={other.Text}");
        if (run.IsHost)
        {
            run.Check(S12, "no edit refused", TestProbe.HostRejections() == rejections, $"rejections={TestProbe.HostRejections() - rejections}");
        }

        SyncScenarios.CheckScene(run, S12);
        yield return run.IsHost ? SyncScenarios.PublishHashes(run, S12) : SyncScenarios.CompareHashes(run, S12);
    }

    /// <summary>A GPU stock case with <paramref name="gpus"/> boards, created the way a NovaMart purchase delivers one.</summary>
    private static ShippingBoxController? MakeCase(Vector3 position, int gpus)
    {
        var item = NovaMartDatabase.GetDefaultProducts().Find(p => p != null && p.id == "gpu_tier1");
        if (item == null || !DeliveryService.ResolveOrCreate().TryCreatePurchaseBox(item, position + (Vector3.up * 0.2f), Quaternion.identity, out var box) || box == null)
        {
            AutoTest.Log($"{S11} could not create a GPU case");
            return null;
        }

        box.SetGpuStockOpened(true);
        for (var i = 1; i < gpus; i++)
        {
            var gpu = FacilityBuilder.NewGpu("gpu_tier1");
            if (gpu != null && !box.TryPackGpuStock(gpu))
            {
                Object.Destroy(gpu.gameObject);
            }
        }

        box.SetGpuStockOpened(false);
        HardwareRuntimeRegistry.NotifyChanged();
        AutoTest.Log($"{S11} GPU case with {box.GpuStockCount} boards at {TestProbe.VectorText(box.transform.position)}");
        return box;
    }

    private static ShippingBoxController? FindCase(Vector3 near) =>
        UnityEngine.Object.FindObjectsByType<ShippingBoxController>(FindObjectsInactive.Exclude)
            .Where(b => b != null && b.IsGpuBoardStockBox)
            .OrderBy(b => Vector3.Distance(b.transform.position, near))
            .FirstOrDefault(b => Vector3.Distance(b.transform.position, near) < 1.5f);

    private static RackModule? OpenServiceAccess(ServerRackUnit? rack)
    {
        if (rack?.FrontDoor == null || !rack.FrontDoor.TrySetOpen(true, out var reason))
        {
            AutoTest.Log($"{S11} rack door could not open");
            return null;
        }

        rack.FrontDoor.CompleteMotionImmediate();
        var modules = new List<RackModule>();
        rack.CollectInstalledModules(modules);
        var module = modules.FirstOrDefault();
        if (module == null || !module.TryToggleServiceTray(out reason))
        {
            AutoTest.Log($"{S11} tray could not extend: {reason}");
            return module;
        }

        module.CompleteServiceMotionImmediate();
        return module;
    }

    /// <summary>A CU task standing for a running job: an incremental restore must not touch its allocation.</summary>
    private static void RegisterJob() => CUResourceManager.Instance?.RegisterOrUpdateTask(JobTask, "mp test job", 10f, -1f, Color.cyan, 0f);

    private static void CheckJobKept(TestRun run)
    {
        var task = CUResourceManager.Instance?.GetActiveTasks().Find(t => t.Id == JobTask);
        run.Check(S11, "a running CU task kept its allocation through the restores", task != null && Mathf.Approximately(task.AllocatedCU, 10f), $"task={(task != null)} cu={task?.AllocatedCU}");
        CUResourceManager.Instance?.RemoveTask(JobTask);
    }

    private static IEnumerator AppliedOnHost(System.Func<bool> applied, string what)
    {
        yield return TestRun.WaitUntil(applied, ApplyTimeout, what, new TestValue());
        yield return TestRun.Settle(2f);
    }

    /// <summary>A single normal-play edit inside the otherwise unbudgeted S11: its sync frames keep the 50 ms budget (GC frames included).</summary>
    private static void CheckSingleEdit(TestRun run, string what)
    {
        run.Check(S11, $"{what}: no {run.Side} frame of sync work over {SyncCost.BudgetMs:0} ms", SyncCost.PhaseMaxMs <= SyncCost.BudgetMs,
            $"worstFrame={SyncCost.PhaseMaxMs:0.0} ms {SyncCost.DescribePhase()} {HardwareApply.LastSummary}");
    }

    private static void CheckIncremental(TestRun run, string step, (int Inc, int Full, int Fallbacks) before)
    {
        var after = Counters();
        run.Check(S11, $"{step} applied on the {run.Side} without a full rebuild", after.Inc > before.Inc && after.Full == before.Full && after.Fallbacks == before.Fallbacks,
            $"incremental+{after.Inc - before.Inc} full+{after.Full - before.Full} fallbacks+{after.Fallbacks - before.Fallbacks} {HardwareApply.LastSummary}");
    }

    private static (int Inc, int Full, int Fallbacks) Counters()
    {
        var replica = MpSession.Instance!.Replica;
        return (replica.IncrementalHardwareRestores, replica.FullHardwareRestores, replica.IncrementalFallbacks);
    }

    private static string Totals()
    {
        var (cu, gpus, _) = TestProbe.Compute();
        return $"{cu}|{gpus}";
    }

    private static bool SameObjects(List<GpuBoardInteractable> before, List<GpuBoardInteractable> after) =>
        before.Count > 0 && before.Count == after.Count && before.All(g => g != null && after.Contains(g));

    private static double Median(List<double> values)
    {
        if (values.Count == 0)
        {
            return double.NaN;
        }

        var sorted = values.OrderBy(v => v).ToList();
        return sorted[sorted.Count / 2];
    }
}
