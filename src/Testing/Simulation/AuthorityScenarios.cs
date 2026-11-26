using System.Collections;
using System.Linq;
using AissMultiplayer.Commands;
using AissMultiplayer.Session;
using AissMultiplayer.Testing.Facility;
using AIStartupSimulator.DataCenter.Commerce;
using AIStartupSimulator.DataCenter.Interaction;
using AIStartupSimulator.DataCenter.Research;
using AIStartupSimulator.DataCenter.Runtime.Computer;
using AIStartupSimulator.DataCenter.Runtime.Systems;
using UnityEngine;

namespace AissMultiplayer.Testing.Simulation;

/// <summary>
/// Round-3 authority scenarios ("no silent divergence"):
/// S19 guest manual job work and vision labelling run on the host;
/// S20 both players buy the same research node (and store slot) at once: one charge, one item;
/// S21 guest minigame reward claim is scheduled by the host (S22 checks the delivery after S10's day change);
/// S23 guest quits right after taking a GPU: the GPU exists once;
/// S24 a departed guest's queued commands are dropped, and the guest heard they were queued;
/// S25 idle budget on the populated facility (after S11/S18);
/// S26 host-side edits no hook reports (company name, sign permits) reach the guest.
/// </summary>
internal static class AuthorityScenarios
{
    private const string AudioJob = "mptest-manual-audio";
    private const string VisionJob = "mptest-manual-vision";
    private const float StartWallet = 50_000f;
    private const float IdleSeconds = 60f;
    private const float IdleBudgetMs = 8f;
    private const string HostCompany = "MP SWEEP TEST";

    // --- S19 -----------------------------------------------------------------------------------------

