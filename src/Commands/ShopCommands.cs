using System;
using System.Collections.Generic;
using AIStartupSimulator.DataCenter.Interaction;
using AIStartupSimulator.DataCenter.Runtime.World;
using AIStartupSimulator.DataCenter.World;
using HarmonyLib;
using Newtonsoft.Json.Linq;

namespace AissMultiplayer.Commands;

/// <summary>
/// The open sign starts the host's working day (the clock waits for it), so it is the host's switch:
/// a guest's toggle is sent as the wanted state and the host applies it if its day allows.
/// </summary>
[HarmonyPatch]
internal static class ShopCommands
{
    public static readonly string[] DependsOn = { "ServiceOnline" };

    public static IEnumerable<(string Verb, Func<JObject, CommandOutcome> Handler)> Handlers()
    {
        yield return ("shop.online", args => SetOnline(CommandArgs.Flag(args, "on")));
    }

    private static CommandOutcome SetOnline(bool online)
    {
        if (OperatingSystemRuntime.IsServiceOnline == online)
        {
            return new CommandOutcome(true, online ? "already open" : "already closed", "ServiceOnline");
        }

        if (!ShopBusinessControl.TryToggle())
        {
            return CommandOutcome.Fail(online ? "the shop cannot open now" : "the shop cannot close now");
        }

        return new CommandOutcome(true, online ? "shop opened" : "shop closed", "ServiceOnline");
    }

    private static bool Forward() =>
        GuestCommands.TryForward("shop.online", new JObject { ["on"] = !OperatingSystemRuntime.IsServiceOnline });

    [HarmonyPatch(typeof(DreamOsOperatingSystemHost), nameof(DreamOsOperatingSystemHost.ToggleService))]
    [HarmonyPrefix]
    private static bool GuestToggleDreamOs() => !Forward();

    [HarmonyPatch(typeof(ModernOSDesktop), nameof(ModernOSDesktop.ToggleService))]
    [HarmonyPrefix]
    private static bool GuestToggleModernOs() => !Forward();

    /// <summary>
    /// The taskbar button and the neon sign call this directly. It reaches the patched ToggleService, but would
    /// then report "nothing changed" on a guest (the state arrives later), so the guest's toggle is answered here:
    /// sent, and reported as done.
    /// </summary>
    [HarmonyPatch(typeof(ShopBusinessControl), nameof(ShopBusinessControl.TryToggle))]
    [HarmonyPrefix]
    private static bool GuestTryToggle(ref bool __result)
    {
        if (!GuestCommands.ShouldForward)
        {
            return true;
        }

        __result = ShopBusinessControl.CanToggle && Forward();
        return false;
    }

    /// <summary>A guest's world load forces the sign off like a fresh morning would; the host's day decides.</summary>
    [HarmonyPatch(typeof(GameLoopManager), nameof(GameLoopManager.ForceServiceOffline))]
    [HarmonyPrefix]
    private static bool KeepHostServiceState() => !Session.MpSession.IsClient;
}
