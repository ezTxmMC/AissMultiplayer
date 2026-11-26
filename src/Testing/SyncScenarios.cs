using System;
using System.Collections;
using System.Linq;
using AissMultiplayer.Session;
using AIStartupSimulator.DataCenter.Interaction;
using UnityEngine;

namespace AissMultiplayer.Testing;

/// <summary>
/// S1-S5: world consistency, money, deliveries, idle stability and a deferred restore. Both
/// instances run the same method; the guest compares its own observations with the host's
/// published values and logs the verdicts, the host checks what it can see itself.
/// </summary>
internal static class SyncScenarios
{
    private const int HashAttempts = 5;
    private const double MoneyTolerance = 1.0;
    private const float IdleSeconds = 60f;
    private const float DropSideMeters = 2f;
    private const int IdleVersionBudget = 12;
    private const float IdleCaptureBudgetMs = 8f;

    /// <summary>S1: after settling, the host's world and the guest's mirror hash the same at the same version; both see one avatar.</summary>
    public static IEnumerator Consistency(TestRun run)
    {
        const string S = "S1";
        yield return run.Begin(S);
        yield return TestRun.Settle(10f);
        run.Check(S, $"{run.Side} sees the other player's avatar", TestProbe.Avatars() == 1, $"avatars={TestProbe.Avatars()}");
        yield return run.IsHost ? PublishHashes(run, S) : CompareHashes(run, S);
        CheckScene(run, S);
    }

    /// <summary>S2: host spends 123, guest spends 77; both wallets end equal and 200 lower.</summary>
    public static IEnumerator Money(TestRun run)
    {
        const string S = "S2";
        yield return run.Begin(S);
        yield return TestRun.Settle(3f);
        if (run.IsHost)
        {
            var start = TestProbe.Wallet();
            TestLink.Publish("S2.start", TestProbe.Num(start));
            TestProbe.Spend(123f, "host");
            TestLink.Publish("S2.hostSpent", "1");
            yield return TestLink.Await("S2.guestSpent", TestRun.StepTimeout, new TestValue());
            yield return TestRun.Settle(10f);
            var final = TestProbe.Wallet();
            TestLink.Publish("S2.hostFinal", TestProbe.Num(final));
            run.Check(S, "host wallet includes both purchases", Math.Abs(final - (start - 200.0)) < MoneyTolerance, $"start={start:0.00} final={final:0.00}");
            yield return HostEconomyChange(run, start - 200.0);
            yield break;
        }

        var hostStart = new TestValue();
        yield return TestLink.Await("S2.start", TestRun.StepTimeout, hostStart);
        yield return TestLink.Await("S2.hostSpent", TestRun.StepTimeout, new TestValue());
        yield return TestRun.Settle(4f);
        TestProbe.Spend(77f, "guest");
        TestLink.Publish("S2.guestSpent", "1");
        yield return TestRun.Settle(10f);
        var hostFinal = new TestValue();
        yield return TestLink.Await("S2.hostFinal", TestRun.StepTimeout, hostFinal);
        var mine = TestProbe.Wallet();
        var host = TestProbe.ParseNum(hostFinal.Text);
        var expected = TestProbe.ParseNum(hostStart.Text) - 200.0;
        run.Check(S, "wallet equal on both sides", Math.Abs(host - mine) < 0.01, $"host={host:0.00} guest={mine:0.00}");
        run.Check(S, "guest wallet includes both purchases", Math.Abs(mine - expected) < MoneyTolerance, $"expected={expected:0.00} guest={mine:0.00}");
        yield return GuestAfterEconomyRestore(run, expected);
    }