    public static IEnumerator ManualJobWork(TestRun run)
    {
        const string S = "S19";
        yield return run.Begin(S);
        yield return TestRun.Settle(3f);
        var jobs = ComputeJobManager.Instance;
        if (jobs == null)
        {
            run.Check(S, "job manager present", false, "no ComputeJobManager");
            yield break;
        }

        if (run.IsHost)
        {
            jobs.RegisterMailJob(AudioJob, "MP manual audio", ComputeJobType.Audio, 4, 1f, 40f, 1f);
            jobs.RegisterMailJob(VisionJob, "MP manual vision", ComputeJobType.Vision, 1, 1f, 25f, 1f);
            MpSession.Instance!.NotifyLocalChange(hardware: false);
            yield return TestRun.Settle(4f);
            MpSession.Instance!.Host!.CommitSimulationNow();
            var wallet = TestProbe.Wallet();
            TestLink.Publish("S19.jobs", "1");
            yield return TestLink.Await("S19.guestDone", TestRun.StepTimeout * 2f, new TestValue());
            yield return TestRun.Settle(4f);
            var audio = Job(AudioJob);
            var labelledJob = Job(VisionJob);
            var gained = TestProbe.Wallet() - wallet;
            run.Check(S, "the guest's manual work completed the job on the host", audio != null && audio.IsCompleted,
                $"tasks={audio?.completedTasks}/{audio?.totalTasks} state={audio?.lifecycleState}");
            // Both test jobs complete (the vision job has one task), so each reward is paid once: the gain is their sum,
            // and a second payment of either would exceed it.
            var rewards = (audio?.IsCompleted == true ? audio.rewardCash : 0f) + (labelledJob?.IsCompleted == true ? labelledJob.rewardCash : 0f);
            run.Check(S, "each job reward was paid at most once", gained < rewards + 0.01,
                $"walletGain={gained:0.00} rewards={rewards:0.00} (audio={audio?.rewardCash:0.00} granted={audio?.rewardsGranted} vision={labelledJob?.rewardCash:0.00} granted={labelledJob?.rewardsGranted})");
            run.Check(S, "the guest's vision labelling counted on the host's mask", labelledJob != null && labelledJob.completedTasks >= 1,
                $"tasks={labelledJob?.completedTasks}/{labelledJob?.totalTasks} progress={(labelledJob != null ? jobs.GetVisionTaskProgress(labelledJob) : -1f):0.00}");
            TestLink.Publish("S19.host", $"{audio?.completedTasks}|{TestProbe.Num(TestProbe.Wallet())}|{labelledJob?.completedTasks}");
            SyncScenarios.CheckScene(run, S);
            yield return SyncScenarios.PublishHashes(run, S);
            yield break;
        }

        yield return TestLink.Await("S19.jobs", TestRun.StepTimeout, new TestValue());
        yield return TestRun.WaitUntil(() => Job(AudioJob) != null && Job(VisionJob) != null, 30f, "test jobs on the guest", new TestValue());
        var before = Job(AudioJob)?.completedTasks ?? -1;
        var sent = GuestCommands.Sent;
        var failuresAtStart = GuestCommands.Failures;
        jobs.CompleteManualTask(AudioJob);
        run.Check(S, "manual work went to the host as a command; the guest's own job did not move", GuestCommands.Sent == sent + 1 && Job(AudioJob)?.completedTasks == before,
            $"commands+{GuestCommands.Sent - sent} tasks={Job(AudioJob)?.completedTasks} before={before}");
        var progressed = new TestValue();
        yield return TestRun.WaitUntil(() => (Job(AudioJob)?.completedTasks ?? -1) > before, 20f, "host progress back on the guest", progressed);
        run.Check(S, "the host's progress reached the guest", progressed.Ok, $"tasks={Job(AudioJob)?.completedTasks}");
        for (var i = 0; i < 8 && Job(AudioJob) is { } job && !job.IsCompleted; i++)
        {
            var at = job.completedTasks;
            jobs.CompleteManualTask(AudioJob);
            yield return TestRun.WaitUntil(() => (Job(AudioJob)?.completedTasks ?? at) != at || Job(AudioJob) == null, 15f, "next manual step", new TestValue());
        }

        run.Check(S, "the guest finished the job through host commands, none failed", (Job(AudioJob) == null || Job(AudioJob)!.IsCompleted) && GuestCommands.Failures == failuresAtStart,
            $"tasks={Job(AudioJob)?.completedTasks}/{Job(AudioJob)?.totalTasks} failures+{GuestCommands.Failures - failuresAtStart} last='{GuestCommands.LastMessage}'");

        var vision = Job(VisionJob);
        var work = vision != null ? jobs.GetOrCreateVisionWork(vision) : null;
        if (work != null)
        {
            for (var y = 0; y < work.Height; y += 10)
            {
                jobs.ApplyVisionPlayerStrokeSegment(VisionJob, 0, y, work.Width - 1, y, 25, -1, 1f);
            }
        }

        var localProgress = work?.Progress ?? -1f;
        yield return new WaitForSecondsRealtime(0.5f);
        jobs.CompleteManualTask(VisionJob);
        var labelled = new TestValue();
        yield return TestRun.WaitUntil(() => (Job(VisionJob)?.completedTasks ?? 0) >= 1, 20f, "vision task counted by the host", labelled);
        run.Check(S, "the guest's labelled image counted (strokes applied on the host first)", labelled.Ok,
            $"localProgress={localProgress:0.00} tasks={Job(VisionJob)?.completedTasks} last='{GuestCommands.LastMessage}'");
        TestLink.Publish("S19.guestDone", "1");
        var host = new TestValue();
        yield return TestLink.Await("S19.host", TestRun.StepTimeout, host);
        yield return TestRun.Settle(4f);
        var parts = (host.Text ?? "-|nan|-").Split('|');
        run.Check(S, "wallets equal after the job reward", System.Math.Abs(TestProbe.Wallet() - TestProbe.ParseNum(parts[1])) < 0.01, $"host={parts[1]} guest={TestProbe.Wallet():0.00}");
        SyncScenarios.CheckScene(run, S);
        yield return SyncScenarios.CompareHashes(run, S);
    }

