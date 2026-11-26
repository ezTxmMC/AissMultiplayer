using System;
using System.Collections.Generic;
using AissMultiplayer.World;
using AIStartupSimulator.DataCenter.Bootstrap;
using AIStartupSimulator.DataCenter.Runtime.Interaction;
using AIStartupSimulator.DataCenter.Runtime.Systems;
using UnityEngine;

namespace AissMultiplayer.Session;

internal enum MpRole
{
    Offline,
    Host,
    Client,
}

/// <summary>Entry point for the multiplayer runtime: owns the active host or client session and its lifecycle.</summary>
internal sealed class MpSession : MonoBehaviour
{
    private const int MaxMessages = 8;
    private const float MessageSeconds = 10f;

    /// <summary>Sync work above the idle budget is logged with its steps.</summary>
    private const double SlowFrameMs = 8d;

    private readonly LocalReplica _replica = new();
    private readonly List<(float Time, string Text)> _messages = new();

    /// <summary>Frame of the last local hardware change; hardware taken that frame is destroyed only at its end.</summary>
    private int _hardwareChangeFrame = -1;

    /// <summary>A guest's stop asked for in the frame of a hardware change, run on the next frame (see <see cref="Stop"/>).</summary>
    private string? _deferredStop;

    /// <summary>Reason of a guest leave waiting (over frames) for the host to acknowledge its last edits.</summary>
    private string? _leavingReason;

    /// <summary>True while a guest leave waits for the host's acknowledgement (see <see cref="Stop"/>).</summary>
    public bool IsLeaving => _leavingReason != null;

    public static MpSession? Instance { get; private set; }
    public static bool IsClient => Instance != null && Instance.Role == MpRole.Client;
    public static bool IsHost => Instance != null && Instance.Role == MpRole.Host;

    /// <summary>True while a guest's join load is reading the host world instead of a save slot.</summary>
    public static bool IsJoinLoadPending => Instance?.Client?.JoinWorld != null;

    /// <summary>
    /// The loaded world is the host's. Set when the join load starts and cleared only when the game
    /// is back at the main menu, so no save path (pause-menu transitions, quit, autosave after a
    /// disconnect) can write it into this player's own slot.
    /// </summary>
    public static bool GuestWorldActive { get; set; }

    /// <summary>Realtime at which a join was abandoned before its load ran; the title's pending Load(0) is refused.</summary>
    public static float JoinCancelledAt { get; set; } = -1f;

    public MpRole Role { get; private set; } = MpRole.Offline;
    public HostSession? Host { get; private set; }
    public ClientSession? Client { get; private set; }
    public LocalReplica Replica => _replica;
    public string LastError { get; private set; } = string.Empty;

    /// <summary>True while at least one feed line is recent enough to show (no allocation).</summary>
    public bool HasRecentMessages => _messages.Count > 0 && _messages[_messages.Count - 1].Time >= Time.realtimeSinceStartup - MessageSeconds;

    /// <summary>Changes whenever a line is added, so the overlay can cache what it draws.</summary>
    public int MessageVersion { get; private set; }

    public IEnumerable<string> RecentMessages
    {
        get
        {
            var cutoff = Time.realtimeSinceStartup - MessageSeconds;
            foreach (var (time, text) in _messages)
            {
                if (time >= cutoff)
                {
                    yield return text;
                }
            }
        }
    }

    private void Awake()
    {
        Instance = this;
    }

    /// <summary>Offline (single-player) this returns at once: no timing, no allocation, no session work.</summary>
    private void Update()
    {
        if (Role == MpRole.Offline)
        {
            return;
        }

        if (_deferredStop != null && Time.frameCount > _hardwareChangeFrame)
        {
            Stop(_deferredStop);
            return;
        }

        if (_leavingReason != null)
        {
            TickLeave();
            return;
        }

        try
        {
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            var collections = GC.CollectionCount(0);
            FrameTrace.Begin();
            Host?.Tick();
            Client?.Tick();
            var elapsed = (System.Diagnostics.Stopwatch.GetTimestamp() - started) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            var collected = GC.CollectionCount(0) != collections;
            if (elapsed >= SlowFrameMs)
            {
                FrameTrace.Mark("rest");
                Plugin.Log.LogInfo($"slow sync frame: {elapsed:0.0} ms{(collected ? " (a garbage collection ran)" : string.Empty)}: {FrameTrace.Describe()}");
            }

            SyncCost.Record(elapsed, collected);
            StopHostOnMainMenu();
        }
        catch (Exception ex)
        {
            Plugin.Log.LogError($"multiplayer tick failed: {ex}");
            Stop($"internal error: {ex.Message}");
        }
    }