    /// <summary>
    /// S2 second half: a host change of another economy field (IP) re-runs the guest's economy restore,
    /// which reads the wallet from the save object; the guest's purchase must not be rolled back.
    /// </summary>
    private static IEnumerator HostEconomyChange(TestRun run, double expected)
    {
        const string S = "S2";
        yield return TestLink.Await("S2.ipReady", TestRun.StepTimeout, new TestValue());
        TestProbe.AddIntelligencePoints(5f, "host");
        TestLink.Publish("S2.ipAdded", TestProbe.Num(TestProbe.IntelligencePoints()));
        yield return TestRun.Settle(14f);
        var wallet = TestProbe.Wallet();
        TestLink.Publish("S2.afterIp", $"{TestProbe.Num(wallet)}|{TestProbe.Num(TestProbe.IntelligencePoints())}");
        yield return TestLink.Await("S2.guestAfterIp", TestRun.StepTimeout * 2f, new TestValue());
        run.Check(S, "host wallet unchanged by the IP update", Math.Abs(TestProbe.Wallet() - expected) < MoneyTolerance, $"expected={expected:0.00} host={TestProbe.Wallet():0.00}");
    }

    private static IEnumerator GuestAfterEconomyRestore(TestRun run, double expected)
    {
        const string S = "S2";
        var restores = TestProbe.Restores();
        TestLink.Publish("S2.ipReady", "1");
        var hostIp = new TestValue();
        yield return TestLink.Await("S2.ipAdded", TestRun.StepTimeout, hostIp);
        var after = new TestValue();
        yield return TestLink.Await("S2.afterIp", TestRun.StepTimeout, after);
        yield return TestRun.WaitUntil(() => Math.Abs(TestProbe.IntelligencePoints() - TestProbe.ParseNum(hostIp.Text)) < 0.01, 20f, "guest IP caught up", new TestValue());
        // The guest's fallback flush (5 s) would send a rolled-back wallet as an edit; give it time to.
        yield return TestRun.Settle(12f);
        var parts = (after.Text ?? "nan|nan").Split('|');
        var hostWallet = TestProbe.ParseNum(parts[0]);
        var mine = TestProbe.Wallet();
        run.Check(S, "guest IP follows the host", Math.Abs(TestProbe.IntelligencePoints() - TestProbe.ParseNum(parts[1])) < 0.01,
            $"host={parts[1]} guest={TestProbe.IntelligencePoints():0.00} restores={TestProbe.Restores() - restores}");
        run.Check(S, "wallets still equal after the economy restore", Math.Abs(hostWallet - mine) < 0.01 && Math.Abs(mine - expected) < MoneyTolerance,
            $"host={hostWallet:0.00} guest={mine:0.00} expected={expected:0.00}");
        TestLink.Publish("S2.guestAfterIp", "1");
    }

    /// <summary>S3: one delivery on each side; every box appears exactly once on both sides and in the shared document.</summary>
    public static IEnumerator Deliveries(TestRun run)
    {
        const string S = "S3";
        yield return run.Begin(S);
        yield return TestRun.Settle(3f);
        if (run.IsHost)
        {
            var before = TestProbe.SceneBoxes();
            TestLink.Publish("S3.hostBefore", TestProbe.Text(before));
            var hostDelivered = TestProbe.Deliver(0, "host");
            TestLink.Publish("S3.hostDelivered", TestProbe.Text(hostDelivered));
            var guestDelivered = new TestValue();
            yield return TestLink.Await("S3.guestDelivered", TestRun.StepTimeout, guestDelivered);
            yield return TestRun.Settle(12f);
            var scene = TestProbe.SceneBoxes();
            var document = TestProbe.DocumentBoxes();
            TestLink.Publish("S3.hostFinal", $"{scene}|{document}");
            var expected = before + hostDelivered + TestProbe.ParseInt(guestDelivered.Text);
            run.Check(S, "host has its own and the guest's boxes", scene == expected, $"before={before} expected={expected} scene={scene}");
            run.Check(S, "host document matches its scene", document == scene, $"document={document} scene={scene}");
            yield return PublishHashes(run, S);
            CheckScene(run, S);
            yield break;
        }

        var hostBefore = new TestValue();
        var hostCount = new TestValue();
        yield return TestLink.Await("S3.hostBefore", TestRun.StepTimeout, hostBefore);
        yield return TestLink.Await("S3.hostDelivered", TestRun.StepTimeout, hostCount);
        yield return TestRun.Settle(6f);
        var baseline = TestProbe.ParseInt(hostBefore.Text);
        var afterHost = TestProbe.SceneBoxes();
        var hostDeliveredCount = TestProbe.ParseInt(hostCount.Text);
        run.Check(S, "host delivery reached the guest", afterHost == baseline + hostDeliveredCount, $"hostBefore={baseline} hostDelivered={hostDeliveredCount} guestScene={afterHost}");
        var mineDelivered = TestProbe.Deliver(1, "guest");
        TestLink.Publish("S3.guestDelivered", TestProbe.Text(mineDelivered));
        yield return TestRun.Settle(12f);
        var hostFinal = new TestValue();
        yield return TestLink.Await("S3.hostFinal", TestRun.StepTimeout, hostFinal);
        var parts = (hostFinal.Text ?? "-1|-1").Split('|');
        var mineScene = TestProbe.SceneBoxes();
        var expectedTotal = baseline + hostDeliveredCount + mineDelivered;
        run.Check(S, "box count equal on both sides", mineScene == TestProbe.ParseInt(parts[0]), $"host={parts[0]} guest={mineScene}");
        run.Check(S, "no duplicated or lost boxes", mineScene == expectedTotal, $"expected={expectedTotal} guest={mineScene}");
        run.Check(S, "shared documents agree", TestProbe.DocumentBoxes() == TestProbe.ParseInt(parts[1]), $"host={parts[1]} guest={TestProbe.DocumentBoxes()}");
        yield return CompareHashes(run, S);
        CheckScene(run, S);
    }

