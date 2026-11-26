using System.Linq;
using AissMultiplayer.Perf;
using AissMultiplayer.Session;
using AIStartupSimulator.DataCenter.Bootstrap;
using AIStartupSimulator.DataCenter.FirstPerson;
using UnityEngine;
using UnityEngine.InputSystem;

namespace AissMultiplayer.Ui;

/// <summary>Multiplayer panel (F9) plus the always-visible chat/event feed.</summary>
internal sealed class MpOverlay : MonoBehaviour
{
    private const float PanelWidth = 380f;

    private bool _open;
    private string _address = string.Empty;
    private string _name = string.Empty;
    private string _port = string.Empty;
    private string _chat = string.Empty;
    private GUIStyle? _feedStyle;
    private GUIStyle? _richStyle;
    private readonly System.Collections.Generic.List<(string Shadow, string Text)> _feed = new();
    private int _feedVersion = -1;
    private float _feedRefreshAt;
    private string _hint = string.Empty;
    private float _hintRefreshAt;
    private OverlayView? _view;

    private void Start()
    {
        _view = gameObject.AddComponent<OverlayView>();
        _view.Owner = this;
        _address = Plugin.Settings.LastAddress.Value;
        _name = Plugin.Settings.Name;
        _port = Plugin.Settings.Port.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private void Update()
    {
        var keyboard = Keyboard.current;
        if (keyboard != null && keyboard[Plugin.Settings.OverlayKey.Value].wasPressedThisFrame)
        {
            SetOpen(!_open);
        }

        if (_view != null)
        {
            _view.enabled = NeedsDrawing();
        }
    }

    /// <summary>OnGUI costs a layout pass and string work every frame; it only runs while something is shown.</summary>
    private bool NeedsDrawing()
    {
        var session = MpSession.Instance;
        if (session == null)
        {
            return false;
        }

        return _open || session.Role != MpRole.Offline || session.HasRecentMessages || TitleScreenController.IsTitleScreenActive;
    }

    private void SetOpen(bool open)
    {
        _open = open;
        var coordinator = PlayerControlCoordinator.Instance;
        if (coordinator == null || TitleScreenController.IsTitleScreenActive)
        {
            return;
        }

        if (open)
        {
            coordinator.Acquire(this, PlayerControlMode.Other, suppressInput: true, PlayerCursorPreference.Unlocked, pauseTime: false, "multiplayer-panel");
            return;
        }

        coordinator.Release(this, "multiplayer-panel", restoreGameplayDefaultsWhenIdle: true);
    }

    internal void Draw()
    {
        DrawFeed();
        var session = MpSession.Instance;
        if (session == null)
        {
            return;
        }

        if (!_open)
        {
            DrawHint(session);
            return;
        }

        GUILayout.BeginArea(new Rect(Screen.width - PanelWidth - 16f, 16f, PanelWidth, Screen.height - 32f), GUI.skin.box);
        GUILayout.Label($"<b>{Plugin.Name} {Plugin.Version}</b>  ({Plugin.Settings.OverlayKey.Value} to close)", RichLabel());
        DrawIdentity(session);
        DrawActions(session);
        DrawStatus(session);
        DrawChat(session);
        GUILayout.EndArea();
    }

    /// <summary>The hint text is rebuilt twice a second, not every GUI event.</summary>
    private void DrawHint(MpSession session)
    {
        var now = Time.realtimeSinceStartup;
        if (now >= _hintRefreshAt)
        {
            _hintRefreshAt = now + 0.5f;
            _hint = session.Role switch
            {
                MpRole.Host => $"MP host · {session.Host!.Players.Count(p => p.Joined)} guest(s)",
                MpRole.Client => $"MP guest · {session.Client!.Status}",
                _ => $"Multiplayer: {Plugin.Settings.OverlayKey.Value}",
            };
        }

        GUI.Label(new Rect(Screen.width - 260f, 8f, 250f, 22f), _hint);
    }

    private void DrawIdentity(MpSession session)
    {
        GUI.enabled = session.Role == MpRole.Offline;
        GUILayout.BeginHorizontal();
        GUILayout.Label("Name", GUILayout.Width(60f));
        _name = GUILayout.TextField(_name, 24);
        GUILayout.EndHorizontal();
        GUILayout.BeginHorizontal();
        GUILayout.Label("Host IP", GUILayout.Width(60f));
        _address = GUILayout.TextField(_address, 64);
        GUILayout.Label("Port", GUILayout.Width(32f));
        _port = GUILayout.TextField(_port, 5, GUILayout.Width(60f));
        GUILayout.EndHorizontal();
        GUI.enabled = true;
    }

    private void DrawActions(MpSession session)
    {
        GUILayout.BeginHorizontal();
        if (session.Role == MpRole.Offline)
        {
            if (GUILayout.Button("Host this game") && ApplyIdentity())
            {
                session.StartHost();
            }

            if (GUILayout.Button("Join") && ApplyIdentity())
            {
                session.StartClient(_address);
            }
        }

        if (session.Role != MpRole.Offline && GUILayout.Button("Disconnect"))
        {
            session.Stop("left by player");
        }

        GUILayout.EndHorizontal();
        if (!string.IsNullOrEmpty(session.LastError))
        {
            GUILayout.Label($"<color=#ff8080>{session.LastError}</color>", RichLabel());
        }
    }

    private void DrawStatus(MpSession session)
    {
        var replica = session.Replica;
        if (session.Host != null)
        {
            GUILayout.Label($"Hosting · world v{session.Host.Version} · conflicted edits {session.Host.Rejections}");
            GUILayout.Label($"• {Plugin.Settings.Name} (host)");
            foreach (var player in session.Host.Players.Where(p => p.Joined))
            {
                GUILayout.Label($"• {player.Name} · {player.PingMs:0} ms");
            }
        }

        if (session.Client != null)
        {
            var client = session.Client;
            GUILayout.Label($"{client.Status} · world v{client.Version} · pending {client.PendingPatches} · resyncs {client.Resyncs} · NPCs {client.NpcProxyCount}");
            foreach (var player in client.Players)
            {
                GUILayout.Label($"• {player.Name}");
            }
        }

        if (session.Role != MpRole.Offline)
        {
            GUILayout.Label($"sync: capture {replica.LastCaptureMs:0.0} ms · restore {replica.LastRestoreMs:0.0} ms · restores {replica.RestoreCount} (hardware {replica.HardwareRestoreCount}: {replica.IncrementalHardwareRestores} incremental, {replica.FullHardwareRestores} full){(replica.HasPendingTarget ? " · waiting for free hands" : string.Empty)}{(replica.HardwareJobActive ? " · syncing hardware" : string.Empty)}");
            GUILayout.Label(SyncCost.Describe());
        }

        var warmup = GetComponent<NpcRenderWarmup>();
        if (warmup != null && warmup.LastWarmedCount > 0)
        {
            GUILayout.Label($"NPC warmup: {warmup.LastWarmedCount} characters in {warmup.LastWarmupMs:0} ms");
        }
    }

    private void DrawChat(MpSession session)
    {
        if (session.Role == MpRole.Offline)
        {
            return;
        }

        GUILayout.BeginHorizontal();
        _chat = GUILayout.TextField(_chat, 200);
        var send = GUILayout.Button("Send", GUILayout.Width(60f)) || (Event.current.type == EventType.KeyDown && Event.current.keyCode == KeyCode.Return);
        GUILayout.EndHorizontal();
        if (!send || string.IsNullOrWhiteSpace(_chat))
        {
            return;
        }

        session.SendChat(_chat);
        _chat = string.Empty;
    }

    private void DrawFeed()
    {
        var session = MpSession.Instance;
        if (session == null || !session.HasRecentMessages)
        {
            return;
        }

        RefreshFeed(session);
        _feedStyle ??= new GUIStyle(GUI.skin.label) { richText = true, fontSize = 15 };
        var y = 12f;
        foreach (var (shadow, text) in _feed)
        {
            GUI.Label(new Rect(14f, y + 1f, 700f, 22f), shadow, _feedStyle);
            GUI.Label(new Rect(13f, y, 700f, 22f), text, _feedStyle);
            y += 20f;
        }
    }

    /// <summary>Feed lines (and their shadow copies) are built when a line arrives or expires, not per GUI event.</summary>
    private void RefreshFeed(MpSession session)
    {
        var now = Time.realtimeSinceStartup;
        if (session.MessageVersion == _feedVersion && now < _feedRefreshAt)
        {
            return;
        }

        _feedVersion = session.MessageVersion;
        _feedRefreshAt = now + 1f;
        _feed.Clear();
        foreach (var line in session.RecentMessages)
        {
            _feed.Add(($"<color=#000000>{line}</color>", line));
        }
    }

    private bool ApplyIdentity()
    {
        if (!int.TryParse(_port, out var port) || port < 1 || port > 65535)
        {
            MpSession.Instance!.PostSystemMessage("port must be 1-65535");
            return false;
        }

        var name = string.IsNullOrWhiteSpace(_name) ? "Player" : _name.Trim();
        if (Plugin.Settings.SessionOnly)
        {
            // Test mode never writes the config file; the edit lasts for this session only.
            Plugin.Settings.SessionName = name;
            return port == Plugin.Settings.Port.Value || Fail("the port cannot be changed in test mode");
        }

        Plugin.Settings.PlayerName.Value = name;
        Plugin.Settings.Port.Value = port;
        return true;
    }

    private static bool Fail(string message)
    {
        MpSession.Instance!.PostSystemMessage(message);
        return false;
    }

    private GUIStyle RichLabel() => _richStyle ??= new GUIStyle(GUI.skin.label) { richText = true };
}
