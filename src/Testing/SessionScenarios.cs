using System.Collections;
using AissMultiplayer.Session;
using AIStartupSimulator.DataCenter.Bootstrap;
using AIStartupSimulator.DataCenter.Runtime.Interaction;
using AIStartupSimulator.DataCenter.Runtime.Systems;
using UnityEngine;

namespace AissMultiplayer.Testing;

/// <summary>S6-S8: leaving and rejoining, the host leaving, and refused joins.</summary>
internal static class SessionScenarios
{
    private const float RejoinTimeout = 300f;
    private const string GuestName = "Guest";

    /// <summary>S6: the guest stores an item, leaves and rejoins; the inventory survives and the host's avatar list follows.</summary>
    public static IEnumerator Rejoin(TestRun run)
    {
        const string S = "S6";
        yield return run.Begin(S);
        yield return TestRun.Settle(3f);
        if (run.IsHost)
        {
            yield return TestLink.Await("S6.leaving", TestRun.StepTimeout, new TestValue());
            yield return ExpectPlayers(run, S, 0, "avatar removed when the guest left", 30f);
            yield return ExpectPlayers(run, S, 1, "avatar re-added when the guest rejoined", RejoinTimeout);
            yield break;
        }

        var stored = PlayerInventoryManager.Instance != null && PlayerInventoryManager.Instance.TryStoreEmptyGpuCase(false);
        AutoTest.Log($"guest stored an empty GPU case in its inventory: {stored}");
        yield return TestRun.Settle(3f);
        var before = TestProbe.InventoryHash();
        TestLink.Publish("S6.leaving", before);
        yield return Leave(run, S, "test: leave and rejoin");
        yield return new WaitForSecondsRealtime(5f);
        yield return run.Join("rejoin");
        yield return TestRun.Settle(5f);
        var after = TestProbe.InventoryHash();
        run.Check(S, "inventory persisted across the rejoin", after == before && after != "-", $"before={before} after={after} storedItem={stored}");
        TestLink.Publish("S6.rejoined", after);
    }

    /// <summary>S8: a join under the host's name and one with a wrong protocol are refused with the right reason; a normal rejoin still works.</summary>
    public static IEnumerator Rejections(TestRun run)
    {
        const string S = "S8";
        yield return run.Begin(S);
        if (run.IsHost)
        {
            var host = MpSession.Instance!.Host!;
            var rejected = host.RejectedJoins;
            TestLink.Publish("S8.hostName", Plugin.Settings.Name);
            yield return TestLink.Await("S8.leaving", TestRun.StepTimeout, new TestValue());
            yield return TestRun.WaitUntil(() => host.JoinedCount == 0, 30f, "guest left", new TestValue());
            yield return ExpectPlayers(run, S, 1, "guest rejoined after the refused attempts", RejoinTimeout);
            run.Check(S, "host refused two joins", host.RejectedJoins - rejected >= 2, $"refused={host.RejectedJoins - rejected}");
            yield break;
        }

        var hostName = new TestValue();
        yield return TestLink.Await("S8.hostName", TestRun.StepTimeout, hostName);
        TestLink.Publish("S8.leaving", "1");
        yield return Leave(run, S, "test: rejections");
        var ownName = Plugin.Settings.SessionName;
        Plugin.Settings.SessionName = hostName.Text ?? "Host";
        yield return AttemptRejectedJoin(run, S, "duplicate name refused", "already in use");
        Plugin.Settings.SessionName = ownName;
        Plugin.Settings.ProtocolOverride = MpConfig.ProtocolVersion + 900;
        yield return AttemptRejectedJoin(run, S, "protocol mismatch refused", "protocol mismatch");
        Plugin.Settings.ProtocolOverride = null;
        yield return run.Join("rejoin after rejections");
        run.Check(S, "normal rejoin still works", MpSession.Instance!.Client?.IsBaselined == true, $"phase={MpSession.Instance.Client?.Phase}");
    }