    /// <summary>S4: a minute with nobody acting causes no restores and only simulation-driven version changes.</summary>
    public static IEnumerator Idle(TestRun run)
    {
        const string S = "S4";
        yield return run.Begin(S);
        yield return TestRun.Settle(10f);
        var restores = TestProbe.Restores();
        var hardware = TestProbe.HardwareRestores();
        var version = TestProbe.Version();
        var captures = MpSession.Instance!.Replica.CaptureCount;
        MpSession.Instance.Replica.ResetMaxCapture();
        yield return new WaitForSecondsRealtime(IdleSeconds);
        var maxCaptureMs = MpSession.Instance!.Replica.MaxCaptureMs;
        var restoreDelta = TestProbe.Restores() - restores;
        var hardwareDelta = TestProbe.HardwareRestores() - hardware;
        var versionDelta = TestProbe.Version() - version;
        var captureDelta = MpSession.Instance!.Replica.CaptureCount - captures;
        TestLink.Publish($"S4.{run.Side}", $"{restoreDelta}|{hardwareDelta}|{versionDelta}|{captureDelta}");
        var details = $"restores={restoreDelta} hardware={hardwareDelta} versions={versionDelta} captures={captureDelta} maxCaptureMs={maxCaptureMs:0.0} in {IdleSeconds:0}s";
        run.Check(S, $"{run.Side} no remote restores while idle", restoreDelta == 0, details);
        run.Check(S, $"{run.Side} no hardware restores while idle", hardwareDelta == 0, details);
        run.Check(S, $"{run.Side} version churn within simulation budget", versionDelta <= IdleVersionBudget, details);
        run.Check(S, $"{run.Side} no frame over 100 ms while idle", AutoTest.Scenario.WorstMs < 100f, AutoTest.Scenario.Describe());
        run.Check(S, $"{run.Side} no idle capture over {IdleCaptureBudgetMs:0} ms", maxCaptureMs <= IdleCaptureBudgetMs, details);
    }

    /// <summary>S5: the guest carries a box while the host delivers; the restore waits, then nothing is lost or duplicated.</summary>
    public static IEnumerator CarryWhileHostEdits(TestRun run)
    {
        const string S = "S5";
        yield return run.Begin(S);
        yield return TestRun.Settle(3f);
        yield return run.IsHost ? HostEditsDuringCarry(run) : GuestCarries(run);
    }