    private void OnApplicationQuit() => Stop("quitting", now: true);

    public bool StartHost()
    {
        if (Role != MpRole.Offline)
        {
            return Fail("already in a session");
        }

        if (!GameWorld.IsReady)
        {
            return Fail("load or start a game first, then host");
        }

        try
        {
            Host = new HostSession(Plugin.Settings.Port.Value, _replica);
        }
        catch (Exception ex)
        {
            return Fail($"could not host: {ex.Message}");
        }

        Role = MpRole.Host;
        LastError = string.Empty;
        PostSystemMessage($"hosting on port {Plugin.Settings.Port.Value}");
        return true;
    }

    public bool StartClient(string address)
    {
        if (Role != MpRole.Offline)
        {
            return Fail("already in a session");
        }

        if (!TitleScreenController.IsTitleScreenActive)
        {
            return Fail("join from the title screen");
        }

        try
        {
            Client = new ClientSession(address.Trim(), Plugin.Settings.Port.Value, Plugin.Settings.Name, _replica);
        }
        catch (Exception ex)
        {
            return Fail($"could not connect: {ex.Message}");
        }

        Role = MpRole.Client;
        if (!Plugin.Settings.SessionOnly)
        {
            Plugin.Settings.LastAddress.Value = address.Trim();
        }

        LastError = string.Empty;
        return true;
    }

    /// <summary>
    /// Ends the session. A guest that changed hardware this very frame (an item taken into the inventory is
    /// destroyed only at the frame's end) leaves on the next frame instead, so its leave capture no longer sees
    /// the item in the world while the final inventory upload has it. A playing guest then sends its last edits
    /// and waits for the host's acknowledgement over the next frames (bounded, see ClientSession.BeginLeave)
    /// before the session ends, so the game never freezes on a slow host. <paramref name="now"/> (quitting) cannot
    /// wait for later frames and waits in place; the game's input cannot take an item and quit in the same frame.
    /// </summary>
    /// <param name="returnToTitle">False when the caller is already on its way to the main menu.</param>
    public void Stop(string reason, bool now = false, bool returnToTitle = true)
    {
        if (!now && Role == MpRole.Client && Client?.Phase == ClientPhase.Playing && _hardwareChangeFrame == Time.frameCount)
        {
            _deferredStop = reason;
            return;
        }

        _deferredStop = null;
        if (!now && _leavingReason == null && Role == MpRole.Client && Client != null && Client.BeginLeave())
        {
            _leavingReason = reason;
            PostSystemMessage("leaving the session: sending your last changes to the host");
            return;
        }

        FinishStop(_leavingReason ?? reason, returnToTitle);
    }

    private void TickLeave()
    {
        var client = Client;
        if (client == null)
        {
            _leavingReason = null;
            return;
        }

        client.PollLeave();
        if (client.LeaveSettled)
        {
            FinishStop(_leavingReason!, returnToTitle: true);
        }
    }

    private void FinishStop(string reason, bool returnToTitle)
    {
        _leavingReason = null;
        var wasClientInWorld = Role == MpRole.Client && Client?.Phase is ClientPhase.Playing or ClientPhase.Loading;
        MarkJoinCancelled(Client?.Phase);
        Host?.Close(reason);
        Client?.Dispose();
        Host = null;
        Client = null;
        Role = MpRole.Offline;
        _replica.Reset();
        Commands.GuestCommands.Reset();
        PostSystemMessage($"session ended ({reason})");
        if (wasClientInWorld && returnToTitle)
        {
            LeaveHostWorld();
        }
    }

