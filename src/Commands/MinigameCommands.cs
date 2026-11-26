using System;
using System.Collections.Generic;
using AIStartupSimulator.DataCenter.Interaction;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace AissMultiplayer.Commands;

/// <summary>
/// Minigame reward claims. A physical reward (trophy, hardware) is delivered by the host's day change, which
/// needs the record's ScheduledDay (host simulation); a guest's own claim set only "claimed" and was never
/// delivered nor claimable again. The host runs the claim with the score it knows (the guest's high score is
/// flushed to it first) and schedules the delivery; the guest sees the scheduled day in the world update.
/// </summary>
[HarmonyPatch]
internal static class MinigameCommands
{
    private static readonly string[] Keys = { "MinigameRewardDeliveries", "AppleGame", "Merge2048", "Minesweeper", "MinigameDigitalRewards" };

    public static IEnumerable<CommandSpec> Specs()
    {
        yield return new CommandSpec("reward.claim", Claim, Keys);
    }

    /// <summary>The save field holding a game's progress (high scores, claimed rewards).</summary>
    public static string? ProgressKey(string gameId) => gameId switch
    {
        "apple-game" => "AppleGame",
        "merge-2048" => "Merge2048",
        "minesweeper" => "Minesweeper",
        _ => null,
    };

    private static CommandOutcome Claim(JObject args)
    {
        var gameId = CommandArgs.Text(args, "gameId");
        var mask = CommandArgs.Integer(args, "mask", 1, int.MaxValue);
        if (!MinigameRewardCatalog.TryGetReward(MinigameRewardCatalog.GetRewards(gameId), mask, out var reward))
        {
            return CommandOutcome.Fail($"unknown reward {gameId}/{mask}");
        }

        var progress = Progress(gameId);
        if (progress == null)
        {
            return CommandOutcome.Fail($"the host has no progress for {gameId}");
        }

        var (score, claimed, claim) = progress.Value;
        if ((claimed & reward.Mask) != 0)
        {
            return CommandOutcome.Fail("that reward was already claimed");
        }

        if (score < reward.Score)
        {
            return CommandOutcome.Fail($"the host has the best score as {score}; {reward.Score} is needed");
        }

        var scheduled = 0;
        if (reward.Kind is MinigameRewardKind.Hardware or MinigameRewardKind.Trophy)
        {
            var delivery = UnityEngine.Object.FindAnyObjectByType<MinigameRewardDeliveryService>(FindObjectsInactive.Include);
            if (delivery == null)
            {
                return CommandOutcome.Fail("the host has no reward delivery");
            }

            if (!delivery.TryClaimReward(gameId, reward.Kind, score, out scheduled, out var message))
            {
                return CommandOutcome.Fail(string.IsNullOrEmpty(message) ? "the delivery could not be scheduled" : message);
            }
        }

        claim(reward.Mask);
        AIStartupSimulator.DataCenter.Runtime.Systems.SaveManager.Instance?.RequestAutosave();
        return new CommandOutcome(true, scheduled > 0 ? $"{reward.Name} ships on day {scheduled}" : $"{reward.Name} claimed", Keys);
    }

    /// <summary>The host's best score, claimed mask and claim action for a game.</summary>
    private static (int Score, int Claimed, Func<int, bool> Claim)? Progress(string gameId)
    {
        switch (gameId)
        {
            case "apple-game":
                var apple = AppleGameProgressService.Instance ?? UnityEngine.Object.FindAnyObjectByType<AppleGameProgressService>(FindObjectsInactive.Include);
                return apple == null ? null : (apple.HighScore, apple.ClaimedRewardMask, apple.TryClaimReward);
            case "merge-2048":
                var merge = UnityEngine.Object.FindAnyObjectByType<Merge2048ProgressService>(FindObjectsInactive.Include);
                return merge == null ? null : (Mathf.Max(merge.ManualHighScore, merge.AiHighScore), merge.ClaimedRewardMask, merge.TryClaimReward);
            case "minesweeper":
                var mines = UnityEngine.Object.FindAnyObjectByType<MinesweeperProgressService>(FindObjectsInactive.Include);
                return mines == null ? null : (Mathf.Max(mines.ManualHighScore, mines.AiHighScore), mines.ClaimedRewardMask, mines.TryClaimReward);
            default:
                return null;
        }
    }

    /// <summary>Guest: the same checks the binding makes, then the claim goes to the host with the high score flushed before it.</summary>
    [HarmonyPatch(typeof(MinigameRewardClaimBinding), nameof(MinigameRewardClaimBinding.TryClaim))]
    [HarmonyPrefix]
    private static bool GuestClaim(MinigameRewardClaimBinding __instance, int rewardMask, ref bool __result)
    {
        if (!GuestCommands.ShouldForward)
        {
            return true;
        }

        __result = false;
        var gameId = __instance.gameId ?? string.Empty;
        if (!AIStartupSimulator.DataCenter.Runtime.Systems.DemoContentPolicy.AreMinigameRewardsEnabled || __instance.scoreProvider == null || __instance.claimedMaskProvider == null
            || !MinigameRewardCatalog.TryGetReward(MinigameRewardCatalog.GetRewards(gameId), rewardMask, out var reward)
            || __instance.scoreProvider() < reward.Score || (__instance.claimedMaskProvider() & reward.Mask) != 0)
        {
            return false;
        }

        var key = ProgressKey(gameId);
        __result = GuestCommands.TryForward("reward.claim", new JObject { ["gameId"] = gameId, ["mask"] = reward.Mask }, notice: $"claiming {reward.Name} on the host",
            flushKeys: key == null ? null : new[] { key });
        return false;
    }
}
