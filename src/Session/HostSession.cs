using System;
using System.Collections.Generic;
using System.Linq;
using AissMultiplayer.Commands;
using AissMultiplayer.Merge;
using AissMultiplayer.Net;
using AissMultiplayer.Npc;
using AissMultiplayer.Players;
using AissMultiplayer.World;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace AissMultiplayer.Session;

/// <summary>
/// Owns the authoritative world document. Every change, from the host's own scene or from a
/// guest's patch, is merged into it and the changed top-level fields are broadcast.
/// </summary>
internal sealed class HostSession : IDisposable
{
    private const int HostPlayerId = 0;
    private const float SimulationCommitSeconds = 5f;
    private const float PoseSeconds = 0.05f;
    private const float LiveSeconds = 0.2f;
    private const float NpcSeconds = 0.1f;

    /// <summary>Changes that only touch host simulation state go out at most this often, together with the hash check.</summary>
    private const float SoftBroadcastSeconds = 10f;
    private const float PingSeconds = 2f;

    /// <summary>One slice of the host's change sweep (see <see cref="SweepPlanner"/>) every this many seconds while guests are connected.</summary>
    private const float SweepSliceSeconds = 0.5f;
    /// <summary>Generous because a guest's main thread can stall for many seconds while it loads the world under Wine.</summary>
    private const double SilenceTimeoutSeconds = 45.0;
    private const double HandshakeTimeoutSeconds = 10.0;
    private const int HandshakeFrameBytes = 16 * 1024;
    private const int MaxUnjoined = 4;

    private readonly NetListener _listener;
    private readonly LocalReplica _replica;
    private readonly Dictionary<int, RemotePlayer> _players = new();
    private readonly HashSet<string> _softPending = new(StringComparer.Ordinal);
    private readonly CommandRouter _router = new();
    private int _nextPlayerId = 1;

    /// <summary>The simulation commit as atomic slices: each group is captured and committed in the same frame.</summary>
    private readonly SimulationSlices _simulation = new(SimulationCommitSeconds);

    /// <summary>Provisional consumptions for guests (sign permits) refunded unless the guest uses them.</summary>
    private readonly LeaseBook _leases = new();

    /// <summary>A sign permit a guest asked for stays provisional this long before it is refunded.</summary>
    private const float LeaseSeconds = 600f;
    private float _nextPose;
    private float _nextLive;
    private float _nextNpc;
    private float _nextSoft;
    private float _nextPing;
    private float _nextSweep;

    /// <summary>The simulation commit already captures these every few seconds; the sweep skips them.</summary>
    private static readonly HashSet<string> SweepExcluded = new(WorldOwners.SimulationParticipants, StringComparer.Ordinal);

    public JObject World { get; private set; }
    public long Version { get; private set; }
    public IReadOnlyCollection<RemotePlayer> Players => _players.Values;
    public int Rejections { get; private set; }

    /// <summary>Guest patches refused as a whole (overdrawn wallet, a purchase or hardware edit that conflicted).</summary>
    public int PatchRejections { get; private set; }
    public CommandRouter Commands => _router;

    /// <summary>Host inventories put back after the host lost a race for the same item.</summary>
    public int InventoryRollbacks { get; private set; }
    public int RejectedJoins { get; private set; }
    public int JoinedCount => _players.Values.Count(p => p.Joined);

    public LeaseBook Leases => _leases;

    /// <summary>Simulation slices committed (each capture and its commit in one frame).</summary>
    public int SimulationSlicesCommitted { get; private set; }

    /// <summary>Simulation slices captured (and committed when they changed anything), each in one frame.</summary>
    public int SimulationSlicesRun { get; private set; }

    public HostSession(int port, LocalReplica replica)
    {
        _replica = replica;
        _replica.Reset();
        if (!_replica.TryBaseline())
        {
            throw new InvalidOperationException("the world is not loaded yet");
        }

        World = (JObject)_replica.Shown!.DeepClone();
        _simulation.SetGroups(SimulationSlices.Build(
            WorldOwners.SimulationParticipants.Select(id => (id, (IEnumerable<string>)WorldOwners.KeysOf(new[] { id }))), WorldOwners.DataOnlyKeys));
        CommandRouter.PlayerPosition = AvatarPosition;
        _listener = new NetListener(port);
        Plugin.Log.LogInfo($"hosting on port {port}");
    }

