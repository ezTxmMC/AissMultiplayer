using System.Collections;
using System.Linq;
using AissMultiplayer.Commands;
using AissMultiplayer.Patches;
using AissMultiplayer.Session;
using AissMultiplayer.Testing.Facility;
using AissMultiplayer.World;
using AIStartupSimulator.DataCenter.Bootstrap;
using AIStartupSimulator.DataCenter.Interaction;
using AIStartupSimulator.DataCenter.Runtime.Interaction;
using AIStartupSimulator.DataCenter.Runtime.Systems;
using UnityEngine;

namespace AissMultiplayer.Testing.Simulation;

/// <summary>
/// S27: dataset processing in the AI Lab is refused on a guest (with a notice) and changes nothing anywhere.
/// S28: the host takes GPU X; the guest, not yet seeing that, takes X too and then a second GPU Y before the
/// refusal of its first edit arrives. Only X leaves the guest's inventory again; Y stays; every GPU exists once.
/// S29: the guest takes a GPU and leaves through the game's pause menu (Main Menu): the pickup reaches the host
/// before the session ends, the guest ends at the title with the session stopped, and Load / New Game were refused
/// with a notice while it was still connected.
/// </summary>
internal static class GuestExitScenarios
{
    private static readonly string[] PackKeys = { "DatasetPacks" };

    // --- S27 -----------------------------------------------------------------------------------------

    public static IEnumerator DatasetProcessing(TestRun run)
    {
        const string S = "S27";
        yield return run.Begin(S);
        yield return TestRun.Settle(3f);
        var before = Packs();
        if (run.IsHost)
        {
            yield return TestLink.Await("S27.done", TestRun.StepTimeout, new TestValue());
            yield return TestRun.Settle(3f);
            run.Check(S, "host datasets unchanged by the guest's processing attempt", Packs() == before, $"before={before} after={Packs()}");
            yield break;
        }

        var blocked = GuestDatasetProcessingBlock.Blocked;
        var mining = MiningOperationController.Instance;
        var converted = mining != null && mining.TryProcessDatasetProfile("mptest", DatasetStage.Raw, 1);
        var lab = Object.FindAnyObjectByType<AutomataDreamOsAiLabApp>(FindObjectsInactive.Include);
        var started = lab != null && lab.ProcessCollection("mptest", DatasetStage.Raw, DatasetKind.Visual, 1).MoveNext();
        var noticed = MpSession.Instance!.RecentMessages.Any(m => m.Contains(GuestDatasetProcessingBlock.Notice));
        run.Check(S, "guest dataset processing is refused locally with a notice (lab page and conversion)", !converted && !started && GuestDatasetProcessingBlock.Blocked > blocked && noticed,
            $"converted={converted} labFound={lab != null} labStarted={started} blocked+{GuestDatasetProcessingBlock.Blocked - blocked} notice={noticed}");
        yield return TestRun.Settle(3f);
        run.Check(S, "guest datasets unchanged", Packs() == before, $"before={before} after={Packs()}");
        TestLink.Publish("S27.done", "1");
    }

    private static string Packs()
    {
        var value = GameWorld.IsReady ? GameWorld.CaptureKeys(PackKeys)["DatasetPacks"] : null;
        return value == null ? "-" : JsonPatch.Hash(value);
    }

    // --- S28 -----------------------------------------------------------------------------------------

