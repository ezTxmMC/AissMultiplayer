using System.Collections;
using System.Linq;
using AissMultiplayer.Session;
using AissMultiplayer.Testing.Facility;
using AissMultiplayer.World;
using AIStartupSimulator.DataCenter.Interaction;
using AIStartupSimulator.DataCenter.Runtime.Systems;
using UnityEngine;

namespace AissMultiplayer.Testing;

/// <summary>
/// S35: host and guest rename the company at the same moment; the guest's edit reaches the host after the host's own
/// rename (its base is the old name): the host keeps its value and the guest is told, never silently overwritten.
/// S36: the host picks up two free GPUs in one capture while the guest already took one of them: the host's capture
/// is not merged, only its own inventory change is undone (the uncontested GPU goes back where the world has it), and
/// every GPU exists exactly once.
/// </summary>
internal static class Round5Scenarios
{
    private static readonly string[] NameKeys = { "CompanyName" };

    // --- S35 -------------------------------------------------------------------------------------------

    public static IEnumerator SameFieldRace(TestRun run)
    {
        const string S = "S35";
        yield return run.Begin(S);
        yield return TestRun.Settle(3f);
        var profile = CompanyProfileManager.ResolveOrCreate();
        if (run.IsHost)
        {
            var host = MpSession.Instance!.Host!;
            var notices = host.ConflictNotices;
            yield return run.Begin("S35.go");
            // The host's rename is committed first, in this frame; the guest's arrives with the old name as its base.
            profile.SetCompanyName("HOST RACE NAME");
            var committed = host.CommitKeysNowForTest(NameKeys);
            TestLink.Publish("S35.host", committed ? "1" : "0");
            yield return TestLink.Await("S35.guest", TestRun.StepTimeout, new TestValue());
            yield return TestRun.Settle(4f);
            run.Check(S, "host: the guest's late rename conflicted, the host value was kept and the guest was told",
                host.ConflictNotices == notices + 1 && profile.CompanyName == "HOST RACE NAME",
                $"conflictNotices+{host.ConflictNotices - notices} name={profile.CompanyName} committed={committed}");
            yield return SyncScenarios.PublishHashes(run, S);
            yield break;
        }

        var client = MpSession.Instance!.Client!;
        var noticed = client.ConflictsNoticed;
        yield return run.Begin("S35.go");
        yield return TestLink.Await("S35.host", TestRun.StepTimeout, new TestValue());
        // The host's update may be in this frame's packets already: the rename is captured and sent before it restores.
        profile.SetCompanyName("GUEST RACE NAME");
        var sent = client.SendKeysNowForTest(NameKeys);
        TestLink.Publish("S35.guest", sent ? "1" : "0");
        var told = new TestValue();
        yield return TestRun.WaitUntil(() => client.ConflictsNoticed > noticed && profile.CompanyName == "HOST RACE NAME", 20f, "conflict notice and the host's name", told);
        run.Check(S, "guest: its conflicting rename was undone with a notice (never silently)", told.Ok,
            $"sent={sent} conflictsNoticed+{client.ConflictsNoticed - noticed} name={profile.CompanyName}");
        yield return TestRun.Settle(2f);
        SyncScenarios.CheckScene(run, S);
        yield return SyncScenarios.CompareHashes(run, S);
    }

    private static int LooseGpusInWorld(HostSession host) =>
        (host.World[WorldKeys.Hardware]?["LooseGpus"] as Newtonsoft.Json.Linq.JArray)?.Count ?? -1;

    // --- S36 -------------------------------------------------------------------------------------------