    public void Tick()
    {
        AcceptPending();
        foreach (var player in _players.Values.ToList())
        {
            Drain(player);
        }

        FrameTrace.Mark("receive");

        var now = Time.realtimeSinceStartup;

        // With nobody in the world there is nothing to keep in sync; the next join re-captures.
        if (JoinedCount == 0)
        {
            _simulation.Reset(now);

            // A guest edit committed right before its player left still restores (the next join's baseline would
            // otherwise capture the scene without it and lose it); otherwise only a running job finishes.
            if (_replica.PendingKeys.Count > 0)
            {
                _replica.Tick(Target, CommitHost);
            }
            else
            {
                _replica.TickHardwareJob();
            }

            return;
        }

        var local = _replica.TryFlush();
        if (local != null)
        {
            CommitHost(local);
        }

        FrameTrace.Mark("flush");

        // One simulation slice per frame, captured and committed together: nothing can change the scene, the world or
        // the replica between the two, so no guest edit or command effect is overwritten by an older capture.
        var group = _simulation.Next(now);
        if (group != null)
        {
            var simulation = _replica.FlushSimulationGroup(group);
            SimulationSlicesRun++;

            // Traced apart (the group's id names its capture and diff), so a slow simulation frame shows which part cost.
            FrameTrace.Mark(group.Id);
            if (simulation != null)
            {
                CommitHost(simulation);
                SimulationSlicesCommitted++;
            }

            FrameTrace.Mark("simulation-commit");
        }

        ExpireLeases(now);

        // Host edits no hook reports (company name, sign permits, OEM retail, minigame state) reach guests too.
        if (now >= _nextSweep && local == null && group == null && !_replica.IsSettling)
        {
            _nextSweep = now + SweepSliceSeconds;
            var swept = _replica.SweepNext(SweepExcluded);
            if (swept != null)
            {
                CommitHost(swept);
            }

            FrameTrace.Mark("sweep");
        }

        _replica.Tick(Target, CommitHost);
        FrameTrace.Mark("replica");
        _router.Tick(CommandBlocker, FinishCommand, NotifyQueued);
        FrameTrace.Mark("commands");
        SendPeriodic(now);
        FrameTrace.Mark("periodic");
    }

    /// <summary>
    /// Guest changes committed to the world but not yet restored into the host's scene (a guest purchase
    /// waiting for the host's free hands); the host must not spend that money a second time.
    /// </summary>
    public double PendingRemoteWallet()
    {
        var world = World[WorldKeys.Wallet];
        var shown = _replica.Shown?[WorldKeys.Wallet];
        return WorldCanon.IsNumber(world) && WorldCanon.IsNumber(shown) ? (double)world! - (double)shown! : 0d;
    }

    public string WorldHash() => SharedDoc.SharedHash(World);

    /// <summary>Commits the simulation now and sends every held-back change (tests pin comparisons to the version this produces).</summary>
    public void CommitSimulationNow()
    {
        foreach (var group in _simulation.Groups)
        {
            var simulation = _replica.FlushSimulationGroup(group);
            if (simulation != null)
            {
                CommitHost(simulation);
            }
        }

        FlushSoftUpdates();
    }

    private Vector3? AvatarPosition(int playerId)
    {
        if (!_players.TryGetValue(playerId, out var player) || player.Avatar == null)
        {
            return null;
        }

        Vector3 position = player.Avatar.transform.position;
        return position;
    }

    /// <summary>Test hook: starts a new simulation cycle at once (one slice per frame follows) unless one is running.</summary>
    /// <summary>Tests: captures and commits <paramref name="keys"/> of the host's scene now, without the debounce.</summary>
    public bool CommitKeysNowForTest(IEnumerable<string> keys)
    {
        var patch = _replica.CaptureNow(keys);
        if (patch != null)
        {
            CommitHost(patch);
        }

        FlushSoftUpdates();
        return patch != null;
    }

    public void StartSimulationCycleNow()
    {
        if (!_simulation.InCycle)
        {
            _simulation.Reset(0f);
        }
    }

    private void ExpireLeases(float now)
    {
        if (_leases.OpenCount > 0 && _leases.Expire(now).Count > 0)
        {
            CommitRefunds("expired");
        }
    }

    /// <summary>A refunded lease changed the host scene (a permit given back): captured and sent to everyone at once.</summary>
    private void CommitRefunds(string why)
    {
        var patch = _replica.CaptureNow(new[] { "StorefrontSignEditPermits" });
        Commit(patch ?? new JObject(), HostPlayerId, 0, broadcastAll: true);
        MpSession.Instance?.PostSystemMessage($"an unused sign permit was given back ({why})");
    }

