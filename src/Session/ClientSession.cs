using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using AissMultiplayer.Net;
using AissMultiplayer.Npc;
using AissMultiplayer.Players;
using AissMultiplayer.World;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace AissMultiplayer.Session;

internal enum ClientPhase
{
    Connecting,
    AwaitingWelcome,
    Loading,
    Playing,
    Closed,
}

/// <summary>
/// Guest side. Keeps a mirror of the host's world, predicts its own unacknowledged patches on
/// top of it, and lets the local scene follow that prediction.
/// </summary>
internal sealed class ClientSession : IDisposable
{
    private const float PoseSeconds = 0.05f;
    /// <summary>One fallback sweep slice (see <see cref="SweepPlanner"/>) every this many seconds.</summary>
    private const float FallbackSliceSeconds = 0.5f;

    /// <summary>Longest a leaving guest waits for the host to acknowledge its last edits before the final inventory upload.</summary>
    private const float LeaveAckSeconds = 3f;
    private const float InventorySeconds = 10f;
    private const float LoadingTimeoutSeconds = 180f;
    private const double SilenceTimeoutSeconds = 30.0;

    private readonly LocalReplica _replica;
    private readonly ClockMirror _clock = new();
    private readonly NpcProxies _npcs = new();
    private readonly Dictionary<int, RemotePlayer> _players = new();
    private readonly List<(int Seq, JObject Patch)> _pending = new();
    private readonly SortedDictionary<int, (JToken Before, JToken After)> _inventoryAtPatch = new();
    private readonly HashSet<string> _keysWhileLoading = new(StringComparer.Ordinal);
    private readonly string _name;
    private NetPeer? _peer;
    private TcpClient? _connecting;
    private IAsyncResult? _connectResult;
    private JObject _synced = new();
    private JObject? _loadedWorld;
    private JToken? _storedInventory;
    private bool _baselined;
    private float _loadingSince;
    private int _nextSeq;
    private int _nextCommandSeq;
    private float _nextPose;
    private float _nextFallbackFlush;
    private float _nextInventory;
    private string _lastInventory = string.Empty;
    private bool _leaving;
    private bool _leaveSentLast;
    private bool _leaveLogged;
    private int _leaveWaitFor;
    private readonly System.Diagnostics.Stopwatch _leaveWatch = new();

    public ClientPhase Phase { get; private set; } = ClientPhase.Connecting;

    /// <summary>Test mode only: received frames are left unread (a slow link), while local edits still go out.</summary>
    public bool HoldIncoming { get; set; }
    public string Status { get; private set; } = "connecting";
    public int PlayerId { get; private set; } = -1;
    public long Version { get; private set; }
    public IReadOnlyCollection<RemotePlayer> Players => _players.Values;
    public int PendingPatches => _pending.Count;
    public int NpcProxyCount => _npcs.Count;
    public int Resyncs { get; private set; }

    /// <summary>World patches this guest has sent (idle-churn checks).</summary>
    public int SentPatchCount { get; private set; }

    /// <summary>Inventories put back after the host refused a hardware patch.</summary>
    public int InventoryRollbacks { get; private set; }

    /// <summary>Refused inventory changes a later edit made impossible to undo exactly (a resync was requested).</summary>
    public int InventoryRevertConflicts { get; private set; }

    /// <summary>Outcome of the last host hash comparison at an equal version: null until one happened.</summary>
    public bool? LastHashMatched { get; private set; }
    public long LastHashVersion { get; private set; }
    public bool IsBaselined => _baselined;

    /// <summary>Phase the session was in when it closed (Close sets Closed before the session is dropped).</summary>
    public ClientPhase LastPhaseBeforeClose { get; private set; } = ClientPhase.Connecting;

    /// <summary>World handed to the save system by the join load; consumed once.</summary>
    public JObject? JoinWorld { get; private set; }

    public ClientSession(string address, int port, string name, LocalReplica replica)
    {
        _replica = replica;
        _replica.Reset();
        _replica.Rules = WorldRules.GuestOutbound;
        _name = name;
        _connecting = CreateClient(address);
        _connectResult = _connecting.BeginConnect(address, port, null, null);
        Status = $"connecting to {address}:{port}";
    }

    /// <summary>Frames until this time still belong to the join (the world load, the baseline and the restores queued while loading).</summary>
    private float _joinUntil = float.MaxValue;
    private const float JoinTailSeconds = 3f;

