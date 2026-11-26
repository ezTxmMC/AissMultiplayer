using System;
using System.Collections;
using AissMultiplayer.Session;
using AissMultiplayer.World;
using AIStartupSimulator.DataCenter.Interaction;
using AIStartupSimulator.DataCenter.World;
using UnityEngine;

namespace AissMultiplayer.Testing.Simulation;

/// <summary>
/// S10: a full working day with a guest connected. The shop opens (the host's clock runs), a minute
/// at normal speed checks idle churn and exact money, a guest purchase lands in the host's day totals,
/// the clock fast-forwards to the day end, the host sleeps into the settlement and confirms the next
/// day; then a second day runs. Every window reports frame times and the sync path's CPU cost.
/// </summary>
internal static class DayCycleScenario
{
    private const string S = "S10";
    private const float NormalSeconds = 20f;
    private const float SecondDaySeconds = 15f;
    private const float GuestPurchase = 50f;
    private const int RestoreBudgetPerFiveSeconds = 1;

    public static IEnumerator Day(TestRun run)
    {
        yield return run.Begin(S);
        yield return TestRun.Settle(3f);
        yield return run.IsHost ? Host(run) : Guest(run);
    }

    private static IEnumerator Host(TestRun run)
    {
        var host = MpSession.Instance!.Host!;
        var loop = GameLoopManager.Instance;
        var clock = GameTimeManager.Instance;
        run.Check(S, "shop opens and the host clock runs", SimSupport.EnsureShopOpen() || OperatingSystemRuntime.IsServiceOnline, $"online={OperatingSystemRuntime.IsServiceOnline}");
        SimSupport.SetSpeed(60f);
        var restores = TestProbe.Restores();
        TestLink.Publish("S10.open", "1");
        yield return Window("day 1 at 1x", NormalSeconds);
        run.Check(S, "host ran no restore while nobody acted", TestProbe.Restores() == restores, $"restores+{TestProbe.Restores() - restores} clockPaused={clock?.IsClockPaused}");
        yield return SimSupport.PublishState(run, S, "S10.day1");

        var revenue = SimSupport.Field(host.World, "DailyRevenueAccumulated");
        AutoTest.Log($"{S} INFO day 1 revenue so far {revenue:0.00} (S13/S14 opened the shop and earned before this day)");
        run.Check(S, "the tested day has income", revenue > 0.0, $"DailyRevenueAccumulated={revenue:0.00}");
        var hardwareBefore = SimSupport.Field(host.World, "DailyHardwareExpenses");
        TestLink.Publish("S10.buy", "1");
        yield return TestLink.Await("S10.bought", TestRun.StepTimeout, new TestValue());
        yield return TestRun.WaitUntil(() => SimSupport.Field(host.World, "DailyHardwareExpenses") >= hardwareBefore + GuestPurchase - 0.01, 15f, "guest purchase in the host's day", new TestValue());
        var hardwareAfter = SimSupport.Field(host.World, "DailyHardwareExpenses");
        run.Check(S, "a guest purchase counts in the host's daily hardware expenses", Math.Abs(hardwareAfter - hardwareBefore - GuestPurchase) < 0.01, $"before={hardwareBefore:0.00} after={hardwareAfter:0.00}");
        yield return SimSupport.PublishState(run, S, "S10.bought");

        SimSupport.SetSpeed(3600f);
        var fastForward = Measure();
        yield return TestRun.WaitUntil(() => loop != null && loop.dayEndReached, 90f, "host day end", new TestValue());
        // Back to normal speed at once: at 3600x the clock reaches midnight in three seconds and the game
        // sends the player to bed itself, which would start the settlement before the test sleeps.
        SimSupport.SetSpeed(60f);
        Report("fast-forward to day end", fastForward);
        run.Check(S, "the day ended and the shop closed", loop != null && loop.dayEndReached && !OperatingSystemRuntime.IsServiceOnline, $"hour={clock?.CurrentHour:0.00} online={OperatingSystemRuntime.IsServiceOnline}");
        TestLink.Publish("S10.dayEnd", $"{clock?.CurrentDay}|{TestProbe.Num(clock?.CurrentHour ?? -1f)}");
        yield return TestLink.Await("S10.guestDayEnd", TestRun.StepTimeout, new TestValue());

        var day = clock?.CurrentDay ?? 0;
        var settlement = Measure();
        var ended = false;
        if (loop != null)
        {
            loop.OnDayEnded += () => ended = true;
            loop.Sleep();
        }

        yield return TestRun.WaitUntil(() => loop != null && loop.settlementController != null, 90f, "host settlement", new TestValue());
        Report("sleep and settlement (includes the host's save)", settlement);
        var mining = MiningOperationController.Instance;
        run.Check(S, "settlement open with a pending settlement", ended && mining != null && mining.HasPendingDailySettlement, $"dayEnded={ended} pending={mining?.HasPendingDailySettlement}");
        yield return SimSupport.PublishState(run, S, "S10.settled");

        var started = false;
        loop!.OnDayStarted += () => started = true;
        loop.settlementController!.OnNextDayClicked();
        yield return TestRun.WaitUntil(() => started && loop.settlementController == null, 30f, "next day", new TestValue());
        run.Check(S, "next day started with fresh counters, shop closed, clock waiting", started && mining != null && mining.DailyHardwareExpenses == 0f && mining.DailyRevenueAccumulated == 0f
            && !mining.HasPendingDailySettlement && clock != null && clock.CurrentDay == day + 1 && !OperatingSystemRuntime.IsServiceOnline && clock.IsClockPaused,
            $"day={clock?.CurrentDay} expected={day + 1} daily={TestProbe.Daily()} online={OperatingSystemRuntime.IsServiceOnline} paused={clock?.IsClockPaused}");
        TestLink.Publish("S10.nextDay", $"{clock?.CurrentDay}");
        yield return SimSupport.PublishState(run, S, "S10.morning");

        SimSupport.EnsureShopOpen();
        SimSupport.SetSpeed(60f);
        restores = TestProbe.Restores();
        TestLink.Publish("S10.day2", "1");
        yield return Window("day 2 at 1x", SecondDaySeconds);
        run.Check(S, "host ran no restore on day 2 while nobody acted", TestProbe.Restores() == restores, $"restores+{TestProbe.Restores() - restores}");
        yield return SimSupport.PublishState(run, S, "S10.day2");
        SyncScenarios.CheckScene(run, S);
        yield return SyncScenarios.PublishHashes(run, S);
    }