    private static ComputeJobData? Job(string id) => ComputeJobManager.Instance != null && ComputeJobManager.Instance.activeJobs.TryGetValue(id, out var job) ? job : null;

    // --- S20 -----------------------------------------------------------------------------------------

    public static IEnumerator SamePurchase(TestRun run)
    {
        const string S = "S20";
        yield return run.Begin(S);
        yield return TestRun.Settle(3f);
        // The demo tutorial locks the Megabyte store and every research node but one; it is suspended on both sides for
        // this race only (in memory, nothing persisted) so a paid node and a store slot can be bought.
        var tutorial = AIStartupSimulator.DataCenter.Quest.DemoTutorialManager.Instance;
        var tutorialWasActive = tutorial != null && tutorial.isActive;
        if (tutorial != null)
        {
            tutorial.isActive = false;
        }

        var research = Research();
        var ready = new TestValue();
        if (run.IsHost)
        {
            MiningOperationController.Instance?.SetWalletBalance(StartWallet);
            MpSession.Instance!.NotifyLocalChange(hardware: false);
            yield return TestRun.Settle(6f);
            // A paid node when one is purchasable; a publication (read for free) only as a fallback.
            var item = ResearchDatabase.GetResearchItems()
                .Where(i => i != null && i.price > 0 && i.price < StartWallet / 2 && !research.IsUnlocked(i) && (IsPublication(i) ? research.CanReadPublication(i) : research.CanPurchase(i)))
                .OrderBy(i => IsPublication(i) ? 1 : 0)
                .FirstOrDefault();
            var store = MegabyteHardwareStoreService.ResolveOrCreate();
            var slot = store.IsStoreUnlocked ? Enumerable.Range(0, 16).Where(i => store.GetStockAt(i) is { Quantity: > 0 } s && s.UnitPrice < StartWallet / 4).DefaultIfEmpty(-1).First() : -1;
            ready.Text = $"{item?.id ?? "none"}|{slot}|{TestProbe.Num(TestProbe.Wallet())}|{(slot >= 0 ? store.GetStockAt(slot)?.Quantity ?? 0 : 0)}";
            TestLink.Publish("S20.ready", ready.Text);
        }
        else
        {
            yield return TestLink.Await("S20.ready", TestRun.StepTimeout, ready);
            yield return TestRun.WaitUntil(() => System.Math.Abs(TestProbe.Wallet() - StartWallet) < 0.01, 20f, "guest wallet at the start amount", new TestValue());
        }

        var parts = (ready.Text ?? "none|-1|0").Split('|');
        var itemId = parts[0];
        var slotIndex = TestProbe.ParseInt(parts[1]);
        var target = ResearchDatabase.GetItemById(itemId);
        // Publications are read, not bought (ResearchLibrarySession.ReadPublication charges nothing).
        var price = target != null && !IsPublication(target) ? target.price : 0d;
        var stockPrice = slotIndex >= 0 ? MegabyteHardwareStoreService.ResolveOrCreate().GetStockAt(slotIndex)?.UnitPrice ?? 0f : 0f;
        // With one unit in stock only one purchase can stand; with more, both players legitimately get one each.
        var stockUnits = parts.Length > 3 ? System.Math.Min(TestProbe.ParseInt(parts[3]), 2) : 1;
        var start = TestProbe.Wallet();
        var failures = GuestCommands.Failures;
        yield return run.Begin("S20.go");
        var researchBought = target != null && research.Purchase(target);
        var storeBought = slotIndex >= 0 && MegabyteHardwareStoreService.ResolveOrCreate().TryPurchaseSlot(slotIndex, out _);
        AutoTest.Log($"S20 {run.Side} bought research={researchBought} store={storeBought} (item={itemId} slot={slotIndex})");
        yield return TestRun.Settle(10f);
        var spent = start - TestProbe.Wallet();
        var expected = price + (stockPrice * stockUnits);
        TestLink.Publish($"S20.{run.Side}", TestProbe.Num(TestProbe.Wallet()));
        var other = new TestValue();
        yield return TestLink.Await($"S20.{(run.IsHost ? "guest" : "host")}", TestRun.StepTimeout, other);
        run.Check(S, "a research node exists to race for", target != null, $"item={itemId}");
        run.Check(S, $"{run.Side}: the same node (and slot) bought by both was charged exactly once", target == null || System.Math.Abs(spent - expected) < 0.01,
            $"spent={spent:0.00} expected={expected:0.00} research={price:0.00} publication={target != null && IsPublication(target)} store={stockPrice:0.00}x{stockUnits} storeRaced={slotIndex >= 0}");
        run.Check(S, "wallets equal on both sides", System.Math.Abs(TestProbe.Wallet() - TestProbe.ParseNum(other.Text)) < 0.01, $"mine={TestProbe.Wallet():0.00} other={other.Text}");
        if (slotIndex < 0)
        {
            AutoTest.Log("S20 INFO Megabyte store locked by the tutorial or out of stock; only the research race ran");
        }

        run.Check(S, "the race spent real cash (a paid research node or a store slot)", price > 0 || stockPrice > 0, $"research={price:0.00} store={stockPrice:0.00}");
        if (!run.IsHost)
        {
            run.Check(S, "the guest was told its duplicate purchase was refused", target == null || GuestCommands.Failures > failures,
                $"refusals={GuestCommands.Failures - failures} research={(GuestCommands.LastByVerb.TryGetValue("research.buy", out var r) ? r.Message : "-")} store={(GuestCommands.LastByVerb.TryGetValue("megabyte.buy", out var m) ? m.Message : "-")}");
        }

        if (tutorial != null)
        {
            tutorial.isActive = tutorialWasActive;
        }

        SyncScenarios.CheckScene(run, S);
        yield return run.IsHost ? SyncScenarios.PublishHashes(run, S) : SyncScenarios.CompareHashes(run, S);
    }

