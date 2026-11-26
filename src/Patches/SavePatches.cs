using AissMultiplayer.Session;
using AIStartupSimulator.DataCenter.Runtime.Systems;
using HarmonyLib;
using UnityEngine;

namespace AissMultiplayer.Patches;

/// <summary>
/// Routes the guest's join through the normal load path with the host's world, keeps guests
/// from writing the host's world into their own save slots, and ends hosting when the host
/// replaces the world it was sharing.
/// </summary>
[HarmonyPatch]
internal static class SavePatches
{
    private const float CancelledJoinSeconds = 30f;

    /// <summary>Set only inside the join's own Load call, so no other caller of the read path receives the host world.</summary>
    private static bool _joinLoadActive;

    /// <summary>Save writes this process let through.</summary>
    public static int WrittenSaves { get; private set; }

    /// <summary>Save writes refused because the host's world was loaded.</summary>
    public static int BlockedSaves { get; private set; }

    [HarmonyPatch(typeof(SaveManager), nameof(SaveManager.TryReadSaveWithBackup))]
    [HarmonyPrefix]
    private static bool ReadJoinWorld(ref GameSaveData data, ref string error, ref bool __result)
    {
        if (!_joinLoadActive || !MpSession.IsJoinLoadPending)
        {
            return true;
        }

        var json = MpSession.Instance!.Client!.TakeJoinWorld();
        data = JsonUtility.FromJson<GameSaveData>(json);
        __result = data != null && GameSaveDataMigration.TryMigrate(data, out error);
        return false;
    }

    [HarmonyPatch(typeof(SaveManager.SaveSlotPaths), nameof(SaveManager.SaveSlotPaths.Exists), MethodType.Getter)]
    [HarmonyPrefix]
    private static bool JoinSlotExists(ref bool __result)
    {
        if (!MpSession.IsJoinLoadPending)
        {
            return true;
        }

        __result = true;
        return false;
    }

    [HarmonyPatch(typeof(SaveManager), nameof(SaveManager.Load))]
    [HarmonyPrefix]
    private static bool BeforeLoad(ref bool __result)
    {
        if (MpSession.IsJoinLoadPending)
        {
            _joinLoadActive = true;
            MpSession.GuestWorldActive = true;
            return true;
        }

        if (IsJoinRecentlyCancelled())
        {
            Plugin.Log.LogWarning("the join was cancelled; not loading the local save in its place");
            MpSession.JoinCancelledAt = -1f;
            __result = false;
            return false;
        }

        if (!MpSession.IsClient)
        {
            return true;
        }

        Plugin.Log.LogWarning("guests cannot load a local save while connected");
        Commands.GuestNotice.Show("load", "You are in a multiplayer session: leave it (multiplayer overlay) before loading a save.");
        __result = false;
        return false;
    }

    /// <summary>
    /// A guest leaving through the game's pause menu (Main Menu) leaves the session first: its last edits are sent
    /// and acknowledged while the host's world is still loaded, then the session's own leave returns to the title
    /// (with the session already stopped, so this prefix lets that call through).
    /// </summary>
    [HarmonyPatch(typeof(AIStartupSimulator.DataCenter.Runtime.Interaction.PauseMenuController), nameof(AIStartupSimulator.DataCenter.Runtime.Interaction.PauseMenuController.ReturnToMainMenu))]
    [HarmonyPrefix]
    private static bool GuestLeavesBeforeMainMenu()
    {
        var session = MpSession.Instance;
        if (session == null || session.Role != MpRole.Client)
        {
            return true;
        }

        if (!session.IsLeaving)
        {
            session.Stop("left by player");
        }

        // Stop either ended the session (and went to the title itself) or is waiting for the host's acknowledgement.
        return false;
    }