    /// <summary>Sends held-back simulation changes now, so a version number always describes the whole world.</summary>
    public void FlushSoftUpdates()
    {
        if (_softPending.Count == 0)
        {
            return;
        }

        BroadcastUpdate(HostPlayerId, 0, _softPending.ToList());
    }

    public void Broadcast(PacketWriter packet, int exceptPlayerId = -1)
    {
        var frame = packet.ToArray();
        foreach (var player in _players.Values)
        {
            if (player.Joined && player.Id != exceptPlayerId)
            {
                player.Peer?.Send(frame);
            }
        }
    }

    public void Dispose() => Close("host stopped");

    /// <summary>Every guest is told why the session ends (shown in their game) before the connection closes.</summary>
    public void Close(string reason)
    {
        foreach (var player in _players.Values)
        {
            if (player.Joined)
            {
                player.Peer?.Send(new PacketWriter(PacketKind.Goodbye).Str(reason));
                player.Peer?.CloseAfterSend($"host left: {reason}");
            }
            else
            {
                player.Peer?.Close("host stopped");
            }

            DestroyAvatar(player);
        }

        _players.Clear();
        _listener.Dispose();
    }

    /// <summary>Why a command depending on <paramref name="keys"/> cannot run yet (null: it can); null keys means any pending change.</summary>
    private string? CommandBlocker(IReadOnlyCollection<string>? keys)
    {
        var pending = _replica.PendingKeys;
        var waiting = CommandQueue.Blocking(keys, pending.ToList(), _replica.SettlingKeys.ToList());
        if (waiting == null)
        {
            return null;
        }

        return PlayerBusy.IsBusy() && pending.Contains(waiting) ? $"{waiting} waits until the host's hands are free" : $"{waiting} is being applied";
    }

    private void NotifyQueued(PendingCommand command, string reason)
    {
        if (_players.TryGetValue(command.PlayerId, out var player))
        {
            player.Peer?.Send(new PacketWriter(PacketKind.CommandQueued).Int(command.Seq).Str(reason));
        }
    }

    private void AcceptPending()
    {
        while (_listener.TryAccept(out var client))
        {
            if (_players.Values.Count(p => !p.Joined) >= MaxUnjoined)
            {
                Plugin.Log.LogWarning($"refused a connection from {client.Client.RemoteEndPoint}: {MaxUnjoined} connections are still in the handshake");
                client.Close();
                continue;
            }

            var id = _nextPlayerId++;
            var peer = new NetPeer(id, client, HandshakeFrameBytes);
            _players[id] = new RemotePlayer { Id = id, Name = $"guest{id}", Peer = peer };
            Plugin.Log.LogInfo($"connection {id} from {peer.RemoteAddress}");
        }
    }

    private void Drain(RemotePlayer player)
    {
        var peer = player.Peer!;
        // Read before draining: the reader enqueues its last frames before it marks the peer closed.
        var closed = !peer.IsOpen;
        while (peer.TryReceive(out var frame))
        {
            try
            {
                Handle(player, new PacketReader(frame));
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError($"bad packet from {player.Name}: {ex}");
                peer.Close("protocol error");
            }

            if (!_players.ContainsKey(player.Id))
            {
                return;
            }
        }

        if (peer.IsOpen && peer.SecondsSinceReceive > SilenceTimeoutSeconds)
        {
            peer.Close($"no traffic for {SilenceTimeoutSeconds:0} s");
        }

        if (peer.IsOpen && !player.Joined && peer.SecondsOpen > HandshakeTimeoutSeconds)
        {
            peer.Close($"no handshake within {HandshakeTimeoutSeconds:0} s");
        }

        if (closed)
        {
            Remove(player, peer.CloseReason);
        }
    }

    private static void StoreInventory(RemotePlayer player, JToken inventory)
    {
        InventoryVault.Put(player.Name, inventory);
        Plugin.Log.LogInfo($"stored the inventory of {player.Name} ({JsonPatch.Hash(inventory)})");
    }

