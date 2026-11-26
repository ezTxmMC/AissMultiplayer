using System.Collections;
using System.Linq;
using AissMultiplayer.Commands;
using AissMultiplayer.Session;
using AIStartupSimulator.DataCenter.Economy;
using AIStartupSimulator.DataCenter.Interaction;
using UnityEngine;

namespace AissMultiplayer.Testing.Simulation;

/// <summary>
/// S17: a guest buys mining coins and starts a park billboard campaign. Both are host simulation state
/// (coin holdings, campaigns), so both must run on the host as commands: the host holds the coins and
/// the campaign, and the wallet is charged exactly once on both sides.
/// </summary>
internal static class MarketScenario
{
    private const string S = "S17";
    private const string Board = ServiceManager.ParkBillboardId;
    private const double StartWallet = 5000.0;
    private const double CoinCash = 100.0;
    private const int Days = 1;

    public static IEnumerator GuestTrades(TestRun run)
    {
        yield return run.Begin(S);
        yield return TestRun.Settle(3f);
        yield return run.IsHost ? HostPrepares(run) : GuestBuys(run);
    }

    private static IEnumerator HostPrepares(TestRun run)
    {
        var service = EconomyScenarios.EnsureService();
        var eligible = service != null && MakeEligible(service);
        MiningOperationController.Instance?.SetWalletBalance(StartWallet);
        ServiceManager.Instance?.billboardCampaigns.Clear();
        ServiceManager.Instance?.NotifyServicesUpdated();
        MpSession.Instance!.NotifyLocalChange(hardware: false);
        yield return TestRun.Settle(6f);
        var host = MpSession.Instance!.Host!;
        var failures = host.Commands.Failures;
        var coinsBefore = Coins();
        var adsBefore = Ads();
        TestLink.Publish("S17.ready", eligible ? service!.serviceId : "none");
        var done = new TestValue();
        yield return TestLink.Await("S17.done", TestRun.StepTimeout * 2f, done);
        yield return TestRun.Settle(4f);
        var cost = ServiceManager.Instance!.GetBillboardAdvertisingCost(Days);
        var campaign = ServiceManager.Instance.billboardCampaigns.FirstOrDefault(c => c != null && c.BoardId == Board);
        run.Check(S, "host runs the guest's billboard campaign", campaign != null && campaign.ServiceId == service?.serviceId, $"campaigns={ServiceManager.Instance.billboardCampaigns.Count}");
        run.Check(S, "host holds the coins the guest bought", Coins() > coinsBefore, $"before={coinsBefore:0.######} now={Coins():0.######}");
        run.Check(S, "host wallet charged once for both", System.Math.Abs(TestProbe.Wallet() - (StartWallet - CoinCash - cost)) < 0.02,
            $"wallet={TestProbe.Wallet():0.00} expected={StartWallet - CoinCash - cost:0.00}");
        run.Check(S, "host counts the advertising expense", System.Math.Abs(Ads() - adsBefore - cost) < 0.02, $"ads+{Ads() - adsBefore:0.00} cost={cost:0.00}");
        run.Check(S, "no command failed", host.Commands.Failures == failures, $"failures+{host.Commands.Failures - failures}");
        TestLink.Publish("S17.host", $"{TestProbe.Num(TestProbe.Wallet())}|{ServiceManager.Instance.billboardCampaigns.Count}|{Coins().ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture)}");
        SyncScenarios.CheckScene(run, S);
        yield return SyncScenarios.PublishHashes(run, S);
    }