    private static IEnumerator HostEditsDuringCarry(TestRun run)
    {
        const string S = "S5";
        if (TestProbe.SceneBoxes() == 0)
        {
            TestProbe.Deliver(0, "host");
            yield return TestRun.Settle(8f);
        }

        TestLink.Publish("S5.ready", TestProbe.Text(TestProbe.SceneBoxes()));
        yield return TestLink.Await("S5.carrying", TestRun.StepTimeout, new TestValue());
        var before = TestProbe.SceneBoxes();
        var hostRestores = TestProbe.HardwareRestores();
        var rejections = TestProbe.HostRejections();
        var delivered = TestProbe.Deliver(2, "host");
        TestLink.Publish("S5.hostChanged", TestProbe.Text(before + delivered));
        var drop = new TestValue();
        yield return TestLink.Await("S5.dropped", TestRun.StepTimeout, drop);
        yield return TestRun.Settle(12f);
        var scene = TestProbe.SceneBoxes();
        TestLink.Publish("S5.hostFinal", $"{scene}|{TestProbe.DocumentBoxes()}");
        run.Check(S, "host keeps every box", scene == before + delivered, $"expected={before + delivered} scene={scene}");
        var dropAt = TestProbe.ParseVector(drop.Text);
        var nearest = TestProbe.NearestBoxDistance(dropAt);
        run.Check(S, "the carried box rests where the guest dropped it on the host", dropAt != null && nearest < 0.3f, $"drop={drop.Text} nearestHostBox={nearest:0.000}m");
        run.Check(S, "no guest edit was refused or conflicted", TestProbe.HostRejections() == rejections, $"rejections={TestProbe.HostRejections() - rejections}");
        yield return PublishHashes(run, S);
        CheckScene(run, S);
        run.Check(S, "host ran at most one hardware restore for the drop", TestProbe.HardwareRestores() - hostRestores <= 1, $"hardwareRestores={TestProbe.HardwareRestores() - hostRestores}");
    }

    private static IEnumerator GuestCarries(TestRun run)
    {
        const string S = "S5";
        yield return TestLink.Await("S5.ready", TestRun.StepTimeout, new TestValue());
        yield return TestRun.Settle(4f);
        var carry = GameObject.FindWithTag("Player")?.GetComponentInChildren<PlayerBoxCarryState>(true);
        var picked = carry != null && UnityEngine.Object.FindObjectsByType<ShippingBoxController>(FindObjectsInactive.Exclude).Any(box => carry.TryPickUp(box));
        run.Check(S, "guest picked up a box", picked, $"carryState={(carry != null)}");
        TestLink.Publish("S5.carrying", picked ? "1" : "0");
        var restores = TestProbe.Restores();
        var hardwareRestores = TestProbe.HardwareRestores();
        var expected = new TestValue();
        yield return TestLink.Await("S5.hostChanged", TestRun.StepTimeout, expected);
        yield return new WaitForSecondsRealtime(6f);
        var replica = MpSession.Instance!.Replica;
        run.Check(S, "remote hardware change deferred while carrying", !picked || (replica.HasPendingTarget && TestProbe.Restores() == restores),
            $"pending={replica.HasPendingTarget} restoresDuringCarry={TestProbe.Restores() - restores}");
        var carried = carry != null ? carry.CarriedBox : null;
        carry?.DropBox();
        StepAside(carried);
        // The deferred restore that follows the drop may replace the box object (remove + respawn at the same
        // pose), so the drop point is remembered while the original object still exists.
        Vector3? restedAt = null;
        yield return TestRun.WaitUntil(() =>
        {
            restedAt = carried != null ? carried.transform.position : restedAt;
            return !Hardware.BoxMotion.AnyMoving();
        }, 10f, "dropped box at rest", new TestValue());
        yield return new WaitForSecondsRealtime(0.5f);
        restedAt = carried != null ? carried.transform.position : restedAt;
        TestLink.Publish("S5.dropped", restedAt != null ? TestProbe.VectorText(restedAt.Value) : "none");
        yield return TestRun.Settle(12f);
        var hostFinal = new TestValue();
        yield return TestLink.Await("S5.hostFinal", TestRun.StepTimeout, hostFinal);
        var parts = (hostFinal.Text ?? "-1|-1").Split('|');
        var mine = TestProbe.SceneBoxes();
        run.Check(S, "box counts equal after the deferred restore", mine == TestProbe.ParseInt(parts[0]) && mine == TestProbe.ParseInt(expected.Text),
            $"host={parts[0]} guest={mine} expected={expected.Text}");
        run.Check(S, "shared documents agree", TestProbe.DocumentBoxes() == TestProbe.ParseInt(parts[1]), $"host={parts[1]} guest={TestProbe.DocumentBoxes()}");
        yield return CompareHashes(run, S);
        CheckScene(run, S);
        run.Check(S, "guest ran at most one hardware restore (the host's delivery)", TestProbe.HardwareRestores() - hardwareRestores <= 1,
            $"hardwareRestores={TestProbe.HardwareRestores() - hardwareRestores}");
    }