    /// <summary>True while connecting, loading the host's world or within the join's tail (see <see cref="_joinUntil"/>).</summary>
    public bool InJoin => Phase != ClientPhase.Playing || !_baselined || UnityEngine.Time.realtimeSinceStartup < _joinUntil;

    public void Tick()
    {
        if (!_baselined || Time.realtimeSinceStartup < _joinUntil)
        {
            SyncCost.MarkJoinFrame();
        }

        if (Phase == ClientPhase.Connecting)
        {
            PollConnect();
            return;
        }

        if (_peer == null)
        {
            return;
        }

        if (_leaving)
        {
            PollLeave();
            return;
        }

        if (HoldIncoming && Phase == ClientPhase.Playing)
        {
            // Test hook: the host's answers wait in the queue while this guest keeps editing and sending.
            TickPlaying();
            return;
        }

        // Read before draining: the reader enqueues its last frames (e.g. a refusal reason) before it marks the peer closed.
        var closed = !_peer.IsOpen;
        while (Phase != ClientPhase.Closed && _peer.TryReceive(out var frame))
        {
            HandleSafely(frame);
        }

        if (Phase == ClientPhase.Closed)
        {
            return;
        }

        if (_peer.IsOpen && _peer.SecondsSinceReceive > SilenceTimeoutSeconds)
        {
            _peer.Close($"host silent for {SilenceTimeoutSeconds:0} s");
        }

        if (closed)
        {
            Close(_peer.CloseReason);
            return;
        }

        if (Phase == ClientPhase.Loading && Time.realtimeSinceStartup - _loadingSince > LoadingTimeoutSeconds)
        {
            Close("loading the host world timed out");
            return;
        }

        if (Phase == ClientPhase.Playing)
        {
            TickPlaying();
        }
    }

    public string? TakeJoinWorld()
    {
        var world = JoinWorld;
        JoinWorld = null;
        return world?.ToString(Newtonsoft.Json.Formatting.None);
    }

    /// <summary>Called once the join load finished; until the baseline exists remote updates only touch the mirror.</summary>
    public void OnJoinLoaded()
    {
        Phase = ClientPhase.Playing;
        Status = "connected";
        _nextFallbackFlush = Time.realtimeSinceStartup + FallbackSliceSeconds;
        MpSession.Instance!.PostSystemMessage("joined the session");
    }

    public void OnJoinFailed(string reason)
    {
        Close($"loading the host world failed: {reason}");
    }

    public void SendChat(string text) => _peer?.Send(new PacketWriter(PacketKind.Chat).Str(text));

    /// <summary>
    /// Sends a command for the host to run; returns its sequence number (results come back in order). Local
    /// edits still in their debounce (and <paramref name="flushKeys"/>) are sent first, on the same connection,
    /// so the host has every state the command may depend on (a draft, a high score) before it runs.
    /// </summary>
    public int SendCommand(string verb, JObject args, IEnumerable<string>? flushKeys = null)
    {
        var before = _baselined ? _replica.FlushBeforeCommand(flushKeys) : null;
        if (before != null)
        {
            SendPatch(before);
        }

        var seq = ++_nextCommandSeq;
        _peer?.Send(new PacketWriter(PacketKind.Command).Int(seq).Str(verb).Blob(args.ToString(Newtonsoft.Json.Formatting.None)));
        return seq;
    }

    private static void HandleCommandResult(PacketReader reader)
    {
        var seq = reader.Int();
        var ok = reader.Bool();
        var message = reader.Str();
        reader.Long();
        Commands.GuestCommands.OnResult(seq, ok, message);
    }

    public void SendTestSignal(string text) => _peer?.Send(new PacketWriter(PacketKind.TestSignal).Str(text));

    public string SyncedHash() => SharedDoc.SharedHash(_synced);

    public JToken? SyncedValue(string key) => _synced[key];

    public JObject SyncedDocument => _synced;

    /// <summary>
    /// Leaving: the last edits go out first (forced, hardware included) and the host's acknowledgement is awaited,
    /// so an item that moved between the world and the inventory just before leaving is in exactly one of them;
    /// a refused edit rolls the inventory back before the final upload. The upload is queued before the close
    /// so the writer still flushes it.
    /// </summary>
    public void Dispose()
    {
        FlushBeforeLeaving();
        SendInventory(force: true);
        _peer?.CloseAfterSend("left");
        _connecting?.Close();
        _npcs.Clear();
        foreach (var player in _players.Values)
        {
            DestroyAvatar(player);
        }

        _players.Clear();
        Phase = ClientPhase.Closed;
    }