    private static IEnumerator GuestBuys(TestRun run)
    {
        var ready = new TestValue();
        yield return TestLink.Await("S17.ready", TestRun.StepTimeout, ready);
        var id = ready.Text ?? "none";
        run.Check(S, "host has an eligible service", id != "none", id);
        yield return TestRun.WaitUntil(() => System.Math.Abs(TestProbe.Wallet() - StartWallet) < 0.01 && ServiceManager.IsBillboardAdvertisingEligible(ServiceManager.Instance?.FindService(id)),
            20f, "guest sees the prepared service and wallet", new TestValue());
        var sent = GuestCommands.Sent;
        var answered = GuestCommands.Succeeded + GuestCommands.Failures;
        var mining = MiningOperationController.Instance!;
        var bought = mining.TryBuyMiningCoin(mining.SelectedMiningCoin, CoinCash);
        var started = ServiceManager.Instance!.TryStartBillboardCampaign(Board, id, Days);
        run.Check(S, "both actions went to the host as commands, nothing charged locally", bought && started == BillboardAdvertisingStartResult.Success && GuestCommands.Sent == sent + 2
            && System.Math.Abs(TestProbe.Wallet() - StartWallet) < 0.01, $"commands+{GuestCommands.Sent - sent} wallet={TestProbe.Wallet():0.00}");
        yield return TestRun.WaitUntil(() => GuestCommands.Succeeded + GuestCommands.Failures >= answered + 2, 20f, "both command results", new TestValue());
        TestLink.Publish("S17.done", "1");
        var host = new TestValue();
        yield return TestLink.Await("S17.host", TestRun.StepTimeout, host);
        yield return TestRun.Settle(4f);
        var parts = (host.Text ?? "nan|-1|0").Split('|');
        var campaigns = ServiceManager.Instance.billboardCampaigns.Count;
        run.Check(S, "guest wallet equals the host's", System.Math.Abs(TestProbe.Wallet() - TestProbe.ParseNum(parts[0])) < 0.02, $"guest={TestProbe.Wallet():0.00} host={parts[0]}");
        run.Check(S, "guest shows the host's campaign, no phantom", parts.Length == 3 && campaigns.ToString(System.Globalization.CultureInfo.InvariantCulture) == parts[1], $"guest={campaigns} host={parts[1]}");
        run.Check(S, "guest shows the host's coin holdings", parts.Length == 3 && Coins().ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture) == parts[2],
            $"guest={Coins():0.000000} host={parts[2]}");
        SyncScenarios.CheckScene(run, S);
        yield return SyncScenarios.CompareHashes(run, S);
    }

    /// <summary>Test setup only: an enabled plan with a deployed model in a configured slot, which the billboard requires.</summary>
    private static bool MakeEligible(AIServiceData service)
    {
        if (service.plans == null || service.plans.Count == 0)
        {
            return false;
        }

        service.status = service.status == AIServiceStatus.Suspended ? AIServiceStatus.Stable : service.status;
        service.featureSlots ??= new System.Collections.Generic.List<AIServiceFeatureSlotData>();
        var slot = service.featureSlots.FirstOrDefault(s => s != null && s.slotIndex == 0);
        if (slot == null)
        {
            slot = new AIServiceFeatureSlotData { slotIndex = 0 };
            service.featureSlots.Add(slot);
        }

        slot.isConfigured = true;
        slot.isEnabled = true;
        var plan = service.plans[0];
        plan.isEnabled = true;
        var feature = plan.GetFeature(0);
        if (feature == null)
        {
            feature = new AIServicePlanFeatureData { slotIndex = 0, featureType = slot.featureType };
            plan.features.Add(feature);
        }

        feature.isEnabled = true;
        feature.assignedModelId = "mptest-model";
        feature.modelParamsB = Mathf.Max(1f, plan.minimumModelParamsB);
        // The game's own normalisation (what every load runs, the guest's too), so both sides hold the same data.
        ServiceManager.Instance?.InitializeServices();
        return ServiceManager.IsBillboardAdvertisingEligible(ServiceManager.Instance?.FindService(service.serviceId));
    }

    private static double Coins()
    {
        var mining = MiningOperationController.Instance;
        return mining != null ? mining.GetMiningCoinHeldAmount(mining.SelectedMiningCoin) : -1d;
    }

    private static double Ads() => MiningOperationController.Instance != null ? MiningOperationController.Instance.DailyAdvertisingExpenses : double.NaN;
}