    /// <summary>
    /// Both players stand at the spawn, which is also where the host's deliveries land; the guest lets the
    /// box fall a step away from every other box (the delivery spot) so the check measures the sync, not a
    /// pile-up with the new delivery.
    /// </summary>
    internal static void StepAside(ShippingBoxController? box)
    {
        var player = GameObject.FindWithTag("Player");
        if (box == null || player == null)
        {
            return;
        }

        var others = UnityEngine.Object.FindObjectsByType<ShippingBoxController>(FindObjectsInactive.Exclude).Where(b => b != box).Select(b => b.transform.position).ToList();
        var sides = new[] { player.transform.right, -player.transform.right, -player.transform.forward, player.transform.forward };
        var position = sides.Select(side => box.transform.position + (side * DropSideMeters))
            .OrderByDescending(p => others.Count == 0 ? 0f : others.Min(o => Vector3.Distance(o, p)))
            .First();
        box.transform.position = position;
        if (box.TryGetComponent<Rigidbody>(out var body))
        {
            body.position = position;
        }
    }

    /// <summary>The scene itself, not only the document, shows the shared world (positions within tolerance).</summary>
    internal static void CheckScene(TestRun run, string scenario)
    {
        // The host's scene runs ahead of the world by up to one simulation commit while the clock runs (income).
        MpSession.Instance?.Host?.CommitSimulationNow();
        var divergent = TestProbe.SceneDivergence();
        run.Check(scenario, $"{run.Side} scene matches the shared world", divergent.Count == 0, divergent.Count == 0 ? "all shared keys equal" : string.Join(" | ", divergent));
    }

    internal static IEnumerator PublishHashes(TestRun run, string scenario)
    {
        for (var attempt = 1; attempt <= HashAttempts; attempt++)
        {
            var host = MpSession.Instance!.Host!;
            host.FlushSoftUpdates();
            TestLink.Publish($"{scenario}.hash.{attempt}", $"{host.Version}|{host.WorldHash()}");
            var verdict = new TestValue();
            yield return TestLink.Await($"{scenario}.verdict.{attempt}", TestRun.StepTimeout, verdict);
            AutoTest.Log($"{scenario} guest verdict {attempt}: {verdict.Text ?? "none"}");
            if (verdict.Text == null)
            {
                run.Check(scenario, "guest delivered a hash verdict", false, $"no verdict for attempt {attempt}");
                yield break;
            }

            if (verdict.Text == "match")
            {
                yield break;
            }

            yield return new WaitForSecondsRealtime(3f);
        }
    }

    internal static IEnumerator CompareHashes(TestRun run, string scenario)
    {
        for (var attempt = 1; attempt <= HashAttempts; attempt++)
        {
            var published = new TestValue();
            yield return TestLink.Await($"{scenario}.hash.{attempt}", TestRun.StepTimeout, published);
            if (!published.Ok)
            {
                run.Check(scenario, "shared-world hash equal after settle", false, $"the host published no hash for attempt {attempt}");
                yield break;
            }

            var parts = (published.Text ?? "-1|-").Split('|');
            var version = long.TryParse(parts[0], out var v) ? v : -1;
            var client = MpSession.Instance!.Client;
            yield return TestRun.WaitUntil(() => client != null && client.Version >= version && TestProbe.Quiet(), 15f, "guest caught up", new TestValue());
            var mine = client?.SyncedHash() ?? "-";
            var match = client != null && client.Version == version && mine == parts[1];
            TestLink.Publish($"{scenario}.verdict.{attempt}", match ? "match" : "mismatch");
            if (match || attempt == HashAttempts)
            {
                run.Check(scenario, "shared-world hash equal after settle", match, $"host=v{version}:{parts[1]} guest=v{client?.Version}:{mine} attempt={attempt}");
                yield break;
            }
        }
    }
}