    private void Handle(RemotePlayer player, PacketReader reader)
    {
        if (!player.Joined && reader.Kind != PacketKind.Hello)
        {
            return;
        }

        switch (reader.Kind)
        {
            case PacketKind.Hello:
                HandleHello(player, reader);
                return;
            case PacketKind.PlayerPose:
                HandlePose(player, reader);
                return;
            case PacketKind.WorldPatch:
                HandlePatch(player, reader);
                return;
            case PacketKind.InventoryStore:
                StoreInventory(player, JToken.Parse(reader.Blob()));
                return;
            case PacketKind.Chat:
                HandleChat(player, reader.Str());
                return;
            case PacketKind.Pong:
                player.PingMs = (float)TimeSpan.FromTicks(DateTime.UtcNow.Ticks - reader.Long()).TotalMilliseconds;
                return;
            case PacketKind.ResyncRequest:
                Plugin.Log.LogWarning($"{player.Name} requested a resync");
                SendResync(player);
                return;
            case PacketKind.TestSignal:
                Testing.TestLink.Receive(reader.Str());
                return;
            case PacketKind.Command:
                HandleCommand(player, reader);
                return;
        }
    }

    /// <summary>
    /// The shared wallet a guest purchase would leave, including what the host spent (or earned) in its
    /// scene since its last capture: the host may have bought something in the same moment, not flushed yet.
    /// </summary>
    private JToken? EffectiveWallet(List<(string Key, JToken After)> merged)
    {
        var wallet = merged.Where(m => m.Key == WorldKeys.Wallet).Select(m => m.After).FirstOrDefault() ?? World[WorldKeys.Wallet];
        var scene = AIStartupSimulator.DataCenter.Interaction.MiningOperationController.Instance;
        var shown = _replica.Shown?[WorldKeys.Wallet];
        if (!WorldCanon.IsNumber(wallet) || scene == null || !WorldCanon.IsNumber(shown))
        {
            return wallet;
        }

        return new JValue((double)wallet! + (scene.PreciseWalletBalance - (double)shown!));
    }

    private void HandleCommand(RemotePlayer player, PacketReader reader)
    {
        var seq = reader.Int();
        var verb = reader.Str();
        var args = JObject.Parse(reader.Blob());
        var refusal = _router.TryEnqueue(new PendingCommand { PlayerId = player.Id, Seq = seq, Verb = verb, Args = args, ReceivedAt = Time.realtimeSinceStartup });
        if (refusal != null)
        {
            Plugin.Log.LogWarning($"command {verb} from {player.Name} refused: {refusal}");
            SendResult(player.Id, seq, false, refusal);
        }
    }

    /// <summary>The command's effect is captured and broadcast at once (even host-only fields), then the guest gets the outcome.</summary>
    private void FinishCommand(PendingCommand command, CommandOutcome outcome)
    {
        if (outcome.Ok && (outcome.Keys.Count > 0 || outcome.Patch != null))
        {
            var patch = (outcome.Keys.Count > 0 ? _replica.CaptureNow(outcome.Keys) : null) ?? new JObject();
            if (outcome.Patch != null)
            {
                // The handler's own change (a spawned box) as a patch: folded into the replica without a scene capture.
                _replica.AbsorbSynthetic(outcome.Patch);
                foreach (var property in outcome.Patch.Properties())
                {
                    patch[property.Name] = property.Value.DeepClone();
                }
            }

            Commit(patch, HostPlayerId, 0, broadcastAll: true);
            if (outcome.Patch?[WorldKeys.Hardware] != null)
            {
                // A spawned box is described where it was spawned; once it has fallen to rest its pose is captured and
                // committed like any box the host dropped, so no side keeps it in mid-air.
                _replica.ScheduleHardwareFollowUp();
            }

            BroadcastUpdate(HostPlayerId, 0, outcome.Keys.Concat(outcome.Patch?.Properties().Select(p => p.Name) ?? Enumerable.Empty<string>()).Where(k => World[k] != null));
        }

        if (outcome.Ok && outcome.Lease != null)
        {
            _leases.Add(new CommandLease
            {
                PlayerId = command.PlayerId, Seq = command.Seq, Verb = command.Verb, ConfirmKeys = outcome.Lease.ConfirmKeys,
                Refund = outcome.Lease.Refund, ExpiresAt = Time.realtimeSinceStartup + LeaseSeconds,
            });
        }

        if (outcome.ReleaseVerb != null && _leases.Release(command.PlayerId, outcome.ReleaseVerb).Count > 0)
        {
            CommitRefunds("released unused");
        }

        SendResult(command.PlayerId, command.Seq, outcome.Ok, outcome.Message);
    }

    private void SendResult(int playerId, int seq, bool ok, string message)
    {
        if (!_players.TryGetValue(playerId, out var player))
        {
            return;
        }

        player.Peer?.Send(new PacketWriter(PacketKind.CommandResult).Int(seq).Bool(ok).Str(message).Long(Version));
    }