    private static IEnumerator Guest(TestRun run)
    {
        var client = MpSession.Instance!.Client!;
        var replica = MpSession.Instance.Replica;
        yield return TestLink.Await("S10.open", TestRun.StepTimeout, new TestValue());
        var (sent, restores, hardware) = (client.SentPatchCount, replica.RestoreCount, replica.HardwareRestoreCount);
        yield return Window("day 1 at 1x", NormalSeconds);
        CheckIdle(run, "day 1", sent, restores, hardware, NormalSeconds);
        yield return SimSupport.CompareState(run, S, "S10.day1");

        yield return TestLink.Await("S10.buy", TestRun.StepTimeout, new TestValue());
        var mining = MiningOperationController.Instance;
        var paid = mining != null && mining.SpendMoney(GuestPurchase);
        mining?.RecordHardwarePurchase(GuestPurchase);
        run.Check(S, "guest bought hardware", paid, $"wallet={TestProbe.Wallet():0.00}");
        TestLink.Publish("S10.bought", "1");
        yield return SimSupport.CompareState(run, S, "S10.bought");

        // The guest measures the same phases as the host, so its sync cost while the host fast-forwards and
        // settles is reported too (phaseSyncMs on both sides).
        var fastForward = Measure();
        var dayEnd = new TestValue();
        yield return TestLink.Await("S10.dayEnd", TestRun.StepTimeout * 2f, dayEnd);
        Report("guest: fast-forward to day end", fastForward);
        yield return TestRun.WaitUntil(() => (ClockMirror.HostPhase & 1) != 0 && !OperatingSystemRuntime.IsServiceOnline, 15f, "guest sees the day end", new TestValue());
        var hostHour = TestProbe.ParseNum((dayEnd.Text ?? "0|nan").Split('|')[1]);
        var clock = GameTimeManager.Instance;
        run.Check(S, "guest mirrors the day end: shop closed, open sign locked, clock in step",
            (ClockMirror.HostPhase & 1) != 0 && !OperatingSystemRuntime.IsServiceOnline && GameLoopManager.Instance != null && !GameLoopManager.Instance.CanUseOpenSign && clock != null && Math.Abs(clock.CurrentHour - hostHour) < 0.5,
            $"phase={ClockMirror.HostPhase} online={OperatingSystemRuntime.IsServiceOnline} hour={clock?.CurrentHour:0.00} hostHour={hostHour:0.00}");
        TestLink.Publish("S10.guestDayEnd", "1");
        var settlement = Measure();
        yield return TestRun.WaitUntil(() => (ClockMirror.HostPhase & 4) != 0, 90f, "guest sees the settlement", new TestValue());
        Report("guest: sleep and settlement", settlement);
        yield return SimSupport.CompareState(run, S, "S10.settled");

        var nextDay = new TestValue();
        yield return TestLink.Await("S10.nextDay", TestRun.StepTimeout, nextDay);
        yield return SimSupport.CompareState(run, S, "S10.morning");
        // The day phase rides on the periodic live packet, which can trail the document by one interval.
        yield return TestRun.WaitUntil(() => (ClockMirror.HostPhase & 6) == 0, 10f, "guest sees the settlement closed", new TestValue());
        run.Check(S, "guest starts the next day with zero day counters on the same day", clock != null && clock.CurrentDay == TestProbe.ParseInt(nextDay.Text)
            && mining != null && mining.DailyHardwareExpenses == 0f && !mining.HasPendingDailySettlement && (ClockMirror.HostPhase & 6) == 0,
            $"day={clock?.CurrentDay} host={nextDay.Text} daily={TestProbe.Daily()} phase={ClockMirror.HostPhase}");

        yield return TestLink.Await("S10.day2", TestRun.StepTimeout, new TestValue());
        (sent, restores, hardware) = (client.SentPatchCount, replica.RestoreCount, replica.HardwareRestoreCount);
        yield return Window("day 2 at 1x", SecondDaySeconds);
        CheckIdle(run, "day 2", sent, restores, hardware, SecondDaySeconds);
        yield return SimSupport.CompareState(run, S, "S10.day2");
        SyncScenarios.CheckScene(run, S);
        yield return SyncScenarios.CompareHashes(run, S);
    }

