using System.Collections;
using System.Collections.Generic;
using System.Linq;
using AissMultiplayer.Commands;
using AissMultiplayer.Session;
using AIStartupSimulator.DataCenter.Economy;
using AIStartupSimulator.DataCenter.Interaction;
using UnityEngine;

namespace AissMultiplayer.Testing.Simulation;

/// <summary>
/// S13: a guest edits a service plan price while the host simulation moves subscribers; the edit lands
/// as a host command, is not refused and is not reverted by the simulation.
/// S15: both players spend more than half the wallet at the same moment; the shared wallet never goes
/// below zero and exactly one purchase stands.
/// </summary>
internal static class EconomyScenarios
{
    private const string S13 = "S13";
    private const string S15 = "S15";
    private const float PriceStep = 7f;
    private const double StartWallet = 1000.0;
    private const float Purchase = 700f;

    public static IEnumerator PlanEditWhileRunning(TestRun run)
    {
        yield return run.Begin(S13);
        yield return TestRun.Settle(3f);
        yield return run.IsHost ? HostRunsServices(run) : GuestEditsPrice(run);
    }

    private static IEnumerator HostRunsServices(TestRun run)
    {
        var service = EnsureService();
        SimSupport.EnsureShopOpen();
        SimSupport.SetSpeed(600f);
        yield return TestRun.Settle(6f);
        var plan = service?.plans?.FirstOrDefault(p => p != null && p.isEnabled) ?? service?.plans?.FirstOrDefault();
        var host = MpSession.Instance!.Host!;
        var rejections = host.Rejections;
        var failures = host.Commands.Failures;
        TestLink.Publish("S13.ready", service != null && plan != null ? $"{service.serviceId}|{(int)plan.planType}|{TestProbe.Num(plan.pricePerDay)}" : "none");
        var sent = new TestValue();
        yield return TestLink.Await("S13.sent", TestRun.StepTimeout, sent);
        var wanted = (float)TestProbe.ParseNum(sent.Text);
        yield return TestRun.WaitUntil(() => plan != null && Mathf.Abs(plan.pricePerDay - wanted) < 0.01f, 15f, "host plan price set by the guest", new TestValue());
        run.Check(S13, "host applied the guest's plan price while the clock runs", plan != null && Mathf.Abs(plan.pricePerDay - wanted) < 0.01f && !GameTimeManagerPaused(),
            $"price={plan?.pricePerDay} wanted={wanted} subscribers={plan?.subscribers}");
        yield return new WaitForSecondsRealtime(12f);
        var current = ServiceManager.Instance?.FindService(service!.serviceId)?.plans?.Find(p => p.planType == plan!.planType);
        run.Check(S13, "the price survives the running simulation", current != null && Mathf.Abs(current.pricePerDay - wanted) < 0.01f, $"price={current?.pricePerDay}");
        run.Check(S13, "no edit refused, no command failed", host.Rejections == rejections && host.Commands.Failures == failures,
            $"rejections+{host.Rejections - rejections} commandFailures+{host.Commands.Failures - failures}");
        TestLink.Publish("S13.host", TestProbe.Num(current?.pricePerDay ?? -1f));
        SimSupport.SetSpeed(60f);
        yield return TestRun.Settle(4f);
        SyncScenarios.CheckScene(run, S13);
        yield return SyncScenarios.PublishHashes(run, S13);
    }

    private static IEnumerator GuestEditsPrice(TestRun run)
    {
        var ready = new TestValue();
        yield return TestLink.Await("S13.ready", TestRun.StepTimeout, ready);
        var parts = (ready.Text ?? "none").Split('|');
        if (parts.Length != 3)
        {
            run.Check(S13, "host has a service to edit", false, ready.Text ?? "timeout");
            yield break;
        }

        var id = parts[0];
        var planType = (AIServicePlanType)TestProbe.ParseInt(parts[1]);
        yield return TestRun.WaitUntil(() => Plan(id, planType) != null, 20f, "service on the guest", new TestValue());
        var wanted = (float)TestProbe.ParseNum(parts[2]) + PriceStep;
        var sent = GuestCommands.Sent;
        ServiceManager.Instance?.SetPlanPrice(id, planType, wanted);
        run.Check(S13, "the guest's edit went to the host as a command, not a local change", GuestCommands.Sent == sent + 1 && Mathf.Abs((Plan(id, planType)?.pricePerDay ?? 0f) - wanted) > 0.001f,
            $"commands+{GuestCommands.Sent - sent} localPrice={Plan(id, planType)?.pricePerDay}");
        TestLink.Publish("S13.sent", TestProbe.Num(wanted));
        yield return TestRun.WaitUntil(() => Mathf.Abs((Plan(id, planType)?.pricePerDay ?? 0f) - wanted) < 0.01f, 15f, "guest sees the price from the host", new TestValue());
        run.Check(S13, "guest shows the price the host applied", Mathf.Abs((Plan(id, planType)?.pricePerDay ?? 0f) - wanted) < 0.01f, $"price={Plan(id, planType)?.pricePerDay}");
        var host = new TestValue();
        yield return TestLink.Await("S13.host", TestRun.StepTimeout, host);
        yield return TestRun.Settle(4f);
        run.Check(S13, "price equal on both sides after the simulation ran on", host.Text == TestProbe.Num(Plan(id, planType)?.pricePerDay ?? -2f), $"host={host.Text} guest={Plan(id, planType)?.pricePerDay}");
        SyncScenarios.CheckScene(run, S13);
        yield return SyncScenarios.CompareHashes(run, S13);
    }

