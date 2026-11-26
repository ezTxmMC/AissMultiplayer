using System;
using System.Collections;
using AissMultiplayer.Session;
using AissMultiplayer.World;
using AIStartupSimulator.DataCenter.Bootstrap;
using UnityEngine;

namespace AissMultiplayer.Testing;

/// <summary>Drives one test instance through setup, the selected scenarios and the summary.</summary>
internal sealed class TestRun
{
    public const float StepTimeout = 90f;

    private readonly MonoBehaviour _runner;
    private readonly TestOptions _options;
    private int _passed;
    private int _failed;

    public TestRun(MonoBehaviour runner, TestOptions options)
    {
        _runner = runner;
        _options = options;
    }

    public bool IsHost => _options.Role == "host";
    public string Side => _options.Role ?? "single";
    public bool PerfOff => _options.PerfOff;
    public string JoinAddress => _options.JoinAddress;

    public IEnumerator Execute()
    {
        yield return WaitForTitle();
        if (_options.IsPerfRun)
        {
            yield return _options.Scenarios[0] == "S34" ? OfflineScenario.Run(this) : PerfScenario.Run(this);
            Finish();
            yield break;
        }

        yield return IsHost ? HostSetup() : Join("initial join");
        foreach (var scenario in _options.Scenarios)
        {
            AutoTest.Log($"BEGIN {scenario}");
            AutoTest.Scenario.Clear();
            var counters = Counters.Take();
            SyncCost.BeginScenario(scenario);
            yield return Scenario(scenario);
            AutoTest.Log($"FRAMES {scenario} {AutoTest.Scenario.Describe()}");
            CheckBudgets(scenario, counters);
            yield return CheckGuestScene(scenario);
            AutoTest.Log($"END {scenario}");
        }

        CheckSession();
        Finish();
        if (_options.ExitWhenDone)
        {
            // No Application.Quit: a clean quit makes Unity persist the forced 960x540 window as the player's
            // screen preference. The harness stops the instance after SCENARIO DONE instead.
            AutoTest.Log("exit requested: waiting for the harness to stop this instance");
        }
    }

    /// <summary>Barrier at the start of every scenario so both instances run the same step together.</summary>
    public IEnumerator Begin(string scenario)
    {
        var arrived = new TestValue();
        yield return TestLink.Barrier(scenario, StepTimeout * 2f, arrived);
        if (!arrived.Ok)
        {
            Check(scenario, "both instances reached the scenario", false, "barrier timed out");
        }
    }

    public void Check(string scenario, string what, bool ok, string details)
    {
        _passed += ok ? 1 : 0;
        _failed += ok ? 0 : 1;
        AutoTest.Log($"{(ok ? "PASS" : "FAIL")} {scenario} {what} ({details})");
    }

    public Coroutine Run(IEnumerator routine) => _runner.StartCoroutine(routine);

    /// <summary>Guest: joins from the title screen, retrying while the host is not up yet, until the baseline exists.</summary>
    public IEnumerator Join(string what)
    {
        for (var attempt = 1; attempt <= 60; attempt++)
        {
            AutoTest.Log($"{what}: attempt {attempt}");
            MpSession.Instance!.StartClient(_options.JoinAddress);
            yield return WaitUntil(() => MpSession.Instance!.Client == null || MpSession.Instance.Client.Phase == ClientPhase.Playing, 240f, what, new TestValue());
            if (MpSession.Instance!.Client?.Phase == ClientPhase.Playing)
            {
                break;
            }

            yield return new WaitForSecondsRealtime(3f);
        }

        yield return WaitUntil(() => MpSession.Instance!.Client?.IsBaselined == true, 60f, $"{what} baseline", new TestValue());
    }

    public static IEnumerator WaitUntil(Func<bool> condition, float timeoutSeconds, string what, TestValue result)
    {
        var started = Time.realtimeSinceStartup;
        while (!condition())
        {
            if (Time.realtimeSinceStartup - started > timeoutSeconds)
            {
                AutoTest.Log($"TIMEOUT waiting for {what}");
                yield break;
            }

            yield return null;
        }

        result.Text = "ok";
        AutoTest.Log($"reached: {what} after {Time.realtimeSinceStartup - started:0.0}s");
    }

    /// <summary>Waits until no restore is pending or settling and no own patch is unacknowledged (bounded).</summary>
    public static IEnumerator Settle(float seconds)
    {
        yield return new WaitForSecondsRealtime(seconds);
        yield return WaitUntil(TestProbe.Quiet, 20f, "sync quiet", new TestValue());
    }

    public static IEnumerator WaitForTitle()
    {
        yield return WaitUntil(() => TitleScreenController.IsTitleScreenActive && UnityEngine.Object.FindAnyObjectByType<TitleScreenController>() != null, 180f, "title screen", new TestValue());
        yield return new WaitForSecondsRealtime(4f);
    }