    private void HandleHello(RemotePlayer player, PacketReader reader)
    {
        // The welcome builds and sends the whole world: a join frame, reported apart from normal play.
        SyncCost.MarkJoinFrame();
        var protocol = reader.Int();
        var name = Sanitize(reader.Str());
        if (protocol == MpConfig.ProtocolVersion)
        {
            ReplaceStaleConnection(player, name);
        }

        var reason = ValidateJoin(protocol, name);
        if (reason != null)
        {
            player.Peer!.Send(new PacketWriter(PacketKind.Reject).Str(reason));
            player.Peer.CloseAfterSend(reason);
            _players.Remove(player.Id);
            RejectedJoins++;
            Plugin.Log.LogWarning($"rejected {name}: {reason}");
            return;
        }

        RefreshWorldForJoin();
        player.Name = name;
        player.Joined = true;
        player.Peer!.LiftFrameLimit();
        player.Avatar = RemoteAvatar.Create(player.Id, name);
        SendWelcome(player);
        Broadcast(new PacketWriter(PacketKind.PlayerJoined).Int(player.Id).Str(name), player.Id);
        MpSession.Instance!.PostSystemMessage($"{name} joined");
    }

    /// <summary>A reconnect from the same address under the same name replaces a half-open old connection instead of being refused.</summary>
    private void ReplaceStaleConnection(RemotePlayer player, string name)
    {
        var stale = _players.Values.FirstOrDefault(p => p.Joined && p.Id != player.Id && p.Name == name && p.Peer?.RemoteIp == player.Peer?.RemoteIp);
        if (stale == null)
        {
            return;
        }

        stale.Peer?.Close("replaced by a new connection");
        Remove(stale, "reconnected");
    }

    /// <summary>The world was not kept current while nobody was connected; a joining guest gets a fresh capture.</summary>
    private void RefreshWorldForJoin()
    {
        if (JoinedCount == 0)
        {
            // Committed guest values still waiting for the host's scene (busy hands) stay the world's and restore later.
            var waiting = _replica.PendingKeys.Where(k => World[k] != null).ToDictionary(k => k, k => World[k]!.DeepClone());
            World = _replica.Rebase();
            foreach (var pair in waiting)
            {
                World[pair.Key] = pair.Value;
            }

            Version++;
            _softPending.Clear();
            return;
        }

        var all = _replica.FlushAll();
        if (all != null)
        {
            CommitHost(all);
        }

        FlushSoftUpdates();
    }

    private string? ValidateJoin(int protocol, string name)
    {
        if (protocol != MpConfig.ProtocolVersion)
        {
            return $"protocol mismatch (host {MpConfig.ProtocolVersion}, you {protocol}) - install the same mod version";
        }

        if (_players.Values.Count(p => p.Joined) + 1 >= Plugin.Settings.MaxPlayers.Value)
        {
            return "server is full";
        }

        var taken = name == Plugin.Settings.Name || _players.Values.Any(p => p.Joined && p.Name == name);
        return taken ? "that player name is already in use" : null;
    }

    private void SendWelcome(RemotePlayer player)
    {
        var world = BuildGuestWorld(player);
        var welcome = new PacketWriter(PacketKind.Welcome).Int(player.Id).Long(Version).Blob(world.ToString(Newtonsoft.Json.Formatting.None));
        var others = _players.Values.Where(p => p.Joined && p.Id != player.Id).ToList();
        welcome.Int(others.Count + 1).Int(HostPlayerId).Str(Plugin.Settings.Name);
        foreach (var other in others)
        {
            welcome.Int(other.Id).Str(other.Name);
        }

        player.Peer!.Send(welcome);
        Plugin.Log.LogInfo($"welcomed {player.Name} as player {player.Id} at world version {Version}");
    }

    /// <summary>The guest gets the shared world plus their own stored inventory and a spawn next to the host.</summary>
    private JObject BuildGuestWorld(RemotePlayer player)
    {
        var world = (JObject)World.DeepClone();
        world[WorldKeys.Inventory] = InventoryVault.Get(player.Name) ?? JObject.Parse(UnityEngine.JsonUtility.ToJson(new AIStartupSimulator.DataCenter.Runtime.Systems.PlayerInventorySaveData()));
        var pose = PlayerPose.CaptureLocal();
        if (pose == null)
        {
            return world;
        }

        var spawn = pose.Value.Position + Quaternion.Euler(0f, pose.Value.Yaw, 0f) * new Vector3(0.9f * player.Id, 0f, 1.2f);
        world["HasPlayerTransform"] = true;
        world["PlayerPosition"] = new JObject { ["x"] = spawn.x, ["y"] = spawn.y, ["z"] = spawn.z };
        var rotation = Quaternion.Euler(0f, pose.Value.Yaw + 180f, 0f);
        world["PlayerRotation"] = new JObject { ["x"] = rotation.x, ["y"] = rotation.y, ["z"] = rotation.z, ["w"] = rotation.w };
        return world;
    }

