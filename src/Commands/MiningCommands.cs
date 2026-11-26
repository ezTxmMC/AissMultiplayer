using System;
using System.Collections.Generic;
using AIStartupSimulator.DataCenter.Interaction;
using HarmonyLib;
using Newtonsoft.Json.Linq;

namespace AissMultiplayer.Commands;

/// <summary>
/// The mining app's settings run on the host (allocation, start, stop, rack assignment): the host's controller
/// validates them against its own compute and mines with them. The running state is not part of a save, so it never
/// reaches a guest as state; once the host confirms, the guest runs the same call locally (its app then shows what
/// the host runs). Nothing is applied on the guest before the host said yes.
/// </summary>
[HarmonyPatch]
internal static class MiningCommands
{
    private static readonly string[] Keys = { "MiningCoinStates", "MiningAssignedRackIds" };
    private static readonly string[] DependsOn = { "MiningCoinStates", "MiningAssignedRackIds" };

    /// <summary>True while the guest replays a call the host confirmed (it must run, not be forwarded again).</summary>
    private static bool _replaying;

    public static int Replayed { get; private set; }

    public static IEnumerable<CommandSpec> Specs()
    {
        yield return new CommandSpec("mining.allocate", args => OnCoin(args, m => m.SetMiningComputeAllocation(CommandArgs.Integer(args, "cu", 0, 1_000_000)), "allocation set"), DependsOn);
        yield return new CommandSpec("mining.start", args => OnCoin(args, m => m.StartMining() ? null : "mining could not start on the host (no compute allocated)", "mining started"), DependsOn);
        yield return new CommandSpec("mining.stop", args => OnCoin(args, m => m.StopMining(), "mining stopped"), DependsOn);
        yield return new CommandSpec("mining.rack", args => OnCoin(args, m => m.SetRackMiningAllocation(CommandArgs.Text(args, "rack"), CommandArgs.Flag(args, "assigned")) ? null : "that rack cannot mine", "rack assignment set"), DependsOn);
        yield return new CommandSpec("mining.rackAll", args => OnCoin(args, m => m.SetAllRackMiningAllocation(CommandArgs.Flag(args, "assigned")), "rack assignment set"), DependsOn);
    }

    private static CommandOutcome OnCoin(JObject args, Action<MiningOperationController> action, string done) =>
        OnCoin(args, m =>
        {
            action(m);
            return null;
        }, done);

    /// <summary>Runs the call with the guest's selected coin, then gives the host back its own selection (a per-player view).</summary>
    private static CommandOutcome OnCoin(JObject args, Func<MiningOperationController, string?> action, string done)
    {
        var mining = MiningOperationController.Instance;
        if (mining == null)
        {
            return CommandOutcome.Fail("the host has no mining controller");
        }

        var selected = mining.SelectedMiningCoin;
        mining.SelectMiningCoin(CommandArgs.Enum<MiningCoinKind>(args, "coin"));
        try
        {
            var refusal = action(mining);
            return refusal == null ? new CommandOutcome(true, done, Keys) : CommandOutcome.Fail(refusal);
        }
        finally
        {
            mining.SelectMiningCoin(selected);
        }
    }

    private const float AllocateSpacingSeconds = 0.3f;
    private static (MiningOperationController Mining, int Units)? _pendingAllocation;
    private static float _nextAllocation;

    /// <summary>A dragged allocation slider calls this every frame: only the latest value goes out, at most every 0.3 s.</summary>
    [HarmonyPatch(typeof(MiningOperationController), nameof(MiningOperationController.SetMiningComputeAllocation))]
    [HarmonyPrefix]
    private static bool GuestAllocate(MiningOperationController __instance, int computeUnits)
    {
        if (_replaying || !GuestCommands.ShouldForward)
        {
            return true;
        }

        _pendingAllocation = (__instance, computeUnits);
        TickGuest();
        return false;
    }

    /// <summary>Guest, every frame: sends the latest coalesced allocation when its spacing allows.</summary>
    public static void TickGuest()
    {
        if (_pendingAllocation == null || UnityEngine.Time.realtimeSinceStartup < _nextAllocation)
        {
            return;
        }

        var (mining, units) = _pendingAllocation.Value;
        _pendingAllocation = null;
        _nextAllocation = UnityEngine.Time.realtimeSinceStartup + AllocateSpacingSeconds;
        if (mining != null)
        {
            Forward(mining, "mining.allocate", new JObject { ["cu"] = units }, m => m.SetMiningComputeAllocation(units));
        }
    }

    [HarmonyPatch(typeof(MiningOperationController), nameof(MiningOperationController.StartMining))]
    [HarmonyPrefix]
    private static bool GuestStart(MiningOperationController __instance, ref bool __result)
    {
        if (!Forward(__instance, "mining.start", new JObject(), m => m.StartMining()))
        {
            return true;
        }

        __result = false;
        return false;
    }

    [HarmonyPatch(typeof(MiningOperationController), nameof(MiningOperationController.StopMining))]
    [HarmonyPrefix]
    private static bool GuestStop(MiningOperationController __instance) => !Forward(__instance, "mining.stop", new JObject(), m => m.StopMining());

    [HarmonyPatch(typeof(MiningOperationController), nameof(MiningOperationController.SetRackMiningAllocation))]
    [HarmonyPrefix]
    private static bool GuestRack(MiningOperationController __instance, string rackId, bool assigned, ref bool __result)
    {
        if (!Forward(__instance, "mining.rack", new JObject { ["rack"] = rackId ?? string.Empty, ["assigned"] = assigned }, m => m.SetRackMiningAllocation(rackId, assigned)))
        {
            return true;
        }

        __result = false;
        return false;
    }

    [HarmonyPatch(typeof(MiningOperationController), nameof(MiningOperationController.SetAllRackMiningAllocation))]
    [HarmonyPrefix]
    private static bool GuestRackAll(MiningOperationController __instance, bool assigned) =>
        !Forward(__instance, "mining.rackAll", new JObject { ["assigned"] = assigned }, m => m.SetAllRackMiningAllocation(assigned));

    private static bool Forward(MiningOperationController mining, string verb, JObject args, Action<MiningOperationController> replay)
    {
        if (_replaying)
        {
            return false;
        }

        var coin = mining.SelectedMiningCoin;
        args["coin"] = (int)coin;
        return GuestCommands.TryForward(verb, args, (ok, _) =>
        {
            if (ok)
            {
                Replay(mining, coin, replay);
            }
        }, "mining change sent to the host");
    }

    private static void Replay(MiningOperationController mining, MiningCoinKind coin, Action<MiningOperationController> replay)
    {
        if (mining == null)
        {
            return;
        }

        var selected = mining.SelectedMiningCoin;
        _replaying = true;
        try
        {
            mining.SelectMiningCoin(coin);
            replay(mining);
            Replayed++;
        }
        finally
        {
            mining.SelectMiningCoin(selected);
            _replaying = false;
        }
    }
}
