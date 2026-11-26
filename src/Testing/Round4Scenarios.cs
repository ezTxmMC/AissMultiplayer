using System.Collections;
using System.Linq;
using AissMultiplayer.Commands;
using AissMultiplayer.Hardware.Incremental;
using AissMultiplayer.Session;
using AissMultiplayer.Testing.Facility;
using AissMultiplayer.World;
using AIStartupSimulator.DataCenter.Commerce;
using AIStartupSimulator.DataCenter.Economy;
using AIStartupSimulator.DataCenter.Interaction;
using AIStartupSimulator.DataCenter.Runtime.Systems;
using UnityEngine;

namespace AissMultiplayer.Testing;

/// <summary>
/// S30: host simulation commits and guest edits of the same simulation fields in adjacent frames (a slice is
/// committed every frame while both sides add datasets): every addition lands exactly once on both sides and the
/// host's world equals its scene.
/// S31: the guest asks the host to hand over a store item and for a sign permit, and leaves in the same frame: the
/// paid item is not lost (its box exists or it still waits at the store) and the unused permit is given back.
/// S32: the guest plays a minigame and changes mining settings while the host mines: no full economy restore on either
/// side (no temperature reset, no office grid or NavMesh rebuild), the host keeps mining, datasets agree.
/// S33: the guest's scene drifted from its document behind the mod's back (a box gone, a box nudged, a rack GPU taken
/// out) before the host edits exactly those objects: the incremental restore succeeds without any full restore.
/// </summary>
internal static class Round4Scenarios
{
    // --- S30 -------------------------------------------------------------------------------------------

    public static IEnumerator AdjacentCommits(TestRun run)
    {
        const string S = "S30";
        const int Frames = 120;
        yield return run.Begin(S);
        yield return TestRun.Settle(3f);
        var mining = MiningOperationController.Instance;
        var start = new TestValue();
        if (run.IsHost)
        {
            start.Text = TestProbe.Num(Bronze());
            TestLink.Publish("S30.base", start.Text);
        }
        else
        {
            yield return TestLink.Await("S30.base", TestRun.StepTimeout, start);
        }

        var host = MpSession.Instance!.Host;
        var slices = host?.SimulationSlicesRun ?? 0;
        var adds = 0;
        yield return run.Begin("S30.go");
        for (var frame = 0; frame < Frames && mining != null; frame++)
        {
            // Host: a simulation slice every frame; both sides add to the same economy fields in between.
            host?.StartSimulationCycleNow();
            if (frame % (run.IsHost ? 10 : 3) == 1)
            {
                mining.AddDataset(DatasetDomain.ReinforcementLearning, DatasetTier.Bronze, 1.0);
                MpSession.Instance!.NotifyLocalChange(hardware: false);
                adds++;
            }

            yield return null;
        }

        yield return TestRun.Settle(8f);
        TestLink.Publish($"S30.{run.Side}.adds", TestProbe.Text(adds));
        var other = new TestValue();
        yield return TestLink.Await($"S30.{(run.IsHost ? "guest" : "host")}.adds", TestRun.StepTimeout, other);
        yield return TestRun.Settle(4f);
        var expected = TestProbe.ParseNum(start.Text) + adds + TestProbe.ParseInt(other.Text);
        var scene = Bronze();
        run.Check(S, $"{run.Side}: every dataset addition of both sides counted exactly once", System.Math.Abs(scene - expected) < 0.01,
            $"scene={scene:0.00} expected={expected:0.00} base={start.Text} mine+{adds} other+{other.Text}");
        if (host != null)
        {
            var world = Simulation.SimSupport.Field(host.World, "BronzeDatasetAmount");
            run.Check(S, "host: the world holds the same value as the scene and simulation slices ran between the additions",
                System.Math.Abs(world - expected) < 0.01 && host.SimulationSlicesRun - slices >= Frames / 2, $"world={world:0.00} slicesRun+{host.SimulationSlicesRun - slices}");
        }

        SyncScenarios.CheckScene(run, S);
        yield return run.IsHost ? SyncScenarios.PublishHashes(run, S) : SyncScenarios.CompareHashes(run, S);
    }