    public static IEnumerator SimultaneousPurchases(TestRun run)
    {
        yield return run.Begin(S15);
        yield return TestRun.Settle(3f);
        var host = MpSession.Instance!.Host;
        var refusedBefore = (host?.PatchRejections ?? 0) + Patches.WalletGuardPatch.Refused;
        var refusalsBefore = GuestCommands.PatchRefusals;
        if (run.IsHost)
        {
            MiningOperationController.Instance?.SetWalletBalance(StartWallet);
            MpSession.Instance!.NotifyLocalChange(hardware: false);
            yield return TestRun.Settle(6f);
            TestLink.Publish("S15.ready", TestProbe.Num(TestProbe.Wallet()));
        }
        else
        {
            yield return TestLink.Await("S15.ready", TestRun.StepTimeout, new TestValue());
            yield return TestRun.WaitUntil(() => System.Math.Abs(TestProbe.Wallet() - StartWallet) < 0.01, 20f, "guest wallet at the start amount", new TestValue());
        }

        yield return run.Begin("S15.go");
        var mine = TestProbe.Spend(Purchase, run.Side);
        yield return TestRun.Settle(12f);
        var wallet = TestProbe.Wallet();
        TestLink.Publish($"S15.{run.Side}", $"{TestProbe.Num(wallet)}|{mine}");
        var other = new TestValue();
        yield return TestLink.Await($"S15.{(run.IsHost ? "guest" : "host")}", TestRun.StepTimeout, other);
        var otherParts = (other.Text ?? "nan|False").Split('|');
        var otherWallet = TestProbe.ParseNum(otherParts[0]);
        var bothSpent = mine && otherParts.Length > 1 && otherParts[1] == "True";
        run.Check(S15, $"{run.Side} wallet never below zero", wallet >= -0.005, $"wallet={wallet:0.00}");
        run.Check(S15, "exactly one purchase stands", System.Math.Abs(wallet - (StartWallet - Purchase)) < 0.01, $"wallet={wallet:0.00} expected={StartWallet - Purchase:0.00}");
        run.Check(S15, "wallets equal on both sides", System.Math.Abs(wallet - otherWallet) < 0.01, $"mine={wallet:0.00} other={otherWallet:0.00}");
        if (run.IsHost)
        {
            var refused = host!.PatchRejections + Patches.WalletGuardPatch.Refused - refusedBefore;
            run.Check(S15, "the second purchase was refused by the host", !bothSpent || refused >= 1, $"bothSpentLocally={bothSpent} refused={refused}");
        }
        else
        {
            run.Check(S15, "a refused guest purchase is reported to the guest", !bothSpent || GuestCommands.PatchRefusals > refusalsBefore,
                $"guestSpent={mine} refusalsReported={GuestCommands.PatchRefusals - refusalsBefore} last='{GuestCommands.LastRefusal}'");
        }

        SyncScenarios.CheckScene(run, S15);
    }

    public static AIServiceData? EnsureService()
    {
        var manager = ServiceManager.Instance;
        if (manager == null)
        {
            return null;
        }

        if (Commands.ServiceCommands.FirstService() == null)
        {
            manager.services = new List<AIServiceData> { manager.CreateDefaultPlatform() };
            manager.InitializeServices();
            manager.NotifyServicesUpdated();
            MpSession.Instance!.NotifyLocalChange(hardware: false);
            AutoTest.Log($"{S13} created the AI service platform for the test");
        }

        return Commands.ServiceCommands.FirstService();
    }

    private static AIServicePlanData? Plan(string id, AIServicePlanType type) =>
        ServiceManager.Instance?.FindService(id)?.plans?.Find(p => p != null && p.planType == type);

    private static bool GameTimeManagerPaused() => AIStartupSimulator.DataCenter.World.GameTimeManager.Instance?.IsClockPaused ?? true;
}