    private static bool IsPublication(ResearchItem item) => string.Equals(item.category, "Model", System.StringComparison.OrdinalIgnoreCase);

    private static ResearchLibrarySession Research()
    {
        var hub = Object.FindAnyObjectByType<DesktopAppServiceHub>(FindObjectsInactive.Include);
        return hub != null ? hub.GetResearchLibrarySession() : new ResearchLibrarySession(null);
    }

    // --- S21 / S22 ---------------------------------------------------------------------------------

    /// <summary>The guest claims a trophy; the host schedules its delivery for the next day.</summary>
    public static IEnumerator RewardClaim(TestRun run)
    {
        const string S = "S21";
        yield return run.Begin(S);
        yield return TestRun.Settle(3f);
        if (!DemoContentPolicy.AreMinigameRewardsEnabled)
        {
            AutoTest.Log("SKIP S21 minigame rewards are disabled in this demo build (DemoContentPolicy.AreMinigameRewardsEnabled=false); the claim cannot be made by anyone");
            if (!run.IsHost)
            {
                var sent = GuestCommands.Sent;
                var claimed = Binding("apple-game").TryClaim(TrophyMask("apple-game"));
                run.Check(S, "with rewards disabled the guest's claim is refused locally and nothing is sent", !claimed && GuestCommands.Sent == sent, $"claimed={claimed} sent+{GuestCommands.Sent - sent}");
            }

            yield break;
        }

        if (run.IsHost)
        {
            var result = new TestValue();
            yield return TestLink.Await("S21.claimed", TestRun.StepTimeout, result);
            yield return TestRun.Settle(4f);
            var record = TrophyRecord("apple-game");
            var day = AIStartupSimulator.DataCenter.World.GameTimeManager.Instance?.CurrentDay ?? -1;
            var scheduled = (int?)record?["ScheduledDay"] ?? -1;
            run.Check(S, "the host scheduled the guest's trophy for the next day", record != null && (bool?)record["Claimed"] == true && scheduled == day + 1,
                $"record={record?.ToString(Newtonsoft.Json.Formatting.None)} day={day}");
            yield break;
        }

        var apple = AppleGameProgressService.Instance;
        if (apple != null)
        {
            apple.HighScore = 1_000_000;
        }

        var ok = Binding("apple-game").TryClaim(TrophyMask("apple-game"));
        yield return TestRun.WaitUntil(() => GuestCommands.LastByVerb.ContainsKey("reward.claim"), 20f, "claim answered", new TestValue());
        var answered = GuestCommands.LastByVerb.TryGetValue("reward.claim", out var answer);
        run.Check(S, "the guest's claim ran on the host", ok && answered && answer.Ok, $"sent={ok} answer={(answered ? answer.Message : "none")}");
        TestLink.Publish("S21.claimed", answered && answer.Ok ? "1" : "0");
    }