    private static double Bronze() => MiningOperationController.Instance != null ? MiningOperationController.Instance.BronzeDatasetAmount : double.NaN;

    // --- S31 -------------------------------------------------------------------------------------------

    public static IEnumerator LeaveBeforeCallback(TestRun run)
    {
        const string S = "S31";
        yield return run.Begin(S);
        yield return TestRun.Settle(3f);
        var tutorial = AIStartupSimulator.DataCenter.Quest.DemoTutorialManager.Instance;
        var tutorialWasActive = tutorial != null && tutorial.isActive;
        if (tutorial != null)
        {
            tutorial.isActive = false;
        }

        var store = MegabyteHardwareStoreService.ResolveOrCreate();
        var permits = StorefrontSignEditPermitService.ResolveOrCreate();
        if (run.IsHost)
        {
            yield return HostLeaveBeforeCallback(run, store, permits);
        }
        else
        {
            yield return GuestLeaveBeforeCallback(run, store, permits);
        }

        if (tutorial != null)
        {
            tutorial.isActive = tutorialWasActive;
        }
    }

    private static IEnumerator HostLeaveBeforeCallback(TestRun run, MegabyteHardwareStoreService store, StorefrontSignEditPermitService permits)
    {
        const string S = "S31";
        var host = MpSession.Instance!.Host!;
        MiningOperationController.Instance?.SetWalletBalance(System.Math.Max(TestProbe.Wallet(), 50_000d));
        permits.Grant(1, openCustomizer: false);
        // A slot the guest may buy under the game's own rules (no forced special offer: the game's restore keeps a
        // special only in the special slot, so a forced one would leave the guest showing another price).
        var catalog = new NovaMartStoreSession(null);
        bool Buyable(int i)
        {
            var stock = store.GetStockAt(i);
            var item = store.GetProductAt(i);
            return stock is { Quantity: > 0, AwaitingPickup: false } && item != null
                && (MegabyteHardwareStoreService.BypassesCatalogUnlock(item) || (i == MegabyteHardwareStoreService.SpecialDisplaySlot && stock.IsSpecial) || catalog.GetAccess(item).CanPurchase);
        }

        var slot = store.IsStoreUnlocked ? Enumerable.Range(0, MegabyteHardwareStoreService.MaximumDisplaySlots).Where(Buyable).DefaultIfEmpty(-1).First() : -1;
        var product = slot >= 0 ? store.GetStockAt(slot)?.ProductId ?? string.Empty : string.Empty;
        MpSession.Instance.NotifyLocalChange(hardware: false);
        yield return TestRun.Settle(6f);
        var permitsBefore = permits.PermitCount;
        var refunded = host.Leases.Refunded;
        TestLink.Publish("S31.ready", $"{slot}|{product}");
        var bought = new TestValue();
        yield return TestLink.Await("S31.bought", TestRun.StepTimeout, bought);
        var boxesBefore = ProductBoxes(product);
        yield return TestRun.WaitUntil(() => host.JoinedCount == 0, TestRun.StepTimeout * 2f, "guest gone", new TestValue());
        yield return TestRun.Settle(4f);
        var awaiting = slot >= 0 && store.GetStockAt(slot) is { AwaitingPickup: true };
        var boxes = ProductBoxes(product);
        if (slot >= 0 && bought.Text == "1")
        {
            run.Check(S, "host: the collected item is not lost (its box exists in the world, or it still waits at the store)",
                (boxes == boxesBefore + 1 && !awaiting) || (boxes == boxesBefore && awaiting), $"product={product} boxes {boxesBefore}->{boxes} awaitingPickup={awaiting} collected={StoreCommands.CollectedBoxes}");
        }
        else
        {
            AutoTest.Log($"S31 INFO store slot not available (locked or sold out: slot={slot} bought={bought.Text}); only the permit part ran");
        }

        run.Check(S, "host: the permit consumed for the departed guest was given back", permits.PermitCount == permitsBefore,
            $"permits {permitsBefore}->{permits.PermitCount} leasesRefunded+{host.Leases.Refunded - refunded} open={host.Leases.OpenCount}");
        yield return TestRun.WaitUntil(() => host.JoinedCount == 1, 300f, "guest back", new TestValue());
        yield return TestRun.Settle(6f);
        TestLink.Publish("S31.state", $"{permits.PermitCount}|{ProductBoxes(product)}|{(slot >= 0 && store.GetStockAt(slot) is { AwaitingPickup: true } ? 1 : 0)}");
    }