    private static void CheckIdle(TestRun run, string window, int sent, int restores, int hardware, float seconds)
    {
        var client = MpSession.Instance!.Client!;
        var replica = MpSession.Instance.Replica;
        var budget = (int)Math.Ceiling(seconds / 5f) * RestoreBudgetPerFiveSeconds + 2;
        var details = $"patches+{client.SentPatchCount - sent} restores+{replica.RestoreCount - restores} (budget {budget}) hardware+{replica.HardwareRestoreCount - hardware} lastRestoreMs={replica.LastRestoreMs:0.0}";
        run.Check(S, $"{window}: guest sends nothing while idle (no echo of host income)", client.SentPatchCount == sent, details);
        run.Check(S, $"{window}: guest restores stay within the simulation cadence, no hardware restore", replica.RestoreCount - restores <= budget && replica.HardwareRestoreCount == hardware, details);
    }

    private static IEnumerator Window(string name, float seconds)
    {
        var stats = Measure();
        yield return new WaitForSecondsRealtime(seconds);
        Report(name, stats);
    }

    private static FrameStats Measure()
    {
        var stats = new FrameStats();
        Sampler.Track(stats);
        SyncCost.BeginPhase();
        return stats;
    }

    private static void Report(string name, FrameStats stats)
    {
        Sampler.Untrack(stats);
        AutoTest.Log($"{S} FRAMES {name}: {stats.Describe()} p50Ms={stats.PercentileMs(0.5):0.0} p95Ms={stats.PercentileMs(0.95):0.0} {SyncCost.DescribePhase()}");
    }

    /// <summary>Feeds frame times into the windows currently measured.</summary>
    private static class Sampler
    {
        private static readonly System.Collections.Generic.List<FrameStats> Active = new();

        public static void Track(FrameStats stats)
        {
            Active.Add(stats);
            AutoTest.FrameSinks = Active;
        }

        public static void Untrack(FrameStats stats) => Active.Remove(stats);
    }
}