    /// <summary>After S10's day change: the claimed trophy was delivered by the host and the guest sees the box.</summary>
    public static IEnumerator RewardDelivered(TestRun run)
    {
        const string S = "S22";
        yield return run.Begin(S);
        if (!DemoContentPolicy.AreMinigameRewardsEnabled)
        {
            AutoTest.Log("SKIP S22 minigame rewards are disabled in this demo build; nothing can be delivered");
            yield break;
        }

        yield return TestRun.Settle(6f);
        var record = TrophyRecord("apple-game");
        run.Check(S, $"{run.Side} sees the guest's trophy delivered the next day", (bool?)record?["Delivered"] == true, $"record={record?.ToString(Newtonsoft.Json.Formatting.None)}");
        SyncScenarios.CheckScene(run, S);
    }

    private static MinigameRewardClaimBinding Binding(string gameId)
    {
        var apple = AppleGameProgressService.Instance;
        return new MinigameRewardClaimBinding
        {
            gameId = gameId,
            deliveryService = Object.FindAnyObjectByType<MinigameRewardDeliveryService>(FindObjectsInactive.Include),
            scoreProvider = () => apple != null ? apple.HighScore : 0,
            claimedMaskProvider = () => apple != null ? apple.ClaimedRewardMask : 0,
            claimReward = mask => apple != null && apple.TryClaimReward(mask),
        };
    }

    private static int TrophyMask(string gameId) =>
        MinigameRewardCatalog.GetRewards(gameId).Where(r => r.Kind == MinigameRewardKind.Trophy).Select(r => r.Mask).DefaultIfEmpty(1).First();

    /// <summary>The shared document's record (the host's world, the guest's mirror of it).</summary>
    private static Newtonsoft.Json.Linq.JObject? TrophyRecord(string gameId)
    {
        var session = MpSession.Instance!;
        if (session.Host != null)
        {
            session.Host.CommitSimulationNow();
        }

        var doc = session.Host?.World ?? session.Client?.SyncedDocument;
        return (doc?["MinigameRewardDeliveries"]?["Trophies"] as Newtonsoft.Json.Linq.JArray)?.OfType<Newtonsoft.Json.Linq.JObject>().FirstOrDefault(t => (string?)t["GameId"] == gameId);
    }

    // --- S23 -----------------------------------------------------------------------------------------