    private void HandlePose(RemotePlayer player, PacketReader reader)
    {
        var pose = PlayerPose.Read(reader);
        player.Avatar?.Push(pose);
        Broadcast(pose.WriteTo(new PacketWriter(PacketKind.PlayerPose).Int(player.Id)), player.Id);
    }

    private void HandlePatch(RemotePlayer player, PacketReader reader)
    {
        var seq = reader.Int();
        reader.Long();
        var patch = JObject.Parse(reader.Blob());
        if (seq <= player.LastAppliedSeq)
        {
            return;
        }

        player.LastAppliedSeq = seq;
        Commit(patch, player.Id, seq);
    }

    private JToken? Target(string key) => World[key];

    private void CommitHost(JObject patch) => Commit(patch, HostPlayerId, 0);

    /// <summary>
    /// Merges a patch into the authoritative world key by key. Conflicting fields keep the host's
    /// value (guest patches) or take the host scene's value (host patches); everything else merges.
    /// A guest purchase or hardware edit that cannot merge cleanly is refused whole (see
    /// <see cref="PurchaseCheck"/>). A guest always gets an update for the keys it touched, which
    /// also acknowledges the patch.
    /// </summary>
    private void Commit(JObject patch, int origin, int seq, bool broadcastAll = false)
    {
        var fromHost = origin == HostPlayerId;
        if (patch[FacilityXp.Level] != null || patch[FacilityXp.Xp] != null)
        {
            // Level and XP merge as one total (both players levelling up at once is no conflict).
            FacilityXp.Rewrite(patch, World, AIStartupSimulator.DataCenter.Runtime.Systems.FacilityProgressionBalance.GetNextLevelXp,
                AIStartupSimulator.DataCenter.Runtime.Systems.DemoContentPolicy.IsEnabled ? 10 : int.MaxValue);
        }

        var merged = new List<(string Key, JToken After)>();
        var conflicted = new List<string>();
        var raced = new List<string>();
        foreach (var property in patch.Properties().Where(p => WorldKeys.IsShared(p.Name)))
        {
            var key = property.Name;
            var conflicts = 0;
            JsonPatch.ResetRaces();
            merged.Add((key, JsonPatch.Apply(World[key]?.DeepClone(), (JObject)property.Value, key, WorldRules.Host, fromHost, ref conflicts)));
            if (conflicts > 0)
            {
                conflicted.Add(key);
            }

            if (JsonPatch.SameValueRaces > 0)
            {
                raced.Add(key);
            }
        }

        if (!fromHost)
        {
            FrameTrace.Mark("merge");
        }

        // The host's own hardware edit lost a race (a guest took the same item first, already committed): like a refused
        // guest patch, none of it merges; the host's scene goes back to the world and its inventory change is undone.
        var hostHardwareLost = fromHost && conflicted.Contains(WorldKeys.Hardware);
        if (hostHardwareLost)
        {
            merged.RemoveAll(m => m.Key == WorldKeys.Hardware);
        }

        var refusal = fromHost ? null : PurchaseCheck.RejectReason(patch, EffectiveWallet(merged), conflicted, raced);
        if (refusal != null)
        {
            RefusePatch(origin, seq, merged.Select(m => m.Key).ToList(), refusal);
            return;
        }

        var changed = new List<string>();
        var urgent = new List<string>();
        foreach (var (key, after) in merged)
        {
            var before = World[key];
            if (WorldCanon.Equal(before, after, key, WorldRules.Host))
            {
                continue;
            }

            World[key] = after;
            changed.Add(key);
            if (!WorldCanon.Equal(before, after, key, WorldRules.Guest))
            {
                urgent.Add(key);
            }
        }

        Version += changed.Count > 0 ? 1 : 0;
        ReportConflicts(origin, seq, conflicted);
        if (hostHardwareLost)
        {
            UndoHostHardwareEdit();
        }

        _softPending.UnionWith(changed.Except(urgent));
        if (!fromHost || urgent.Count > 0 || (broadcastAll && changed.Count > 0))
        {
            BroadcastUpdate(origin, seq, urgent.Concat(conflicted).Concat(fromHost && !broadcastAll ? Array.Empty<string>() : changed));
        }

        if (!fromHost)
        {
            FrameTrace.Mark("broadcast");

            // A sign permit the host consumed for this player is final once their design reaches the world.
            _leases.Confirm(origin, merged.Select(m => m.Key));
        }

        if (!fromHost && changed.Count > 0)
        {
            // A layout edit's pre-restore capture and job plan cost more than receiving and merging it: they run on the
            // next frame, so the two never share one (commands touching these keys wait for them as pending meanwhile).
            _replica.Push(Target, changed, CommitHost, applyNow: !changed.Contains(WorldKeys.Hardware));
        }
    }