    private static IEnumerator GuestLeaveBeforeCallback(TestRun run, MegabyteHardwareStoreService store, StorefrontSignEditPermitService permits)
    {
        const string S = "S31";
        var ready = new TestValue();
        yield return TestLink.Await("S31.ready", TestRun.StepTimeout, ready);
        var parts = (ready.Text ?? "-1|").Split('|');
        var slot = TestProbe.ParseInt(parts[0]);
        var bought = false;
        if (slot >= 0)
        {
            store.TryPurchaseSlot(slot, out _);
            yield return TestRun.WaitUntil(() => GuestCommands.LastByVerb.ContainsKey("megabyte.buy") && store.GetStockAt(slot) is { AwaitingPickup: true }, 30f, "purchase confirmed", new TestValue());
            bought = store.GetStockAt(slot) is { AwaitingPickup: true };
        }

        yield return TestRun.WaitUntil(() => permits.PermitCount > 0, 20f, "permit visible", new TestValue());
        TestLink.Publish("S31.bought", bought ? "1" : "0");
        yield return new WaitForSecondsRealtime(1f);
        var carry = GameObject.FindWithTag("Player")?.GetComponentInChildren<PlayerBoxCarryState>(true);
        var player = GameObject.FindWithTag("Player")?.transform;
        var sent = GuestCommands.Sent;
        if (bought && carry != null && player != null)
        {
            store.TryCollectPurchasedSlot(slot, carry, player.position + (player.forward * 0.8f), player.rotation, out _);
        }

        // The editor's first edit asks the host for the permit; the session ends in the same frame.
        permits.TryConsume();
        run.Check(S, "guest: the collect and the permit request were sent before leaving", GuestCommands.Sent - sent == (bought ? 2 : 1), $"sent+{GuestCommands.Sent - sent} bought={bought}");
        MpSession.Instance!.Stop("test: leave before the host answered");
        yield return TestRun.WaitUntil(() => MpSession.Instance!.Client == null && AIStartupSimulator.DataCenter.Bootstrap.TitleScreenController.IsTitleScreenActive, 120f, "title after leaving", new TestValue());
        yield return new WaitForSecondsRealtime(3f);
        yield return run.Join("rejoin after S31");
        yield return TestRun.Settle(5f);
        var state = new TestValue();
        yield return TestLink.Await("S31.state", TestRun.StepTimeout, state);
        var product = parts.Length > 1 ? parts[1] : string.Empty;
        var mine = $"{permits.PermitCount}|{ProductBoxes(product)}|{(slot >= 0 && store.GetStockAt(slot) is { AwaitingPickup: true } ? 1 : 0)}";
        run.Check(S, "guest after rejoin: permits, the item's boxes and the store slot equal the host's", mine == state.Text, $"guest={mine} host={state.Text}");
    }

    private static int ProductBoxes(string productId) =>
        string.IsNullOrEmpty(productId)
            ? 0
            : Object.FindObjectsByType<ShippingBoxController>(FindObjectsInactive.Exclude).Count(b => b != null && b.TryCaptureSaveData(out var d) && d?.ProductIds != null && d.ProductIds.Contains(productId));

    // --- S32 -------------------------------------------------------------------------------------------