    public static IEnumerator StartNewGame()
    {
        var title = UnityEngine.Object.FindAnyObjectByType<TitleScreenController>()!;
        title.StartNewGameWithCompanyName("MP TEST LABS");
        yield return WaitUntil(() => GameWorld.IsReady && !TitleScreenController.IsTitleScreenActive, 180f, "world ready", new TestValue());
        yield return new WaitForSecondsRealtime(3f);
        Facility.FacilityBuilder.RememberAnchor();
    }

    private static IEnumerator HostSetup()
    {
        yield return StartNewGame();
        AutoTest.Log($"host start ok={MpSession.Instance!.StartHost()}");
        yield return WaitUntil(() => MpSession.Instance!.Host?.JoinedCount > 0, 300f, "guest joined", new TestValue());
    }

    private IEnumerator Scenario(string name) => name switch
    {
        "S1" => SyncScenarios.Consistency(this),
        "S2" => SyncScenarios.Money(this),
        "S3" => SyncScenarios.Deliveries(this),
        "S4" => SyncScenarios.Idle(this),
        "S5" => SyncScenarios.CarryWhileHostEdits(this),
        "S6" => SessionScenarios.Rejoin(this),
        "S7" => SessionScenarios.HostToMenu(this),
        "S8" => SessionScenarios.Rejections(this),
        "S10" => Simulation.DayCycleScenario.Day(this),
        "S11" => Facility.HardwareScenarios.Facility(this),
        "S12" => Facility.HardwareScenarios.SameCase(this),
        "S13" => Simulation.EconomyScenarios.PlanEditWhileRunning(this),
        "S14" => Simulation.LabScenario.Training(this),
        "S15" => Simulation.EconomyScenarios.SimultaneousPurchases(this),
        "S16" => Facility.InventoryRace.SameGpu(this),
        "S17" => Simulation.MarketScenario.GuestTrades(this),
        "S18" => Facility.ScaleScenario.Run(this),
        "S19" => Simulation.AuthorityScenarios.ManualJobWork(this),
        "S20" => Simulation.AuthorityScenarios.SamePurchase(this),
        "S21" => Simulation.AuthorityScenarios.RewardClaim(this),
        "S22" => Simulation.AuthorityScenarios.RewardDelivered(this),
        "S23" => Simulation.AuthorityScenarios.QuitAfterPickup(this),
        "S24" => Simulation.AuthorityScenarios.DepartedCommands(this),
        "S25" => Simulation.AuthorityScenarios.PopulatedIdle(this),
        "S26" => Simulation.AuthorityScenarios.HostSweep(this),
        "S27" => Simulation.GuestExitScenarios.DatasetProcessing(this),
        "S28" => Simulation.GuestExitScenarios.RefusedPickupThenAnother(this),
        "S29" => Simulation.GuestExitScenarios.PauseMenuLeave(this),
        "S30" => Round4Scenarios.AdjacentCommits(this),
        "S31" => Round4Scenarios.LeaveBeforeCallback(this),
        "S32" => Round4Scenarios.GuestMinigameAndMining(this),
        "S33" => Round4Scenarios.DriftedScene(this),
        "S35" => Round5Scenarios.SameFieldRace(this),
        "S36" => Round5Scenarios.HostLosesMixedPickup(this),
        _ => Unknown(name),
    };

    /// <summary>
    /// Scenarios that are not "normal play with single edits" report their worst sync frame without a budget: a
    /// facility built in bulk (S11, S18), rejoins (their join frames are excluded anyway, but the world reloads around
    /// them), the host leaving (S7). Every other scenario must keep each frame's sync work within 50 ms on both sides.
    /// </summary>
    private static readonly System.Collections.Generic.HashSet<string> Unbudgeted = new(StringComparer.Ordinal) { "S6", "S7", "S11", "S18", "S23", "S24", "S29", "S31" };

    /// <summary>Counters a scenario must not raise (each would be a stall or a reset nobody asked for).</summary>
    private readonly struct Counters
    {
        public int Monolithic { get; init; }
        public int FullEconomy { get; init; }
        public int ThermalResets { get; init; }
        public int Lossy { get; init; }

        public static Counters Take() => new()
        {
            Monolithic = MpSession.Instance?.Replica.MonolithicHardwareRestores ?? 0,
            FullEconomy = GameWorld.FullEconomyRestores,
            ThermalResets = TestCounters.ThermalResets,
            Lossy = MpSession.Instance?.Replica.LossyAdoptions ?? 0,
        };
    }