    private void PollConnect()
    {
        if (_connectResult == null || !_connectResult.IsCompleted)
        {
            return;
        }

        try
        {
            _connecting!.EndConnect(_connectResult);
        }
        catch (SocketException ex)
        {
            Close($"could not connect: {ex.Message}");
            return;
        }

        _peer = new NetPeer(0, _connecting!);
        _connecting = null;
        _connectResult = null;
        Phase = ClientPhase.AwaitingWelcome;
        Status = "handshake";
        _peer.Send(new PacketWriter(PacketKind.Hello).Int(Plugin.Settings.HelloProtocol).Str(_name));
    }

    /// <summary>True from <see cref="BeginLeave"/> on: nothing is restored or sent any more except the last edits.</summary>
    public bool IsLeaving => _leaving;

    /// <summary>
    /// The leave's wait is over: the host acknowledged (or refused) every edit sent up to the leave, the
    /// connection closed, or <see cref="LeaveAckSeconds"/> passed.
    /// </summary>
    public bool LeaveSettled =>
        !_leaving || _peer == null || !_peer.IsOpen || (!_pending.Any(p => p.Seq <= _leaveWaitFor) && !Commands.GuestCommands.AwaitingCallbacks)
        || _leaveWatch.Elapsed.TotalSeconds >= LeaveAckSeconds;

    /// <summary>
    /// Starts leaving without blocking the game: the last edits are captured (hardware included) and sent now, and
    /// the host's answer is collected by <see cref="PollLeave"/> over the next frames. False when there is no world
    /// to leave (not playing, no baseline, connection gone) or the leave already started.
    /// </summary>
    public bool BeginLeave()
    {
        if (_leaving || Phase != ClientPhase.Playing || !_baselined || _peer == null || !_peer.IsOpen)
        {
            return false;
        }

        _leaving = true;
        _leaveWatch.Restart();
        var last = _replica.FlushForLeave();
        _leaveSentLast = last != null;
        if (last != null)
        {
            SendPatch(last, uploadInventory: false);
        }

        _leaveWaitFor = _nextSeq;
        return true;
    }

    /// <summary>Reads the host's acknowledgements and refusals while leaving; nothing else is handled any more.</summary>
    public void PollLeave()
    {
        while (_peer != null && _peer.TryReceive(out var frame))
        {
            HandleWhileLeaving(frame);
        }
    }

    /// <summary>
    /// Blocking end of a leave, for paths that cannot wait for later frames (quitting the application, a leave
    /// that was not started with <see cref="BeginLeave"/>). A leave already settled returns at once.
    /// </summary>
    private void FlushBeforeLeaving()
    {
        if (!_leaving && !BeginLeave())
        {
            return;
        }

        while (!LeaveSettled)
        {
            PollLeave();
            System.Threading.Thread.Sleep(5);
        }

        if (_leaveLogged)
        {
            return;
        }

        _leaveLogged = true;
        var acknowledged = !_pending.Any(p => p.Seq <= _leaveWaitFor);
        Plugin.Log.LogInfo($"leaving: last edits {(_leaveSentLast ? "sent" : "none")}, {(acknowledged ? "acknowledged" : "NOT acknowledged")} after {_leaveWatch.Elapsed.TotalMilliseconds:0} ms");
    }

    /// <summary>Only acknowledgements and refusals matter now; nothing is restored and nothing may close the session twice.</summary>
    private void HandleWhileLeaving(byte[] frame)
    {
        try
        {
            var reader = new PacketReader(frame);
            switch (reader.Kind)
            {
                case PacketKind.WorldUpdate:
                    HandleUpdate(reader);
                    return;
                case PacketKind.WorldResync:
                    HandleResync(reader);
                    return;
                case PacketKind.PatchRefused:
                    HandleRefusal(reader.Int(), reader.Str());
                    return;
                case PacketKind.CommandResult:
                    // A command answered during the leave (a collect, a permit): its callback runs and is not waited for any more.
                    HandleCommandResult(reader);
                    return;
            }
        }
        catch (Exception ex) when (ex is FormatException or System.IO.EndOfStreamException or Newtonsoft.Json.JsonException or ArgumentException)
        {
            Plugin.Log.LogWarning($"bad packet while leaving: {ex.Message}");
        }
    }