    /// <summary>S7: the host returns to the main menu; the guest lands on the title screen without touching its own save slot.</summary>
    public static IEnumerator HostToMenu(TestRun run)
    {
        const string S = "S7";
        yield return run.Begin(S);
        yield return TestRun.Settle(3f);
        if (run.IsHost)
        {
            yield return TestLink.Await("S7.ready", TestRun.StepTimeout, new TestValue());
            yield return new WaitForSecondsRealtime(2f);
            PauseMenuController.Instance?.ReturnToMainMenu();
            var reached = new TestValue();
            yield return TestRun.WaitUntil(() => SaveManager.Instance != null && SaveManager.Instance.IsAtMainMenu && MpSession.Instance!.Role == MpRole.Offline, 120f, "host at main menu", reached);
            run.Check(S, "host at main menu with the session stopped", reached.Ok, $"role={MpSession.Instance!.Role}");
            var heldBefore = InventoryVault.Get(GuestName) != null;
            yield return TestRun.WaitForTitle();
            yield return TestRun.StartNewGame();
            run.Check(S, "a new game does not hand out guest inventories of the previous world", InventoryVault.Get(GuestName) == null,
                $"heldBeforeNewGame={heldBefore} heldAfter={InventoryVault.Get(GuestName) != null}");
            yield break;
        }

        var written = Patches.SavePatches.WrittenSaves;
        TestLink.Publish("S7.ready", "1");
        var back = new TestValue();
        yield return TestRun.WaitUntil(() => MpSession.Instance!.Client == null && TitleScreenController.IsTitleScreenActive, 120f, "guest back at title", back);
        run.Check(S, "guest back at the title screen when the host left", back.Ok, $"lastError={MpSession.Instance!.LastError}");
        run.Check(S, "guest was told why: the host's goodbye reason is shown", MpSession.Instance!.LastError.Contains("host left:") && MpSession.Instance.LastError.Contains("main menu"),
            $"lastError={MpSession.Instance.LastError}");
        yield return new WaitForSecondsRealtime(5f);
        // Both test instances share one Wine prefix, so the slot file also changes when the host saves; count this process's writes instead.
        var writes = Patches.SavePatches.WrittenSaves - written;
        run.Check(S, "guest wrote no save while leaving the host's world", writes == 0, $"writes={writes} blockedSoFar={Patches.SavePatches.BlockedSaves}");
    }

    private static IEnumerator AttemptRejectedJoin(TestRun run, string scenario, string what, string expectedReason)
    {
        yield return TestRun.WaitForTitle();
        MpSession.Instance!.StartClient(run.JoinAddress);
        yield return TestRun.WaitUntil(() => MpSession.Instance!.Client == null, 60f, what, new TestValue());
        var error = MpSession.Instance!.LastError;
        run.Check(scenario, what, error.Contains(expectedReason), $"lastError={error}");
        yield return new WaitForSecondsRealtime(3f);
    }

    private static IEnumerator Leave(TestRun run, string scenario, string reason)
    {
        MpSession.Instance!.Stop(reason);
        var back = new TestValue();
        yield return TestRun.WaitUntil(() => MpSession.Instance!.Client == null && TitleScreenController.IsTitleScreenActive, 120f, "title after leaving", back);
        run.Check(scenario, "guest back at the title screen after leaving", back.Ok, $"role={MpSession.Instance!.Role}");
    }

    private static IEnumerator ExpectPlayers(TestRun run, string scenario, int count, string what, float timeout)
    {
        var host = MpSession.Instance!.Host;
        var reached = new TestValue();
        yield return TestRun.WaitUntil(() => host != null && host.JoinedCount == count && TestProbe.Avatars() == count, timeout, what, reached);
        run.Check(scenario, what, reached.Ok, $"joined={host?.JoinedCount} avatars={TestProbe.Avatars()}");
    }
}