    /// <summary>The guest takes a free GPU into its inventory and leaves in the same frame; the GPU must exist exactly once.</summary>
    public static IEnumerator QuitAfterPickup(TestRun run)
    {
        const string S = "S23";
        yield return run.Begin(S);
        yield return TestRun.Settle(4f);
        if (run.IsHost)
        {
            if (TestProbe.FreeGpus().Count == 0)
            {
                var gpu = FacilityBuilder.NewGpu("gpu_tier1");
                if (gpu != null)
                {
                    FacilityBuilder.LayDown(gpu, FacilityBuilder.FreeSpot());
                }

                MpSession.Instance!.NotifyLocalChange(hardware: true);
                yield return TestRun.Settle(6f);
            }

            var free = TestProbe.FreeGpus().Count;
            var first = TestProbe.FreeGpus().FirstOrDefault();
            TestLink.Publish("S23.gpu", first != null ? TestProbe.VectorText(first.transform.position) : "none");
            var host = MpSession.Instance!.Host!;
            // The guest cannot signal its departure (it is offline then); its leaving is seen directly.
            yield return TestRun.WaitUntil(() => host.JoinedCount == 0, TestRun.StepTimeout, "guest gone", new TestValue());
            yield return TestRun.WaitUntil(() => host.JoinedCount == 1, 300f, "guest back", new TestValue());
            yield return TestRun.Settle(6f);
            var freeDelta = TestProbe.FreeGpus().Count - free;
            var guest = new TestValue();
            yield return TestLink.Await("S23.guest", TestRun.StepTimeout, guest);
            var held = TestProbe.ParseInt(guest.Text);
            run.Check(S, "the GPU taken right before leaving exists exactly once (floor or inventory, not both)", freeDelta + held == 0 && held is 0 or 1,
                $"floorDelta={freeDelta} guestInventoryDelta={held}");
            run.Check(S, "the last-moment pickup was kept (forced flush acknowledged before the inventory upload)", freeDelta == -1 && held == 1, $"floorDelta={freeDelta} guestInventoryDelta={held}");
            yield break;
        }

        var spot = new TestValue();
        yield return TestLink.Await("S23.gpu", TestRun.StepTimeout, spot);
        var inventory = PlayerInventoryManager.Instance;
        var before = inventory != null ? inventory.TotalGpuCount : -1;
        var at = TestProbe.ParseVector(spot.Text);
        var took = at != null && inventory != null && InventoryRace.TakeNearest(inventory, at.Value);
        MpSession.Instance!.Stop("test: quit right after pickup");
        run.Check(S, "guest took the GPU and left in the same frame", took, $"spot={spot.Text}");
        yield return TestRun.WaitUntil(() => MpSession.Instance!.Client == null && AIStartupSimulator.DataCenter.Bootstrap.TitleScreenController.IsTitleScreenActive, 120f, "title after quitting", new TestValue());
        yield return new WaitForSecondsRealtime(3f);
        yield return run.Join("rejoin after the quick quit");
        yield return TestRun.Settle(5f);
        var after = PlayerInventoryManager.Instance != null ? PlayerInventoryManager.Instance.TotalGpuCount : -1;
        TestLink.Publish("S23.guest", TestProbe.Text(after - before));
    }

    // --- S24 -----------------------------------------------------------------------------------------