    public static IEnumerator RefusedPickupThenAnother(TestRun run)
    {
        const string S = "S28";
        yield return run.Begin(S);
        yield return TestRun.Settle(4f);
        var inventory = PlayerInventoryManager.Instance;
        if (run.IsHost)
        {
            for (var added = 0; TestProbe.FreeGpus().Count < 2 && added < 2; added++)
            {
                var gpu = FacilityBuilder.NewGpu("gpu_tier1");
                if (gpu != null)
                {
                    FacilityBuilder.LayDown(gpu, FacilityBuilder.FreeSpot());
                }
            }

            MpSession.Instance!.NotifyLocalChange(hardware: true);
            yield return TestRun.Settle(6f);
            var pair = TestProbe.FreeGpus().Take(2).ToList();
            var free = TestProbe.FreeGpus().Count;
            var held = inventory != null ? inventory.TotalGpuCount : -1;
            TestLink.Publish("S28.gpus", pair.Count == 2 ? $"{TestProbe.VectorText(pair[0].transform.position)}|{TestProbe.VectorText(pair[1].transform.position)}" : "none");
            yield return TestLink.Await("S28.held", TestRun.StepTimeout, new TestValue());
            var took = pair.Count == 2 && inventory != null && InventoryRace.TakeNearest(inventory, pair[0].transform.position);
            run.Check(S, "host took GPU X first", took, $"free={free} held={held} hostFreeSlots={(inventory != null ? inventory.FreeSlotCount : -1)}");
            yield return TestLink.Await("S28.guestDone", TestRun.StepTimeout * 2f, new TestValue());
            yield return TestRun.Settle(6f);
            var mine = $"{TestProbe.FreeGpus().Count - free}|{(inventory != null ? inventory.TotalGpuCount : -1) - held}";
            TestLink.Publish("S28.host", mine);
            var guest = new TestValue();
            yield return TestLink.Await("S28.guest", TestRun.StepTimeout, guest);
            var g = (guest.Text ?? "0|0|0|0").Split('|').Select(TestProbe.ParseInt).ToArray();
            var h = mine.Split('|').Select(TestProbe.ParseInt).ToArray();
            run.Check(S, "host: both GPUs left the floor and each exists exactly once (host has X, guest has Y)", h[0] == -2 && h[1] == 1 && g[1] == 1,
                $"host floor|inventory={mine} guest floor|inventory|rollbacks|conflicts={guest.Text}");
            SyncScenarios.CheckScene(run, S);
            yield return SyncScenarios.PublishHashes(run, S);
            yield break;
        }

        var spots = new TestValue();
        yield return TestLink.Await("S28.gpus", TestRun.StepTimeout, spots);
        var parts = (spots.Text ?? "none").Split('|');
        var x = parts.Length == 2 ? TestProbe.ParseVector(parts[0]) : null;
        var y = parts.Length == 2 ? TestProbe.ParseVector(parts[1]) : null;
        var client = MpSession.Instance!.Client!;
        var freeBefore = TestProbe.FreeGpus().Count;
        var heldBefore = inventory != null ? inventory.TotalGpuCount : -1;
        var rollbacks = client.InventoryRollbacks;
        var conflicts = client.InventoryRevertConflicts;
        var refusals = GuestCommands.PatchRefusals;
        client.HoldIncoming = true;
        TestLink.Publish("S28.held", "1");
        // The host takes X and commits it meanwhile; this guest does not read that yet.
        yield return new WaitForSecondsRealtime(4f);
        var sent = client.SentPatchCount;
        var tookX = x != null && inventory != null && InventoryRace.TakeNearest(inventory, x.Value);
        yield return TestRun.WaitUntil(() => client.SentPatchCount > sent, 10f, "X pickup sent", new TestValue());
        sent = client.SentPatchCount;
        var tookY = y != null && inventory != null && InventoryRace.TakeNearest(inventory, y.Value);
        yield return TestRun.WaitUntil(() => client.SentPatchCount > sent, 10f, "Y pickup sent", new TestValue());
        var pendingWhileHeld = client.PendingPatches;
        client.HoldIncoming = false;
        yield return TestRun.Settle(8f);
        var guestDelta = $"{TestProbe.FreeGpus().Count - freeBefore}|{(inventory != null ? inventory.TotalGpuCount : -1) - heldBefore}|{client.InventoryRollbacks - rollbacks}|{client.InventoryRevertConflicts - conflicts}";
        run.Check(S, "guest took X and then Y before the host's refusal arrived", tookX && tookY && pendingWhileHeld >= 2, $"tookX={tookX} tookY={tookY} unacknowledged={pendingWhileHeld}");
        run.Check(S, "the refused X left the guest's inventory again, Y stayed (exact undo, no resync needed)",
            client.InventoryRollbacks - rollbacks == 1 && client.InventoryRevertConflicts == conflicts && (inventory != null ? inventory.TotalGpuCount : -1) - heldBefore == 1,
            $"floor|inventory|rollbacks|conflicts={guestDelta} refusals+{GuestCommands.PatchRefusals - refusals} last='{GuestCommands.LastRefusal}'");
        run.Check(S, "guest floor matches: both GPUs gone", TestProbe.FreeGpus().Count - freeBefore == -2, $"floorDelta={TestProbe.FreeGpus().Count - freeBefore}");
        TestLink.Publish("S28.guestDone", "1");
        var host = new TestValue();
        yield return TestLink.Await("S28.host", TestRun.StepTimeout, host);
        TestLink.Publish("S28.guest", guestDelta);
        SyncScenarios.CheckScene(run, S);
        yield return SyncScenarios.CompareHashes(run, S);
    }