    public static IEnumerator GuestMinigameAndMining(TestRun run)
    {
        const string S = "S32";
        const int Moves = 40;
        yield return run.Begin(S);
        yield return TestRun.Settle(3f);
        var mining = MiningOperationController.Instance;
        var (thermal, navMesh, grid, full) = (TestCounters.ThermalResets, AutoTest.NavMeshRebuilds, GameWorld.GridApplies, GameWorld.FullEconomyRestores);
        if (run.IsHost)
        {
            var running = false;
            if (mining != null)
            {
                mining.SetMiningComputeAllocation(System.Math.Max(1, mining.GetMiningCoinAllocationLimit(mining.SelectedMiningCoin) / 2));
                running = mining.StartMining();
                MpSession.Instance!.NotifyLocalChange(hardware: false);
            }

            var temperature = mining != null ? mining.FacilityTemperatureC : float.NaN;
            TestLink.Publish("S32.ready", running ? "running" : "idle");
            yield return TestLink.Await("S32.done", TestRun.StepTimeout * 2f, new TestValue());
            yield return TestRun.Settle(6f);
            run.Check(S, "host: no economy reset from the guest's minigame and mining (no thermal reset, grid or NavMesh rebuild, full restore)",
                TestCounters.ThermalResets == thermal && AutoTest.NavMeshRebuilds == navMesh && GameWorld.GridApplies == grid && GameWorld.FullEconomyRestores == full,
                $"thermalResets+{TestCounters.ThermalResets - thermal} navMesh+{AutoTest.NavMeshRebuilds - navMesh} grid+{GameWorld.GridApplies - grid} full+{GameWorld.FullEconomyRestores - full} temperature {temperature:0.0}->{(mining != null ? mining.FacilityTemperatureC : float.NaN):0.0} slices={GameWorld.EconomySliceRestores}");
            if (running)
            {
                run.Check(S, "host keeps mining through the guest's actions", mining != null && mining.IsMiningRunning, $"running={mining?.IsMiningRunning}");
            }
            else
            {
                AutoTest.Log("S32 INFO the host could not start mining (no compute here); the running check was skipped");
            }

            SyncScenarios.CheckScene(run, S);
            yield return SyncScenarios.PublishHashes(run, S);
            yield break;
        }

        var ready = new TestValue();
        yield return TestLink.Await("S32.ready", TestRun.StepTimeout, ready);
        var merge = Object.FindAnyObjectByType<Merge2048ProgressService>(FindObjectsInactive.Include) ?? OpenMergeService();
        var before = Bronze();
        for (var i = 0; i < Moves && (merge != null || mining != null); i++)
        {
            if (merge != null)
            {
                merge.RegisterValidPlayerMove();
            }
            else
            {
                // No 2048 app on this side (its desktop does not exist): the move's dataset reward, as the game grants it.
                mining!.AddDataset(DatasetDomain.ReinforcementLearning, DatasetTier.Bronze, 2.0);
            }

            MpSession.Instance!.NotifyLocalChange(hardware: false);
            yield return null;
        }

        var failures = GuestCommands.Failures;
        if (mining != null)
        {
            // A real change the host must keep mining through (the host's own allocation reaches this side only with
            // its next simulation commit, so the current value here may still read 0, which would stop it).
            mining.SetMiningComputeAllocation(System.Math.Max(1, mining.GetMiningCoinAllocationLimit(mining.SelectedMiningCoin) / 3));
            if (ready.Text == "running")
            {
                mining.StartMining();
            }
        }

        yield return TestRun.Settle(6f);
        run.Check(S, "guest: minigame moves added their datasets locally (2 MB each)", System.Math.Abs(Bronze() - before - (2.0 * Moves)) < 0.5, $"via={(merge != null ? "2048 service" : "dataset reward call")} bronze {before:0.0}->{Bronze():0.0}");
        run.Check(S, "guest: mining settings went to the host as commands and were accepted", GuestCommands.LastByVerb.TryGetValue("mining.allocate", out var allocate) && allocate.Ok && GuestCommands.Failures == failures,
            $"allocate={(GuestCommands.LastByVerb.TryGetValue("mining.allocate", out var a) ? a.Message : "-")} start={(GuestCommands.LastByVerb.TryGetValue("mining.start", out var st) ? st.Message : "-")} failures+{GuestCommands.Failures - failures}");
        run.Check(S, "guest: no economy reset while applying the host's updates",
            TestCounters.ThermalResets == thermal && GameWorld.GridApplies == grid && GameWorld.FullEconomyRestores == full,
            $"thermalResets+{TestCounters.ThermalResets - thermal} navMesh+{AutoTest.NavMeshRebuilds - navMesh} grid+{GameWorld.GridApplies - grid} full+{GameWorld.FullEconomyRestores - full}");
        TestLink.Publish("S32.done", "1");
        SyncScenarios.CheckScene(run, S);
        yield return SyncScenarios.CompareHashes(run, S);
    }