    /// <summary>Safety net for any other way to the main menu: a guest still in the session leaves before the world unloads.</summary>
    [HarmonyPatch(typeof(SaveManager), nameof(SaveManager.EnterMainMenu))]
    [HarmonyPrefix]
    private static void GuestLeavesAtMainMenu()
    {
        var session = MpSession.Instance;
        if (session != null && session.Role == MpRole.Client && session.Client?.Phase == ClientPhase.Playing)
        {
            session.Stop("left by player (main menu)", now: true, returnToTitle: false);
        }
    }

    [HarmonyPatch(typeof(SaveManager), nameof(SaveManager.Load))]
    [HarmonyPostfix]
    private static void AfterLoad(SaveManager __instance, int slotIndex, bool __result)
    {
        if (!_joinLoadActive)
        {
            ReportLocalWorldReplaced(__result, "loaded another save");
            LoadGuestInventories(__result, slotIndex);
            return;
        }

        _joinLoadActive = false;
        MpSession.Instance?.OnJoinLoadFinished(__result && !__instance.HasRestoreIntegrityIssue);
    }

    /// <summary>Pretends the write succeeded so pause-menu transitions and quitting still proceed for a guest.</summary>
    [HarmonyPatch(typeof(SaveManager), nameof(SaveManager.SaveInternal))]
    [HarmonyPrefix]
    private static bool BlockGuestSave(ref bool __result)
    {
        if (!MpSession.GuestWorldActive && !MpSession.IsClient)
        {
            WrittenSaves++;
            return true;
        }

        BlockedSaves++;
        __result = true;
        return false;
    }

    /// <summary>Guest inventories are saved with the world they belong to (see <see cref="InventoryVault"/>).</summary>
    [HarmonyPatch(typeof(SaveManager), nameof(SaveManager.SaveInternal))]
    [HarmonyPostfix]
    private static void SaveGuestInventories(int slotIndex, bool __result)
    {
        if (!__result || MpSession.GuestWorldActive || MpSession.IsClient)
        {
            return;
        }

        try
        {
            InventoryVault.OnWorldSaved(slotIndex);
        }
        catch (System.Exception ex)
        {
            // Never let the mod's side file break the game's own save.
            Plugin.Log.LogError($"could not save guest inventories: {ex}");
        }
    }

    [HarmonyPatch(typeof(SaveManager), nameof(SaveManager.EnterMainMenu))]
    [HarmonyPostfix]
    private static void ClearGuestWorld()
    {
        MpSession.GuestWorldActive = false;
    }

    [HarmonyPatch(typeof(SaveManager), nameof(SaveManager.BeginNewGameSession))]
    [HarmonyPrefix]
    private static bool BlockGuestNewGame(ref bool __result)
    {
        if (!MpSession.IsClient)
        {
            return true;
        }

        Plugin.Log.LogWarning("guests cannot start a new game while connected");
        Commands.GuestNotice.Show("new-game", "You are in a multiplayer session: leave it (multiplayer overlay) before starting a new game.");
        __result = false;
        return false;
    }

    [HarmonyPatch(typeof(SaveManager), nameof(SaveManager.BeginNewGameSession))]
    [HarmonyPostfix]
    private static void AfterNewGame(bool __result)
    {
        ReportLocalWorldReplaced(__result, "started a new game");
        if (__result && !MpSession.IsClient)
        {
            InventoryVault.OnNewWorld();
        }
    }

    private static void LoadGuestInventories(bool loaded, int slotIndex)
    {
        if (loaded && !MpSession.GuestWorldActive)
        {
            InventoryVault.OnWorldLoaded(slotIndex);
        }
    }

    private static void ReportLocalWorldReplaced(bool loaded, string what)
    {
        if (loaded)
        {
            MpSession.Instance?.OnLocalWorldReplaced(what);
        }
    }

    private static bool IsJoinRecentlyCancelled()
    {
        var cancelledAt = MpSession.JoinCancelledAt;
        return cancelledAt >= 0f && Time.realtimeSinceStartup - cancelledAt < CancelledJoinSeconds && !MpSession.IsJoinLoadPending;
    }
}