    // --- S29 -----------------------------------------------------------------------------------------

    public static IEnumerator PauseMenuLeave(TestRun run)
    {
        const string S = "S29";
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
            TestLink.Publish("S29.gpu", first != null ? TestProbe.VectorText(first.transform.position) : "none");
            var session = MpSession.Instance!.Host!;
            yield return TestRun.WaitUntil(() => session.JoinedCount == 0, TestRun.StepTimeout, "guest gone", new TestValue());
            var freeAtLeave = TestProbe.FreeGpus().Count - free;
            yield return TestRun.WaitUntil(() => session.JoinedCount == 1, 300f, "guest back", new TestValue());
            yield return TestRun.Settle(6f);
            var guest = new TestValue();
            yield return TestLink.Await("S29.guest", TestRun.StepTimeout, guest);
            var held = TestProbe.ParseInt(guest.Text);
            run.Check(S, "the pickup made right before Main Menu reached the host and exists exactly once", freeAtLeave == -1 && held == 1,
                $"floorDeltaAtLeave={freeAtLeave} floorDeltaNow={TestProbe.FreeGpus().Count - free} guestInventoryDelta={held}");
            yield break;
        }

        var spot = new TestValue();
        yield return TestLink.Await("S29.gpu", TestRun.StepTimeout, spot);
        var save = SaveManager.Instance!;
        var loaded = save.Load(0);
        var newGame = save.BeginNewGameSession("MP TEST");
        var refusedNotice = MpSession.Instance!.RecentMessages.Count(m => m.Contains("leave it (multiplayer overlay)"));
        run.Check(S, "Load and New Game are refused for a connected guest, with a notice", !loaded && !newGame && MpSession.IsClient && refusedNotice >= 2,
            $"loaded={loaded} newGame={newGame} role={MpSession.Instance.Role} notices={refusedNotice}");
        var inventory = PlayerInventoryManager.Instance;
        var before = inventory != null ? inventory.TotalGpuCount : -1;
        var at = TestProbe.ParseVector(spot.Text);
        var took = at != null && inventory != null && InventoryRace.TakeNearest(inventory, at.Value);
        var pause = PauseMenuController.Instance;
        pause?.ReturnToMainMenu();
        run.Check(S, "guest took the GPU and chose Main Menu in the pause menu", took && pause != null, $"spot={spot.Text} pause={pause != null}");
        var stopped = new TestValue();
        yield return TestRun.WaitUntil(() => MpSession.Instance!.Role == MpRole.Offline && MpSession.Instance.Client == null && TitleScreenController.IsTitleScreenActive, 120f, "title after Main Menu", stopped);
        run.Check(S, "the session ended when the guest left through the pause menu and the guest is at the title", stopped.Ok,
            $"role={MpSession.Instance!.Role} title={TitleScreenController.IsTitleScreenActive} lastMessage='{MpSession.Instance.RecentMessages.LastOrDefault()}'");
        yield return new WaitForSecondsRealtime(3f);
        yield return run.Join("rejoin after the pause-menu leave");
        yield return TestRun.Settle(5f);
        var after = PlayerInventoryManager.Instance != null ? PlayerInventoryManager.Instance.TotalGpuCount : -1;
        TestLink.Publish("S29.guest", TestProbe.Text(after - before));
    }
}