    private void TickPlaying()
    {
        _clock.Tick(Time.deltaTime);
        _npcs.Tick();
        if (!TryBaseline())
        {
            return;
        }

        var now = Time.realtimeSinceStartup;
        // Catches edits no hook reports, a slice per second; skipped while a restore settles (so it is not mistaken for a
        // player edit) or is pending (its capture or restore runs this frame and the sweep would add its cost to it).
        FrameTrace.Mark("clock+npcs");
        var local = _replica.TryFlush();
        FrameTrace.Mark("flush");
        if (local == null && now >= _nextFallbackFlush && !_replica.IsSettling && _replica.PendingKeys.Count == 0)
        {
            _nextFallbackFlush = now + FallbackSliceSeconds;
            local = _replica.SweepNext();
            FrameTrace.Mark("sweep");
        }

        if (local != null)
        {
            SendPatch(local);
            FrameTrace.Mark("send");
        }

        _replica.Tick(TargetValue, SendPatch);
        FrameTrace.Mark("replica");
        Commands.JobCommands.Tick();
        Commands.StoreCommands.TickGuest();
        Commands.MiningCommands.TickGuest();
        if (now >= _nextPose)
        {
            _nextPose = now + PoseSeconds;
            var pose = PlayerPose.CaptureLocal();
            if (pose != null)
            {
                _peer!.Send(pose.Value.WriteTo(new PacketWriter(PacketKind.PlayerPose)));
            }
        }

        if (now >= _nextInventory)
        {
            _nextInventory = now + InventorySeconds;
            SendInventory(force: false);
        }
    }

    private void HandleSafely(byte[] frame)
    {
        try
        {
            var reader = new PacketReader(frame);
            Handle(reader);
            FrameTrace.Mark(reader.Kind);
        }
        catch (Exception ex)
        {
            Plugin.Log.LogError($"bad packet from host: {ex}");
            Close("protocol error");
        }
    }

    private void Handle(PacketReader reader)
    {
        switch (reader.Kind)
        {
            case PacketKind.Welcome:
                HandleWelcome(reader);
                return;
            case PacketKind.Reject:
                Close($"rejected: {reader.Str()}");
                return;
            case PacketKind.PlayerJoined:
                AddPlayer(reader.Int(), reader.Str(), announce: true);
                return;
            case PacketKind.PlayerLeft:
                RemovePlayer(reader.Int());
                return;
            case PacketKind.PlayerPose:
                HandlePose(reader);
                return;
            case PacketKind.WorldUpdate:
                HandleUpdate(reader);
                return;
            case PacketKind.WorldResync:
                HandleResync(reader);
                return;
            case PacketKind.Live:
                _clock.Receive(reader.Int(), reader.Float(), reader.Float());
                ClockMirror.ApplyDay(reader.Byte(), reader.Int());
                return;
            case PacketKind.CommandResult:
                HandleCommandResult(reader);
                return;
            case PacketKind.CommandQueued:
                Commands.GuestCommands.OnQueued(reader.Int(), reader.Str());
                return;
            case PacketKind.Goodbye:
                Close($"host left: {reader.Str()}");
                return;
            case PacketKind.PatchRefused:
                HandleRefusal(reader.Int(), reader.Str());
                return;
            case PacketKind.PatchConflict:
                HandleConflict(reader.Int(), reader.Str());
                return;
            case PacketKind.NpcFrame:
                HandleNpcs(reader);
                return;
            case PacketKind.WorldHash:
                HandleHash(reader.Long(), reader.Str());
                return;
            case PacketKind.Chat:
                MpSession.Instance!.PostChat(reader.Str());
                return;
            case PacketKind.Ping:
                _peer!.Send(new PacketWriter(PacketKind.Pong).Long(reader.Long()));
                return;
            case PacketKind.TestSignal:
                Testing.TestLink.Receive(reader.Str());
                return;
        }
    }

    private void HandleWelcome(PacketReader reader)
    {
        PlayerId = reader.Int();
        Version = reader.Long();
        var world = JObject.Parse(reader.Blob());
        var count = reader.Int();
        for (var i = 0; i < count; i++)
        {
            AddPlayer(reader.Int(), reader.Str(), announce: false);
        }

        _synced = world;
        _loadedWorld = (JObject)world.DeepClone();
        _storedInventory = world[WorldKeys.Inventory]?.DeepClone();
        var loaded = (JObject)world.DeepClone();
        loaded[WorldKeys.Inventory] = GameWorld.EmptyInventory();
        JoinWorld = loaded;
        Phase = ClientPhase.Loading;
        _loadingSince = Time.realtimeSinceStartup;
        Status = "loading host world";
        Plugin.Log.LogInfo($"welcome: player {PlayerId}, world v{Version}, {count} other player(s)");
        MpSession.Instance!.BeginJoinLoad();
    }