    /// <summary>
    /// The host carries a box, the guest moves another one (its hardware edit waits for the host's free hands),
    /// then sends commands that depend on the layout: they are queued (the guest is told), and when the guest
    /// leaves they are dropped instead of running later.
    /// </summary>
    public static IEnumerator DepartedCommands(TestRun run)
    {
        const string S = "S24";
        const int Commands = 3;
        yield return run.Begin(S);
        yield return TestRun.Settle(3f);
        if (run.IsHost)
        {
            while (TestProbe.SceneBoxes() < 2)
            {
                TestProbe.Deliver(0, "host");
                yield return TestRun.Settle(8f);
            }

            var host = MpSession.Instance!.Host!;
            var carry = GameObject.FindWithTag("Player")?.GetComponentInChildren<PlayerBoxCarryState>(true);
            var boxes = Object.FindObjectsByType<ShippingBoxController>(FindObjectsInactive.Exclude).ToList();
            var heldBox = carry == null ? null : boxes.FirstOrDefault(carry.TryPickUp);
            var held = heldBox != null;
            var (executed, purged) = (host.Commands.Executed, host.Commands.Purged);
            TestLink.Publish("S24.holding", held ? TestProbe.VectorText(Spot(heldBox!)) : "none");
            // The guest cannot signal its departure (it is offline then); its leaving is seen directly.
            yield return TestRun.WaitUntil(() => host.JoinedCount == 0, TestRun.StepTimeout * 2f, "guest gone", new TestValue());
            run.Check(S, "the departed guest's waiting commands were dropped, none ran", host.Commands.Purged - purged >= Commands && host.Commands.Executed == executed && host.Commands.QueuedCount == 0,
                $"held={held} purged+{host.Commands.Purged - purged} executed+{host.Commands.Executed - executed} queued={host.Commands.QueuedCount}");
            carry?.DropBox();
            yield return TestRun.WaitUntil(() => host.JoinedCount == 1, 300f, "guest back", new TestValue());
            yield return TestRun.Settle(6f);
            yield break;
        }

        var holding = new TestValue();
        yield return TestLink.Await("S24.holding", TestRun.StepTimeout, holding);
        var hostBox = TestProbe.ParseVector(holding.Text);
        var client = MpSession.Instance!.Client!;
        var sentBefore = client.SentPatchCount;
        var guestCarry = GameObject.FindWithTag("Player")?.GetComponentInChildren<PlayerBoxCarryState>(true);
        // A box other than the one in the host's hands (that one still rests at its old spot here).
        var picked = guestCarry != null && hostBox != null && Object.FindObjectsByType<ShippingBoxController>(FindObjectsInactive.Exclude)
            .Where(b => Vector3.Distance(b.transform.position, hostBox.Value) > 0.5f).Any(guestCarry.TryPickUp);
        // Carried for a moment and set down to one side, so the layout really changes (a pick-up and drop in the
        // same frame leaves the box where it was and sends nothing).
        yield return new WaitForSecondsRealtime(1f);
        var moved = guestCarry != null ? guestCarry.CarriedBox : null;
        guestCarry?.DropBox();
        SyncScenarios.StepAside(moved);
        yield return TestRun.WaitUntil(() => client.SentPatchCount > sentBefore && client.PendingPatches == 0, 30f, "box move acknowledged", new TestValue());
        var queued = GuestCommands.Queued;
        for (var i = 0; i < Commands; i++)
        {
            GuestCommands.TryForward("lab.rename", new Newtonsoft.Json.Linq.JObject { ["runId"] = 990_000 + i, ["name"] = "mptest" });
        }

        yield return TestRun.WaitUntil(() => GuestCommands.Queued > queued, 15f, "queued notice", new TestValue());
        run.Check(S, "the guest was told at once that its commands wait on the host", hostBox != null && picked && GuestCommands.Queued > queued,
            $"hostHolding={holding.Text} movedBox={picked} queuedNotices+{GuestCommands.Queued - queued}");
        MpSession.Instance!.Stop("test: leave with commands queued");
        yield return TestRun.WaitUntil(() => MpSession.Instance!.Client == null && AIStartupSimulator.DataCenter.Bootstrap.TitleScreenController.IsTitleScreenActive, 120f, "title after leaving", new TestValue());
        yield return new WaitForSecondsRealtime(3f);
        yield return run.Join("rejoin after S24");
        yield return TestRun.Settle(5f);
    }

    // --- S25 -----------------------------------------------------------------------------------------