    /// <summary>The 2048 app's progress service as the desktop creates it when the app first opens (it does not exist before).</summary>
    private static Merge2048ProgressService? OpenMergeService()
    {
        var desktop = Object.FindAnyObjectByType<ModernOSDesktop>(FindObjectsInactive.Include);
        var ensure = HarmonyLib.AccessTools.Method(typeof(ModernOSDesktop), "EnsureMerge2048Service");
        var service = desktop != null && ensure != null ? ensure.Invoke(desktop, null) as Merge2048ProgressService : null;
        AutoTest.Log($"S32 INFO the 2048 progress service did not exist yet; opened through the desktop: {(service != null ? "ok" : "unavailable")}");
        return service;
    }

    // --- S33 -------------------------------------------------------------------------------------------

    public static IEnumerator DriftedScene(TestRun run)
    {
        const string S = "S33";
        yield return run.Begin(S);
        yield return TestRun.Settle(3f);
        var replica = MpSession.Instance!.Replica;
        if (run.IsHost)
        {
            for (var tries = 0; LooseBoxes().Count < 3 && tries < 4; tries++)
            {
                TestProbe.Deliver(0, "host");
                yield return TestRun.Settle(8f);
            }

            var boxes = LooseBoxes().Take(2).ToList();
            var rack = TestProbe.Rack(FacilityBuilder.MainRacks[0]);
            var gpu = rack != null ? rack.allocations.Keys.FirstOrDefault() : null;
            var slot = gpu != null ? rack!.allocations[gpu].StartIndex : -1;
            TestLink.Publish("S33.targets", $"{(boxes.Count == 2 ? TestProbe.VectorText(boxes[0].transform.position) + "|" + TestProbe.VectorText(boxes[1].transform.position) : "none|none")}|{slot}");
            yield return TestLink.Await("S33.drifted", TestRun.StepTimeout, new TestValue());
            if (boxes.Count == 2)
            {
                // The host removes box A and moves box B by a step: the guest no longer has A and has B elsewhere.
                Hardware.Incremental.Poses.Discard(boxes[0].gameObject);
                var moved = boxes[1].transform.position + (boxes[1].transform.right * 1.2f);
                Hardware.Incremental.Poses.Pin(boxes[1].transform, moved, boxes[1].transform.rotation);
            }

            if (gpu != null && rack != null && RackOps.ForceRemove(rack, gpu))
            {
                Hardware.Incremental.Poses.Discard(gpu.gameObject);
            }

            MpSession.Instance.NotifyLocalChange(hardware: true);
            yield return TestRun.Settle(8f);
            TestLink.Publish("S33.edited", "1");
            yield return TestLink.Await("S33.checked", TestRun.StepTimeout * 2f, new TestValue());

            // Phase 2: the guest's next step fails on purpose; the box moves back.
            yield return TestLink.Await("S33.armed", TestRun.StepTimeout, new TestValue());
            if (boxes.Count == 2 && boxes[1] != null)
            {
                Hardware.Incremental.Poses.Pin(boxes[1].transform, boxes[1].transform.position - (boxes[1].transform.right * 1.2f), boxes[1].transform.rotation);
                MpSession.Instance.NotifyLocalChange(hardware: true);
            }

            yield return TestRun.Settle(8f);
            TestLink.Publish("S33.edited2", "1");
            yield return TestLink.Await("S33.checked2", TestRun.StepTimeout * 2f, new TestValue());
            SyncScenarios.CheckScene(run, S);
            yield return SyncScenarios.PublishHashes(run, S);
            yield break;
        }

        var targets = new TestValue();
        yield return TestLink.Await("S33.targets", TestRun.StepTimeout, targets);
        var parts = (targets.Text ?? "none|none|-1").Split('|');
        var a = parts.Length > 2 ? TestProbe.ParseVector(parts[0]) : null;
        var b = parts.Length > 2 ? TestProbe.ParseVector(parts[1]) : null;
        var slotIndex = parts.Length > 2 ? TestProbe.ParseInt(parts[2]) : -1;
        var drift = new System.Collections.Generic.List<string>();
        using (GameWorld.RestoringScope())
        {
            // Behind the mod's back: the document still lists these as the host last sent them.
            var boxA = a != null ? Nearest(a.Value) : null;
            if (boxA != null)
            {
                Hardware.Incremental.Poses.Discard(boxA.gameObject);
                drift.Add("boxA gone");
            }

            var boxB = b != null ? Nearest(b.Value) : null;
            if (boxB != null && boxB != boxA)
            {
                Hardware.Incremental.Poses.Pin(boxB.transform, boxB.transform.position + (boxB.transform.forward * 0.4f), boxB.transform.rotation);
                drift.Add("boxB nudged 0.4 m");
            }

            var rack = TestProbe.Rack(FacilityBuilder.MainRacks[0]);
            var gpu = rack != null && slotIndex >= 0 ? rack.allocations.FirstOrDefault(p => p.Value.StartIndex == slotIndex).Key : null;
            if (gpu != null && RackOps.ForceRemove(rack!, gpu))
            {
                Hardware.Incremental.Poses.Discard(gpu.gameObject);
                drift.Add($"rack GPU {slotIndex} taken out");
            }
        }

        var (monolithic, sliced, jobs, repairs) = (replica.MonolithicHardwareRestores, replica.SlicedFullHardwareRestores, replica.HardwareJobs, replica.HardwareRepairs);
        TestLink.Publish("S33.drifted", "1");
        yield return TestLink.Await("S33.edited", TestRun.StepTimeout * 2f, new TestValue());
        yield return TestRun.Settle(6f);
        run.Check(S, "guest: the host's edit of drifted objects applied incrementally (no full restore of any kind)",
            replica.MonolithicHardwareRestores == monolithic && replica.SlicedFullHardwareRestores == sliced && replica.HardwareJobs > jobs,
            $"drift=[{string.Join(", ", drift)}] monolithic+{replica.MonolithicHardwareRestores - monolithic} slicedFull+{replica.SlicedFullHardwareRestores - sliced} jobs+{replica.HardwareJobs - jobs} repairs+{replica.HardwareRepairs - repairs} last={replica.LastJob}");
        AutoTest.Log($"S33 INFO repairs+{replica.HardwareRepairs - repairs} (0 means every step held against the drift)");
        TestLink.Publish("S33.checked", "1");

        // Phase 2: a step of the next job fails (forced); the repair re-plans from the scene and converges.
        (monolithic, sliced, jobs, repairs) = (replica.MonolithicHardwareRestores, replica.SlicedFullHardwareRestores, replica.HardwareJobs, replica.HardwareRepairs);
        HardwareJob.FailNextOpForTest = true;
        TestLink.Publish("S33.armed", "1");
        yield return TestLink.Await("S33.edited2", TestRun.StepTimeout * 2f, new TestValue());
        yield return TestRun.Settle(6f);
        var forced = !HardwareJob.FailNextOpForTest;
        HardwareJob.FailNextOpForTest = false;
        run.Check(S, "guest: a failed incremental step is repaired from the scene, never by a full restore",
            forced && replica.HardwareRepairs > repairs && replica.MonolithicHardwareRestores == monolithic && replica.SlicedFullHardwareRestores == sliced,
            $"failureForced={forced} repairs+{replica.HardwareRepairs - repairs} jobs+{replica.HardwareJobs - jobs} monolithic+{replica.MonolithicHardwareRestores - monolithic} slicedFull+{replica.SlicedFullHardwareRestores - sliced} last={replica.LastJob}");
        TestLink.Publish("S33.checked2", "1");
        SyncScenarios.CheckScene(run, S);
        yield return SyncScenarios.CompareHashes(run, S);
    }

    private static System.Collections.Generic.List<ShippingBoxController> LooseBoxes() =>
        Object.FindObjectsByType<ShippingBoxController>(FindObjectsInactive.Exclude).Where(b => b != null && b.transform.parent == null).OrderBy(b => b.transform.position.x).ThenBy(b => b.transform.position.z).ToList();

    private static ShippingBoxController? Nearest(Vector3 position) =>
        LooseBoxes().Where(b => Vector3.Distance(b.transform.position, position) < 0.5f).OrderBy(b => Vector3.Distance(b.transform.position, position)).FirstOrDefault();
}