    public void SendChat(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        Host?.SendChat(text);
        Client?.SendChat(text);
    }

    public void SendTestSignal(string text)
    {
        Host?.SendTestSignal(text);
        Client?.SendTestSignal(text);
    }

    public void PostChat(string line) => Post(line);

    public void PostSystemMessage(string line)
    {
        Plugin.Log.LogInfo(line);
        Post($"* {line}");
    }

    /// <summary>Hands the host world to the game's own load routine so the guest enters exactly like loading a save.</summary>
    public void BeginJoinLoad()
    {
        var title = FindAnyObjectByType<TitleScreenController>();
        if (title == null || !TitleScreenController.IsTitleScreenActive)
        {
            Client?.OnJoinFailed("title screen is gone");
            return;
        }

        title.titleTransitionInProgress = true;
        title.StartCoroutine(title.LoadGameRoutine(0));
    }

    public void OnJoinLoadFinished(bool success)
    {
        if (!success)
        {
            GuestWorldActive = false;
        }

        if (Client == null)
        {
            LeaveIfLoaded(success);
            return;
        }

        if (!success)
        {
            Client.OnJoinFailed("the save system refused the world");
            return;
        }

        Client.OnJoinLoaded();
    }

    public void OnClientClosed(string reason)
    {
        LastError = reason;
        var wasInWorld = Client?.Phase == ClientPhase.Closed && SaveManager.Instance != null && !SaveManager.Instance.IsAtMainMenu;
        MarkJoinCancelled(Client?.LastPhaseBeforeClose);
        Client = null;
        Role = MpRole.Offline;
        _replica.Reset();
        Commands.GuestCommands.Reset();
        PostSystemMessage($"disconnected: {reason}");
        if (wasInWorld)
        {
            LeaveHostWorld();
        }
    }

    /// <summary>Change hooks fire for our own restores and for the game's load/save too; those are not player edits.</summary>
    public void NotifyLocalChange(bool hardware, IEnumerable<string>? physicalKeys = null)
    {
        if (Role == MpRole.Offline || GameWorld.IsRestoring || SaveManager.Instance == null || SaveManager.Instance.IsPersistenceBusy)
        {
            return;
        }

        _hardwareChangeFrame = hardware ? Time.frameCount : _hardwareChangeFrame;
        _replica.MarkDirty(hardware, physicalKeys);
    }

    /// <summary>The host loaded another save or started a new game: the shared world no longer exists.</summary>
    public void OnLocalWorldReplaced(string what)
    {
        if (Role == MpRole.Host)
        {
            Stop($"host {what}");
        }
    }

    private static void MarkJoinCancelled(ClientPhase? phase)
    {
        if (phase == ClientPhase.Loading)
        {
            JoinCancelledAt = Time.realtimeSinceStartup;
        }
    }

    /// <summary>The session ended while the host world was loading: once it is in, go back to the title.</summary>
    private static void LeaveIfLoaded(bool success)
    {
        if (success)
        {
            LeaveHostWorld();
        }
    }

    /// <summary>A guest has no save of their own for the host's world, so leaving goes back to the title screen.</summary>
    private static void LeaveHostWorld()
    {
        var pause = PauseMenuController.Instance;
        if (pause == null || SaveManager.Instance == null || SaveManager.Instance.IsAtMainMenu)
        {
            return;
        }

        pause.ReturnToMainMenu();
    }

    private void StopHostOnMainMenu()
    {
        if (Role == MpRole.Host && SaveManager.Instance != null && SaveManager.Instance.IsAtMainMenu)
        {
            Stop("host returned to the main menu");
        }
    }

    private bool Fail(string message)
    {
        LastError = message;
        Plugin.Log.LogWarning(message);
        return false;
    }

    private void Post(string line)
    {
        _messages.Add((Time.realtimeSinceStartup, line));
        MessageVersion++;
        if (_messages.Count > MaxMessages)
        {
            _messages.RemoveAt(0);
        }
    }
}