    /// <summary>S4 again on the populated facility: no capture and no frame of sync work over 8 ms while idle.</summary>
    public static IEnumerator PopulatedIdle(TestRun run)
    {
        const string S = "S25";
        yield return run.Begin(S);
        yield return TestRun.Settle(10f);
        var replica = MpSession.Instance!.Replica;
        var restores = TestProbe.Restores();
        replica.ResetMaxCapture();
        SyncCost.BeginPhase();
        var frames = new FrameStats();
        AutoTest.FrameSinks.Add(frames);
        var (drops, navMeshes, direct) = (AutoTest.PerformanceDrops, AutoTest.NavMeshRebuilds, AissMultiplayer.World.GameWorld.EconomySliceRestores);
        yield return new WaitForSecondsRealtime(IdleSeconds);
        AutoTest.FrameSinks.Remove(frames);
        var details = $"maxCaptureMs={replica.MaxCaptureMs:0.0} maxFrameCaptureMs={replica.MaxFrameCaptureMs:0.0} capturesWithGc={replica.CapturesWithGc} {SyncCost.DescribePhase()} restores+{TestProbe.Restores() - restores} " +
            $"slowest={AissMultiplayer.World.GameWorld.SlowestCapture} in {IdleSeconds:0}s";
        var whole = $"frames[{frames.Describe()}] performanceDrops+{AutoTest.PerformanceDrops - drops} navMeshRebuilds+{AutoTest.NavMeshRebuilds - navMeshes} economySliceRestores+{AissMultiplayer.World.GameWorld.EconomySliceRestores - direct}";
        AutoTest.Log($"S25 COST {run.Side} idle on the populated facility: {details} {whole}");
        run.Check(S, $"{run.Side} no idle capture over {IdleBudgetMs:0} ms on the populated facility", replica.MaxCaptureMs <= IdleBudgetMs, details);
        // A frame in which a garbage collection ran carries the collector's pause (the whole heap, not this frame's
        // work): those frames are reported apart and held to the smoothness budget instead of the idle one.
        run.Check(S, $"{run.Side} no frame of sync work over {IdleBudgetMs:0} ms while idle (whole session path, frames without a GC)", SyncCost.PhaseMaxWithoutGcMs <= IdleBudgetMs,
            $"maxWithoutGc={SyncCost.PhaseMaxWithoutGcMs:0.0} {details}");
        run.Check(S, $"{run.Side} idle frames with a garbage collection stay within {SyncCost.BudgetMs:0} ms", SyncCost.PhaseGcMaxMs <= SyncCost.BudgetMs, $"gcMax={SyncCost.PhaseGcMaxMs:0.0} {details}");
        // The session tick does not see work the game defers to the next frame (a NavMesh rebuild after an economy restore).
        run.Check(S, $"{run.Side} no whole frame over 50 ms and no NavMesh rebuild while idle", frames.Hitches == 0 && AutoTest.NavMeshRebuilds == navMeshes, whole);
    }

    private static Vector3 Spot(Component box) => box.transform.position;

    // --- S26 -----------------------------------------------------------------------------------------

    /// <summary>The host renames the company and gets a sign permit through paths no change hook sees; the host sweep sends them.</summary>
    public static IEnumerator HostSweep(TestRun run)
    {
        const string S = "S26";
        yield return run.Begin(S);
        yield return TestRun.Settle(3f);
        var permits = StorefrontSignEditPermitService.ResolveOrCreate();
        var profile = CompanyProfileManager.ResolveOrCreate();
        if (run.IsHost)
        {
            profile.SetCompanyName(HostCompany);
            permits.Grant(1, openCustomizer: false);
            TestLink.Publish("S26.changed", $"{profile.CompanyName}|{permits.PermitCount}");
            yield return TestLink.Await("S26.seen", TestRun.StepTimeout, new TestValue());
            yield break;
        }

        var changed = new TestValue();
        yield return TestLink.Await("S26.changed", TestRun.StepTimeout, changed);
        var parts = (changed.Text ?? "-|-1").Split('|');
        var seen = new TestValue();
        yield return TestRun.WaitUntil(() => profile.CompanyName == parts[0] && permits.PermitCount == TestProbe.ParseInt(parts[1]), 30f, "host company name and permits on the guest", seen);
        run.Check(S, "host-side company name and sign permits reached the guest without any hook", seen.Ok,
            $"host={changed.Text} guest={profile.CompanyName}|{permits.PermitCount}");
        TestLink.Publish("S26.seen", "1");
    }
}
