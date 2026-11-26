using System;
using System.Collections.Generic;
using AIStartupSimulator.DataCenter.Interaction;
using HarmonyLib;
using Newtonsoft.Json.Linq;

namespace AissMultiplayer.Commands;

/// <summary>
/// Coin holdings are host simulation (mining adds to them every hour), so a guest's trade would be
/// lost as state: its wallet change would merge, the coins would not. The host runs the trade.
/// </summary>
[HarmonyPatch]
internal static class MarketCommands
{
    private const double MaxCash = 1_000_000_000d;
    private static readonly string[] Keys = { "MiningCoinStates", "WalletBalance", "DailyRevenueAccumulated" };

    public static readonly string[] DependsOn = { "MiningCoinStates", "WalletBalance" };

    public static IEnumerable<(string Verb, Func<JObject, CommandOutcome> Handler)> Handlers()
    {
        yield return ("coin.buy", args => Trade(args, (m, coin, cash) => m.TryBuyMiningCoin(coin, cash), "bought"));
        yield return ("coin.sell", args => Trade(args, (m, coin, cash) => m.TrySellMiningCoin(coin, cash), "sold"));
    }

    private static CommandOutcome Trade(JObject args, Func<MiningOperationController, MiningCoinKind, double, bool> trade, string done)
    {
        var mining = MiningOperationController.Instance;
        if (mining == null)
        {
            return CommandOutcome.Fail("the host has no mining controller");
        }

        var coin = CommandArgs.Enum<MiningCoinKind>(args, "coin");
        var cash = (double)CommandArgs.Number(args, "cash", 0f, (float)MaxCash);
        if (!trade(mining, coin, cash))
        {
            return CommandOutcome.Fail($"the {coin} trade was not possible on the host");
        }

        return new CommandOutcome(true, $"{done} {coin} for {cash:0.00}", Keys);
    }

    [HarmonyPatch(typeof(MiningOperationController), nameof(MiningOperationController.TryBuyMiningCoin))]
    [HarmonyPrefix]
    private static bool GuestBuy(MiningCoinKind coin, double cashAmount, ref bool __result) =>
        !Forwarded("coin.buy", coin, cashAmount, ref __result);

    [HarmonyPatch(typeof(MiningOperationController), nameof(MiningOperationController.TrySellMiningCoin), typeof(MiningCoinKind), typeof(double))]
    [HarmonyPrefix]
    private static bool GuestSell(MiningCoinKind coin, double cashAmount, ref bool __result) =>
        !Forwarded("coin.sell", coin, cashAmount, ref __result);

    private static bool Forwarded(string verb, MiningCoinKind coin, double cash, ref bool result)
    {
        if (!GuestCommands.TryForward(verb, new JObject { ["coin"] = (int)coin, ["cash"] = Math.Min(cash, MaxCash) }))
        {
            return false;
        }

        result = true;
        return true;
    }
}