    private void CheckBudgets(string scenario, Counters before)
    {
        var replica = MpSession.Instance!.Replica;
        var worst = SyncCost.ScenarioMaxMs;
        AutoTest.Log($"SYNCFRAME {scenario} side={Side} worstMs={worst:0.0} over50={SyncCost.ScenarioOverBudget} joinMaxMs={SyncCost.JoinMaxMs:0.0} wholeFrameWorstMs={AutoTest.Scenario.WorstMs:0.0} " +
            $"jobs={replica.HardwareJobs} jobWorstFrameMs={replica.MaxJobFrameMs:0.0} jobSlowestCommitS={replica.MaxJobCommitSeconds:0.00} slicedFull={replica.SlicedFullHardwareRestores} repairs={replica.HardwareRepairs} at=[{SyncCost.ScenarioWorst}]");
        if (!Unbudgeted.Contains(scenario))
        {
            Check(scenario, $"{Side}: no frame of sync work over {SyncCost.BudgetMs:0} ms (join frames excluded)", worst <= SyncCost.BudgetMs, $"worst={worst:0.0} ms over50={SyncCost.ScenarioOverBudget} at {SyncCost.ScenarioWorst}");
        }

        var now = Counters.Take();
        if (!Unbudgeted.Contains(scenario) || now.Monolithic != before.Monolithic)
        {
            Check(scenario, $"{Side}: no monolithic full hardware restore after join", now.Monolithic == before.Monolithic, $"+{now.Monolithic - before.Monolithic}");
        }

        if (!IsHost)
        {
            Check(scenario, "guest: no restored field left different from the host (lossy round trip)", now.Lossy == before.Lossy,
                $"+{now.Lossy - before.Lossy} last={MpSession.Instance?.Replica.LastLossyAdoption}");
        }

        if (now.FullEconomy != before.FullEconomy || now.ThermalResets != before.ThermalResets)
        {
            Check(scenario, $"{Side}: no full economy restore (temperature, mining, grid reset) after join", false,
                $"fullEconomy+{now.FullEconomy - before.FullEconomy} thermalResets+{now.ThermalResets - before.ThermalResets}");
        }
    }

    /// <summary>
    /// Guest, after every scenario it is still connected in: its live scene, captured now, equals the host's world as it
    /// received it (keys still pending or settling excluded). A few attempts, since the host keeps changing the world.
    /// </summary>
    private IEnumerator CheckGuestScene(string scenario)
    {
        if (IsHost || MpSession.Instance?.Client?.Phase != ClientPhase.Playing || !GameWorld.IsReady)
        {
            yield break;
        }

        var divergent = new System.Collections.Generic.List<string>();
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            yield return WaitUntil(TestProbe.Quiet, 20f, "sync quiet", new TestValue());
            if (MpSession.Instance?.Client?.Phase != ClientPhase.Playing || !GameWorld.IsReady)
            {
                yield break;
            }

            divergent = TestProbe.SceneDivergence();
            if (divergent.Count == 0)
            {
                break;
            }

            yield return new WaitForSecondsRealtime(2f);
        }

        Check(scenario, "guest scene (live capture) matches the host's world as received", divergent.Count == 0,
            divergent.Count == 0 ? "all shared keys equal" : string.Join(" | ", divergent));
    }

    /// <summary>The whole session: worst sync frame on this side and the restores that must never run after join.</summary>
    private void CheckSession()
    {
        var replica = MpSession.Instance?.Replica;
        AutoTest.Log($"SYNCFRAME session side={Side} worstMs={SyncCost.SessionMaxMs:0.0} over50={SyncCost.SessionOverBudget} joinMaxMs={SyncCost.JoinMaxMs:0.0} " +
            $"monolithic={replica?.MonolithicHardwareRestores ?? -1} slicedFull={replica?.SlicedFullHardwareRestores ?? -1} repairs={replica?.HardwareRepairs ?? -1} jobs={replica?.HardwareJobs ?? -1} " +
            $"fullEconomy={GameWorld.FullEconomyRestores} economySlices={GameWorld.EconomySliceRestores} gridApplies={GameWorld.GridApplies} fingerprintHits={GameWorld.FingerprintHits} at=[{SyncCost.SessionWorst}]");
        Check("session", $"{Side}: no monolithic full hardware restore after join", (replica?.MonolithicHardwareRestores ?? 0) == 0, $"{replica?.MonolithicHardwareRestores}");
        Check("session", $"{Side}: no full economy restore after join", GameWorld.FullEconomyRestores == 0, $"{GameWorld.FullEconomyRestores}");
        if (!IsHost)
        {
            Check("session", "guest: no lossy round trip left a field different from the host", (replica?.LossyAdoptions ?? 0) == 0, $"{replica?.LossyAdoptions} last={replica?.LastLossyAdoption}");
        }
    }

    private IEnumerator Unknown(string name)
    {
        Check(name, "scenario exists", false, "unknown scenario name; use S1..S36 or ALL (S9, S34 run alone)");
        yield break;
    }

    private void Finish()
    {
        AutoTest.Log($"FRAMES connected {AutoTest.Connected.Describe()}");
        AutoTest.Log($"SUMMARY role={Side} pass={_passed} fail={_failed}");
        AutoTest.Log("SCENARIO DONE");
    }
}