    public static IEnumerator HostLosesMixedPickup(TestRun run)
    {
        const string S = "S36";
        yield return run.Begin(S);
        yield return TestRun.Settle(3f);
        var inventory = PlayerInventoryManager.Instance;
        var spots = new TestValue();
        if (run.IsHost)
        {
            // Two GPUs a step apart, each of a model no other free GPU near them has: a removal can only mean that GPU.
            var player = GameObject.FindWithTag("Player");
            var basis = player != null ? player.transform.position + (player.transform.forward * 1.2f) : FacilityBuilder.FreeSpot();
            var side = player != null ? player.transform.right : Vector3.right;
            var spotForA = basis;
            var spotForX = basis + (side * 1.4f);
            string Unused(Vector3 at, string? except) => new[] { "gpu_tier2", "gpu_tier5", "gpu_tier1", "gpu_tier6" }
                .FirstOrDefault(m => m != except && !TestProbe.FreeGpus().Any(g => g.GpuPrefabId == m && Vector3.Distance(g.transform.position, at) < 4f)) ?? "gpu_tier1";
            var modelA = Unused(spotForA, null);
            var modelX = Unused(spotForX, modelA);
            var a = FacilityBuilder.NewGpu(modelA);
            var x = FacilityBuilder.NewGpu(modelX);
            AutoTest.Log($"S36 INFO models A={modelA} ({a != null}) X={modelX} ({x != null})");
            if (a != null && x != null)
            {
                FacilityBuilder.LayDown(a, spotForA);
                FacilityBuilder.LayDown(x, spotForX);
            }

            MpSession.Instance!.NotifyLocalChange(hardware: true);
            yield return TestRun.Settle(6f);
            spots.Text = a != null && x != null ? $"{TestProbe.VectorText(a.transform.position)}|{TestProbe.VectorText(x.transform.position)}" : null;
            TestLink.Publish("S36.gpus", spots.Text ?? "none");
        }
        else
        {
            yield return TestLink.Await("S36.gpus", TestRun.StepTimeout, spots);
        }

        var parts = (spots.Text ?? "none").Split('|');
        var spotA = parts.Length == 2 ? TestProbe.ParseVector(parts[0]) : null;
        var spotX = parts.Length == 2 ? TestProbe.ParseVector(parts[1]) : null;
        var free = TestProbe.FreeGpus().Count;
        var held = inventory != null ? inventory.TotalGpuCount : -1;
        if (spotA == null || spotX == null || inventory == null)
        {
            run.Check(S, $"{run.Side} setup: two free GPUs", false, $"spots={spots.Text}");
            yield break;
        }

        if (run.IsHost)
        {
            var host = MpSession.Instance!.Host!;
            var refusals = host.HostHardwareRefusals;
            // The host's hands are "busy": the guest's committed pickup cannot restore into its scene yet, and its own
            // capture waits too, so it is taken against the old layout (as a pickup in the same moment would be).
            PlayerBusy.ForcedForTest = true;
            var looseBefore = LooseGpusInWorld(host);
            yield return run.Begin("S36.go");
            yield return TestRun.WaitUntil(() => LooseGpusInWorld(host) < looseBefore, 20f, "guest pickup committed", new TestValue());
            var tookA = InventoryRace.TakeNearest(inventory, spotA.Value);
            var tookX = InventoryRace.TakeNearest(inventory, spotX.Value);
            PlayerBusy.ForcedForTest = false;
            yield return TestRun.Settle(8f);
            var heldDelta = inventory.TotalGpuCount - held;
            var freeDelta = TestProbe.FreeGpus().Count - free;
            run.Check(S, "host: its pickup that lost the race was undone, not merged (no GPU twice, none lost)",
                tookA && tookX && host.HostHardwareRefusals == refusals + 1 && heldDelta == 0 && freeDelta == -1,
                $"took={tookA}/{tookX} hostRefusals+{host.HostHardwareRefusals - refusals} inventoryDelta={heldDelta} freeDelta={freeDelta} docBoxes={TestProbe.DocumentBoxes()}");
            TestLink.Publish("S36.host", $"{heldDelta}|{freeDelta}");
            yield return TestLink.Await("S36.guest", TestRun.StepTimeout, new TestValue());
            SyncScenarios.CheckScene(run, S);
            yield return SyncScenarios.PublishHashes(run, S);
            yield break;
        }

        yield return run.Begin("S36.go");
        var took = InventoryRace.TakeNearest(inventory, spotX.Value);
        const bool sent = true;
        var result = new TestValue();
        yield return TestLink.Await("S36.host", TestRun.StepTimeout * 2f, result);
        yield return TestRun.Settle(4f);
        var deltas = (result.Text ?? "9|9").Split('|').Select(TestProbe.ParseInt).ToArray();
        var mine = inventory.TotalGpuCount - held;
        run.Check(S, "guest kept the GPU it took first; the contested GPU exists exactly once and the other one is back on the floor",
            took && mine == 1 && deltas[0] + mine == 1 && TestProbe.FreeGpus().Count - free == -1,
            $"took={took} sent={sent} guestInventoryDelta={mine} host={result.Text} guestFreeDelta={TestProbe.FreeGpus().Count - free}");
        TestLink.Publish("S36.guest", "1");
        SyncScenarios.CheckScene(run, S);
        yield return SyncScenarios.CompareHashes(run, S);
    }
}