    /// <summary>Nothing of the patch is applied; the guest gets the host's values back (and the patch acknowledged), so its scene reverts.</summary>
    private void RefusePatch(int origin, int seq, List<string> keys, string reason)
    {
        Rejections++;
        PatchRejections++;
        var who = _players.TryGetValue(origin, out var player) ? player.Name : $"player {origin}";
        Plugin.Log.LogWarning($"refused the edit from {who} (seq {seq}, keys [{string.Join(",", keys)}]): {reason}");
        player?.Peer?.Send(new PacketWriter(PacketKind.PatchRefused).Int(seq).Str($"edit refused: {reason}"));
        BroadcastUpdate(origin, seq, keys.Where(k => World[k] != null));
    }

    /// <summary>
    /// The host's own hardware edit lost a race and was not merged: only that capture's own inventory change is undone,
    /// on top of whatever the host did since (three-way, <see cref="InventoryRevert"/>, as a refused guest patch), and the
    /// host's scene is restored to the world's layout, so an item another player took first exists exactly once and
    /// nothing else the capture moved is lost (it goes back where the world has it). The host is told.
    /// </summary>
    private void UndoHostHardwareEdit()
    {
        HostHardwareRefusals++;
        var before = _replica.InventoryBeforeCapture;
        var after = _replica.Shown?[WorldKeys.Inventory];
        var current = before != null && after != null && !JToken.DeepEquals(before, after) ? GameWorld.CaptureKeys(new[] { WorldKeys.Inventory })[WorldKeys.Inventory] : null;
        if (current != null)
        {
            var reverted = InventoryRevert.Revert(current, before!, after!, out var conflicts);
            bool loaded;
            using (GameWorld.RestoringScope())
            {
                // Its change signals are ours (no hardware moved): the layout is not captured again for them.
                loaded = !JToken.DeepEquals(reverted, current) && GameWorld.LoadInventorySlots(reverted);
            }

            if (loaded)
            {
                InventoryRollbacks++;
                _replica.MarkDirty(hardware: false);
            }

            Plugin.Log.LogWarning($"host hardware edit conflicted with an earlier guest edit: host inventory change undone ({JsonPatch.Hash(current)} -> {JsonPatch.Hash(reverted)}, {conflicts} conflict(s))");
        }
        else
        {
            Plugin.Log.LogWarning("host hardware edit conflicted with an earlier guest edit: not merged, the scene is restored to the world");
        }

        MpSession.Instance?.PostSystemMessage("Another player moved that hardware first: your last hardware change was undone.");
        // From the next frame: this frame already paid the capture that conflicted.
        _replica.Push(Target, new[] { WorldKeys.Hardware }, CommitHost, applyNow: false);
    }

    /// <summary>Host hardware captures that conflicted with an earlier guest edit and were undone instead of merged.</summary>
    public int HostHardwareRefusals { get; private set; }

    /// <summary>Guest patches merged with some fields kept at the host's value (each guest was told).</summary>
    public int ConflictNotices { get; private set; }

    private void ReportConflicts(int origin, int seq, List<string> conflicted)
    {
        if (conflicted.Count == 0)
        {
            return;
        }

        var who = origin == HostPlayerId ? "host scene" : _players.TryGetValue(origin, out var player) ? player.Name : $"player {origin}";
        Rejections += origin == HostPlayerId ? 0 : 1;
        Plugin.Log.LogWarning($"edit from {who} conflicted in [{string.Join(",", conflicted)}]; {(origin == HostPlayerId ? "host scene values" : "host values")} kept for those fields");
        if (origin != HostPlayerId)
        {
            // The guest's scene reverts those fields with the update that follows; it is told so, not left guessing.
            ConflictNotices++;
            (_players.TryGetValue(origin, out var guest) ? guest : null)?.Peer?.Send(new PacketWriter(PacketKind.PatchConflict).Int(seq).Str(string.Join(",", conflicted)));
        }
    }