    private void HandleUpdate(PacketReader reader)
    {
        var version = reader.Long();
        var origin = reader.Int();
        var seq = reader.Int();
        var fields = JObject.Parse(reader.Blob());
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in fields.Properties())
        {
            _synced[property.Name] = property.Value;
            keys.Add(property.Name);
        }

        Version = version;
        if (origin == PlayerId)
        {
            keys.UnionWith(Acknowledge(seq));
        }

        PushToScene(keys);
    }

    private void HandleResync(PacketReader reader)
    {
        Version = reader.Long();
        var acknowledged = reader.Int();
        _synced = JObject.Parse(reader.Blob());
        var keys = new HashSet<string>(_synced.Properties().Select(p => p.Name), StringComparer.Ordinal);
        keys.UnionWith(Acknowledge(acknowledged));
        Resyncs++;
        Plugin.Log.LogWarning($"resynced to host world v{Version}; {_pending.Count} newer local patch(es) kept");
        PushToScene(keys);
    }

    /// <summary>Drops acknowledged patches and returns the keys they touched (their prediction is replaced by the host's value).</summary>
    private List<string> Acknowledge(int seq)
    {
        var keys = _pending.Where(p => p.Seq <= seq).SelectMany(p => p.Patch.Properties().Select(q => q.Name)).ToList();
        _pending.RemoveAll(p => p.Seq <= seq);
        foreach (var done in _inventoryAtPatch.Keys.Where(k => k <= seq).ToList())
        {
            _inventoryAtPatch.Remove(done);
        }

        return keys;
    }

    /// <summary>
    /// The host refused a patch whole. Its world keys come back with the acknowledging update; the inventory
    /// is per player and never comes back, so an item moved between world and inventory by that patch is put
    /// back here (otherwise it would exist twice or not at all). Only the refused patch's own inventory change is
    /// undone, on top of whatever the player did since (see <see cref="InventoryRevert"/>), and the remembered
    /// inventories of the later patches are corrected the same way. A change that a later edit made impossible to
    /// undo exactly asks the host for a resync and tells the player.
    /// </summary>
    /// <summary>Guest patches whose conflicting fields the host kept at its own value (the update that follows reverts them here).</summary>
    public int ConflictsNoticed { get; private set; }

    private void HandleConflict(int seq, string keys)
    {
        ConflictsNoticed++;
        Plugin.Log.LogWarning($"the host kept its own value for [{keys}] of edit #{seq}: another player changed them first");
        Commands.GuestNotice.Show("conflict", $"Another player changed the same thing at the same time ({keys}); the host's version was kept.");
    }

    private void HandleRefusal(int seq, string message)
    {
        Commands.GuestCommands.OnPatchRefused(seq, message);
        if (!_inventoryAtPatch.TryGetValue(seq, out var saved))
        {
            return;
        }

        _inventoryAtPatch.Remove(seq);
        var current = CaptureInventory();
        if (current == null)
        {
            Plugin.Log.LogWarning($"patch {seq} refused, but no inventory to roll back");
            return;
        }

        var reverted = InventoryRevert.Revert(current, saved.Before, saved.After, out var conflicts);
        foreach (var later in _inventoryAtPatch.Keys.Where(k => k > seq).ToList())
        {
            var (before, after) = _inventoryAtPatch[later];
            _inventoryAtPatch[later] = (InventoryRevert.Revert(before, saved.Before, saved.After, out _), InventoryRevert.Revert(after, saved.Before, saved.After, out _));
        }

        if (!JToken.DeepEquals(reverted, current) && GameWorld.LoadInventorySlots(reverted))
        {
            InventoryRollbacks++;
            Plugin.Log.LogInfo($"patch {seq} refused: inventory change undone ({JsonPatch.Hash(current)} -> {JsonPatch.Hash(reverted)}, {conflicts} conflict(s))");
            Commands.GuestNotice.Show("rollback", "Another player got that item first: it was taken back out of your inventory.");
            _replica.MarkDirty(hardware: false);
        }

        if (conflicts == 0)
        {
            return;
        }

        InventoryRevertConflicts++;
        Plugin.Log.LogWarning($"patch {seq} refused and a later edit changed the same inventory slot ({conflicts} conflict(s)); requesting a resync from the host");
        Commands.GuestNotice.Show("rollback-conflict", "Your inventory changed again before the host refused an item move; the world is being resynced from the host. Check your inventory.");
        if (_peer != null && _peer.IsOpen)
        {
            _peer.Send(new PacketWriter(PacketKind.ResyncRequest));
        }
    }

    private void PushToScene(IEnumerable<string> keys)
    {
        if (_leaving)
        {
            return;
        }

        if (Phase != ClientPhase.Playing || !_baselined)
        {
            _keysWhileLoading.UnionWith(keys);
            return;
        }

        _replica.Push(TargetValue, keys, SendPatch, applyNow: false);
    }

    /// <summary>The scene was loaded from the welcome world; updates that arrived while loading are applied right after.</summary>
    private bool TryBaseline()
    {
        if (_baselined)
        {
            return true;
        }

        if (!GameWorld.IsReady)
        {
            return false;
        }

        RestoreStoredInventory();
        if (!_replica.TryBaseline(_loadedWorld))
        {
            return false;
        }

        _baselined = true;
        _joinUntil = Time.realtimeSinceStartup + JoinTailSeconds;
        _loadedWorld = null;
        var inventory = _replica.Shown?[WorldKeys.Inventory];
        Plugin.Log.LogInfo($"guest baseline taken (inventory {(inventory == null ? "-" : JsonPatch.Hash(inventory))})");
        var keys = _keysWhileLoading.ToList();
        _keysWhileLoading.Clear();
        _replica.Push(TargetValue, keys, SendPatch, applyNow: false);
        return true;
    }

    private void RestoreStoredInventory()
    {
        if (_storedInventory == null || !GameWorld.LoadInventorySlots(_storedInventory))
        {
            return;
        }

        Plugin.Log.LogInfo($"stored inventory restored ({JsonPatch.Hash(_storedInventory)})");
        _storedInventory = null;
    }

    private void HandleHash(long version, string hash)
    {
        if (Phase != ClientPhase.Playing || version != Version || _pending.Count > 0)
        {
            return;
        }

        LastHashVersion = version;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        LastHashMatched = SyncedHash() == hash;
        if (watch.Elapsed.TotalMilliseconds >= 4d)
        {
            Plugin.Log.LogInfo($"slow world hash: {watch.Elapsed.TotalMilliseconds:0.0} ms");
        }

        if (LastHashMatched == true)
        {
            return;
        }

        Plugin.Log.LogWarning($"world mirror diverged at v{version}; requesting resync");
        _peer!.Send(new PacketWriter(PacketKind.ResyncRequest));
    }

    private void HandlePose(PacketReader reader)
    {
        var id = reader.Int();
        var pose = PlayerPose.Read(reader);
        if (_players.TryGetValue(id, out var player))
        {
            player.Avatar?.Push(pose);
        }
    }

    private void HandleNpcs(PacketReader reader)
    {
        var samples = NpcFrame.Read(reader);
        if (Phase == ClientPhase.Playing)
        {
            _npcs.Receive(samples);
        }
    }

    /// <summary>Host value of <paramref name="key"/> with our not-yet-acknowledged edits replayed on top.</summary>
    private JToken? TargetValue(string key)
    {
        var value = _synced[key];
        JToken? predicted = null;
        foreach (var (_, patch) in _pending)
        {
            if (patch[key] is not JObject sub)
            {
                continue;
            }

            var conflicts = 0;
            predicted = JsonPatch.Apply(predicted ?? value?.DeepClone(), sub, key, WorldRules.Host, force: true, ref conflicts);
        }

        return key == WorldKeys.Wallet ? FloorWallet(predicted) ?? value : predicted ?? value;
    }

    /// <summary>
    /// A purchase racing the host's own spending can predict a negative wallet. The game clamps the wallet at
    /// zero, so restoring the negative prediction would settle at 0 and its re-capture would send a phantom
    /// income; the prediction is floored instead (the host's answer replaces it either way).
    /// </summary>
    private static JToken? FloorWallet(JToken? predicted) =>
        WorldCanon.IsNumber(predicted) && (double)predicted! < 0d ? new JValue(0d) : predicted;

    /// <summary>Tests: captures <paramref name="keys"/> now and sends what changed, without the debounce.</summary>
    public bool SendKeysNowForTest(IEnumerable<string> keys)
    {
        var patch = _baselined ? _replica.FlushBeforeCommand(keys) : null;
        if (patch != null)
        {
            SendPatch(patch);
        }

        return patch != null;
    }

    private void SendPatch(JObject patch) => SendPatch(patch, uploadInventory: true);

    private void SendPatch(JObject patch, bool uploadInventory)
    {
        var seq = ++_nextSeq;
        SentPatchCount++;
        _pending.Add((seq, patch));
        RememberInventory(seq, patch);
        _peer?.Send(new PacketWriter(PacketKind.WorldPatch).Int(seq).Long(Version).Blob(patch.ToString(Newtonsoft.Json.Formatting.None)));
        if (uploadInventory)
        {
            SendInventory(force: false);
        }
    }

    /// <summary>A hardware patch may move items between the world and the inventory; keep what the inventory was before it.</summary>
    private void RememberInventory(int seq, JObject patch)
    {
        var before = _replica.InventoryBeforeCapture;
        var after = _replica.Shown?[WorldKeys.Inventory];
        if (patch[WorldKeys.Hardware] == null || before == null || after == null || JToken.DeepEquals(before, after))
        {
            return;
        }

        _inventoryAtPatch[seq] = (before.DeepClone(), after.DeepClone());
    }

    /// <summary>A forced upload (leaving) captures the inventory fresh; the replica only refreshes it when a flush runs.</summary>
    private void SendInventory(bool force)
    {
        if (_peer == null || !_peer.IsOpen || Phase != ClientPhase.Playing)
        {
            return;
        }

        var inventory = force ? CaptureInventory() : _replica.Shown?[WorldKeys.Inventory];
        if (inventory == null)
        {
            return;
        }

        var text = inventory.ToString(Newtonsoft.Json.Formatting.None);
        if (!force && text == _lastInventory)
        {
            return;
        }

        _lastInventory = text;
        _peer.Send(new PacketWriter(PacketKind.InventoryStore).Blob(text));
        Plugin.Log.LogInfo($"inventory uploaded ({JsonPatch.Hash(inventory)}{(force ? ", final" : string.Empty)})");
    }

    private JToken? CaptureInventory()
    {
        if (!GameWorld.IsReady || GameWorld.IsRestoring)
        {
            return _replica.Shown?[WorldKeys.Inventory];
        }

        return GameWorld.CaptureKeys(new[] { WorldKeys.Inventory })[WorldKeys.Inventory];
    }

    private void AddPlayer(int id, string name, bool announce)
    {
        if (_players.ContainsKey(id) || id == PlayerId)
        {
            return;
        }

        _players[id] = new RemotePlayer { Id = id, Name = name, Joined = true, Avatar = RemoteAvatar.Create(id, name) };
        if (announce)
        {
            MpSession.Instance!.PostSystemMessage($"{name} joined");
        }
    }

    private void RemovePlayer(int id)
    {
        if (!_players.TryGetValue(id, out var player))
        {
            return;
        }

        _players.Remove(id);
        DestroyAvatar(player);
        MpSession.Instance!.PostSystemMessage($"{player.Name} left");
    }

    private void Close(string reason)
    {
        if (Phase == ClientPhase.Closed)
        {
            return;
        }

        Plugin.Log.LogWarning($"session closed: {reason}");
        LastPhaseBeforeClose = Phase;
        Status = reason;
        Dispose();
        MpSession.Instance!.OnClientClosed(reason);
    }

    private static void DestroyAvatar(RemotePlayer player)
    {
        if (player.Avatar != null)
        {
            UnityEngine.Object.Destroy(player.Avatar.gameObject);
        }
    }

    /// <summary>IP literals use their own family; host names get a dual-stack socket so IPv6-only names resolve too.</summary>
    private static TcpClient CreateClient(string address)
    {
        if (System.Net.IPAddress.TryParse(address, out var ip))
        {
            return new TcpClient(ip.AddressFamily);
        }

        try
        {
            var dual = new TcpClient(AddressFamily.InterNetworkV6);
            dual.Client.DualMode = true;
            return dual;
        }
        catch (Exception ex) when (ex is SocketException or NotSupportedException)
        {
            return new TcpClient(AddressFamily.InterNetwork);
        }
    }
}