    /// <summary>Changed keys plus every held-back simulation key, so the announced version is complete.</summary>
    private void BroadcastUpdate(int origin, int seq, IEnumerable<string> keys)
    {
        var all = new HashSet<string>(keys, StringComparer.Ordinal);
        all.UnionWith(_softPending);
        _softPending.Clear();
        var update = new PacketWriter(PacketKind.WorldUpdate).Long(Version).Int(origin).Int(seq)
            .Blob(SharedDoc.Pick(World, all).ToString(Newtonsoft.Json.Formatting.None));
        Broadcast(update);
    }

    private void SendResync(RemotePlayer player)
    {
        var shared = (JObject)World.DeepClone();
        player.Peer?.Send(new PacketWriter(PacketKind.WorldResync).Long(Version).Int(player.LastAppliedSeq).Blob(shared.ToString(Newtonsoft.Json.Formatting.None)));
    }

    public void SendTestSignal(string text) => Broadcast(new PacketWriter(PacketKind.TestSignal).Str(text));

    private void HandleChat(RemotePlayer player, string text)
    {
        var line = $"{player.Name}: {Truncate(text)}";
        MpSession.Instance!.PostChat(line);
        Broadcast(new PacketWriter(PacketKind.Chat).Str(line));
    }

    public void SendChat(string text)
    {
        var line = $"{Plugin.Settings.Name}: {Truncate(text)}";
        MpSession.Instance!.PostChat(line);
        Broadcast(new PacketWriter(PacketKind.Chat).Str(line));
    }

    private void SendPeriodic(float now)
    {
        if (now >= _nextPose)
        {
            _nextPose = now + PoseSeconds;
            var pose = PlayerPose.CaptureLocal();
            if (pose != null)
            {
                Broadcast(pose.Value.WriteTo(new PacketWriter(PacketKind.PlayerPose).Int(HostPlayerId)));
            }
        }

        if (now >= _nextLive)
        {
            _nextLive = now + LiveSeconds;
            var (day, hour, rate) = ClockMirror.SampleHost();
            var (phase, workday) = ClockMirror.SampleDay();
            Broadcast(new PacketWriter(PacketKind.Live).Int(day).Float(hour).Float(rate).Byte(phase).Int(workday));
        }

        if (now >= _nextNpc)
        {
            _nextNpc = now + NpcSeconds;
            Broadcast(NpcFrame.Capture());
        }

        if (now >= _nextSoft)
        {
            _nextSoft = now + SoftBroadcastSeconds;
            FlushSoftUpdates();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var hash = WorldHash();
            if (watch.Elapsed.TotalMilliseconds >= 4d)
            {
                Plugin.Log.LogInfo($"slow world hash: {watch.Elapsed.TotalMilliseconds:0.0} ms");
            }

            Broadcast(new PacketWriter(PacketKind.WorldHash).Long(Version).Str(hash));
        }

        if (now >= _nextPing)
        {
            _nextPing = now + PingSeconds;
            Broadcast(new PacketWriter(PacketKind.Ping).Long(DateTime.UtcNow.Ticks));
        }
    }

    private void Remove(RemotePlayer player, string reason)
    {
        _players.Remove(player.Id);
        DestroyAvatar(player);
        var purged = _router.Purge(player.Id);
        if (purged > 0)
        {
            Plugin.Log.LogWarning($"dropped {purged} waiting command(s) of {player.Name}, who left");
        }

        if (_leases.RemovePlayer(player.Id).Count > 0)
        {
            CommitRefunds($"{player.Name} left before using it");
        }

        if (!player.Joined)
        {
            return;
        }

        Broadcast(new PacketWriter(PacketKind.PlayerLeft).Int(player.Id));
        MpSession.Instance!.PostSystemMessage($"{player.Name} left ({reason})");
    }

    private static void DestroyAvatar(RemotePlayer player)
    {
        if (player.Avatar != null)
        {
            UnityEngine.Object.Destroy(player.Avatar.gameObject);
        }
    }

    private static string Sanitize(string name)
    {
        var trimmed = new string(name.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return string.IsNullOrEmpty(trimmed) ? "Player" : Truncate(trimmed, 24);
    }

    private static string Truncate(string text, int max = 200) => text.Length <= max ? text : text.Substring(0, max);
}
