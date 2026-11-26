using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace AissMultiplayer.World;

/// <summary>
/// Mirrors this machine's live scene into a JSON document. Local play produces patches against
/// <see cref="Shown"/>; remote state is pushed into the scene only for keys whose target moved
/// since it was last applied, and only while the player's hands are free.
/// </summary>
/// <remarks>
/// Restore decisions compare the new target with the last applied target, never with a local
/// re-capture: a lossy round trip (an opened box, physics settle) then cannot trigger the same
/// restore again and again.
/// </remarks>
internal sealed class LocalReplica
{
    private const float DirtyDebounceSeconds = 0.25f;
    private const float HardwareSettleSeconds = 0.6f;
    private const float FollowUpSeconds = 1.5f;
    private const float BusyRetrySeconds = 0.25f;

    /// <summary>Longest a hardware capture waits for boxes to come to rest; a box jittering forever must not block sync.</summary>
    private const float MotionWaitSeconds = 5f;

    /// <summary>The game raises registry and inventory change events up to a LateUpdate after a restore; those are ours, not the player's.</summary>
    private const int RestoreEchoFrames = 2;

    private readonly HashSet<string> _pendingKeys = new(StringComparer.Ordinal);
    private readonly HashSet<string> _dirtyPhysicalKeys = new(StringComparer.Ordinal);
    private readonly SweepPlanner _sweep = new();
    private bool _sweepDataOnlyDue;

    /// <summary>Fields of physical objects restored only while the player's hands are free (the restore may move what they hold).</summary>
    private static readonly HashSet<string> DeferredWhileBusy = BuildDeferredWhileBusy();
    private JObject _applied = new();
    private JObject? _settleValues;
    private bool _dirty;

    /// <summary>A change signal other than a hardware one arrived since the last flush (it needs a capture of its own).</summary>
    private bool _softFlagged;

    /// <summary>Frame of a guest's pre-restore capture whose restore runs on a later frame (-1: none), and what it covered.</summary>
    private int _capturedFrame = -1;
    private int _flagCount;
    private int _flagsAtCapture;
    private readonly HashSet<string> _capturedKeys = new(StringComparer.Ordinal);
    private bool _hardwareDirty = true;
    private bool _dirtyDuringSettle;
    private bool _hardwareDirtyDuringSettle;
    private float _dirtyAt;
    private float _followUpAt = -1f;

    /// <summary>The pending follow-up capture was requested by a signal during a job (its echo, covered by the settle capture).</summary>
    private bool _followUpFromJob;
    private float _settleUntil = -1f;

    /// <summary>Frame of the last restore; its settle re-capture runs on a later frame, never in the same one.</summary>
    private int _restoreFrame = -1;

    /// <summary>Frame in which deferred remote values arrived (<see cref="Push"/> with applyNow false); they restore from the next frame on.</summary>
    private int _pushFrame = -1;
    private float _motionWaitSince = -1f;
    private int _ignoreSignalsUntilFrame = -1;
    private bool _settlingIncremental;

    /// <summary>The remote hardware change being applied over frames (null: none), and repairs tried for the current target.</summary>
    private Hardware.Incremental.HardwareJob? _job;
    private int _repairAttempts;
    private bool _playerActedDuringJob;
    private int _jobEchoUntilFrame = -1;

    /// <summary>Per simulation group: its last serialised capture and the <see cref="Shown"/> tokens it produced (see <see cref="FlushSimulationGroup"/>).</summary>
    private readonly Dictionary<string, (string? Json, Dictionary<string, JToken?> Tokens)> _groupPrints = new(StringComparer.Ordinal);

    /// <summary>Repairs of an incremental hardware restore before the sliced full restore takes over.</summary>
    private const int MaxRepairs = 2;

    /// <summary>Last state the scene was known to be in; null until the first capture.</summary>
    public JObject? Shown { get; private set; }

    private const float SlowCaptureMs = 6f;

    private float _editCostMs;
    private float _pendingRetryAt = -1f;
    private bool _editOpen;

    /// <summary>Slowest single capture since the last <see cref="ResetMaxCapture"/> (tests measure windows with it).</summary>
    public float MaxCaptureMs { get; private set; }

    /// <summary>Most capture work of one frame since the last <see cref="ResetMaxCapture"/> (several captures can share a frame).</summary>
    public float MaxFrameCaptureMs { get; private set; }

    /// <summary>Captures since the last <see cref="ResetMaxCapture"/> during which a garbage collection ran.</summary>
    public int CapturesWithGc { get; private set; }

    /// <summary>
    /// Whole local cost of the last remote edit: pre-restore capture, restore and settle re-capture (and a
    /// repair restore if one ran), summed; <see cref="MaxEditCostMs"/> is the largest since the last reset.
    /// </summary>
    public float LastEditCostMs { get; private set; }
    public float MaxEditCostMs { get; private set; }

    /// <summary>Last capture that included the hardware layout (what a hardware edit costs the editing side).</summary>
    public float LastHardwareCaptureMs { get; private set; }

    /// <summary>
    /// Whole cost of the last remote edit that restored the hardware layout (pre-restore capture + restore + settle
    /// capture + a repair restore if one ran), and how many such edits closed. Later wallet-only edits do not
    /// replace it, unlike <see cref="LastEditCostMs"/>.
    /// </summary>
    public float LastHardwareEditCostMs { get; private set; }
    public int HardwareEditCount { get; private set; }
    private bool _editHadHardware;

    private int _frameOfCapture = -1;
    private float _frameCaptureMs;

    public void ResetMaxCapture()
    {
        MaxCaptureMs = 0f;
        MaxFrameCaptureMs = 0f;
        CapturesWithGc = 0;
        MaxEditCostMs = 0f;
    }

    /// <summary>Shared fields queued for the scene and not restored yet.</summary>
    public IReadOnlyCollection<string> PendingKeys => _pendingKeys;

    /// <summary>Fields restored and waiting for their settle re-capture, and the hardware layout while a job applies it.</summary>
    public IEnumerable<string> SettlingKeys =>
        (_settleValues?.Properties().Select(p => p.Name) ?? Enumerable.Empty<string>()).Concat(_job != null ? new[] { WorldKeys.Hardware } : Array.Empty<string>());

    /// <summary>True while a remote hardware change is being applied over several frames.</summary>
    public bool HardwareJobActive => _job != null;

    /// <summary>The running job (diagnostics and tests).</summary>
    public Hardware.Incremental.HardwareJob? HardwareJob => _job;

    /// <summary>
    /// Guest: restored fields the game normalised to something other than the host's value (its restore cannot hold
    /// that state), adopted as this side's view with a warning and a notice. Tests assert none outside hardware.
    /// </summary>
    public int LossyAdoptions { get; private set; }
    public string LastLossyAdoption { get; private set; } = "-";

    /// <summary>Hardware change signals during a job that the settle re-capture already covered (no second full capture).</summary>
    public int EchoCapturesSkipped { get; private set; }

    /// <summary>Hardware restores run as the game's monolithic full restore after join (each stalls the frame; tests assert none).</summary>
    public int MonolithicHardwareRestores { get; private set; }

    /// <summary>Full hardware restores run section by section over frames, behind a notice.</summary>
    public int SlicedFullHardwareRestores { get; private set; }

    /// <summary>Repair jobs (re-planned from the captured scene) after a failed step or a settle mismatch.</summary>
    public int HardwareRepairs { get; private set; }

    /// <summary>Hardware jobs finished, their worst frame and slowest commit (patch arrival to last step) since the last reset.</summary>
    public int HardwareJobs { get; private set; }
    public double MaxJobFrameMs { get; private set; }
    public float MaxJobCommitSeconds { get; private set; }
    public string LastJob { get; private set; } = "-";

    /// <summary>
    /// For a capture with the hardware layout: the inventory as it was when the layout was last captured, i.e. the
    /// inventory that matches the patch's base (null for captures without the layout). A refused or conflicting
    /// hardware edit rolls the inventory back to it.
    /// </summary>
    public JToken? InventoryBeforeCapture { get; private set; }

    /// <summary>
    /// The inventory at the last hardware capture. Items move between the world and the inventory in one action,
    /// but the inventory may be captured earlier than the layout (a pre-command or busy-hands flush), so the
    /// snapshot before the layout's capture is not necessarily the one before the move.
    /// </summary>
    private JToken? _inventoryAtHardware;

    /// <summary>Host: derived values only are skipped. Guest: host simulation state is never sent back.</summary>
    public WorldRules Rules { get; set; } = WorldRules.Host;

    public bool IsSettling => _settleUntil >= 0f;
    public bool HasPendingTarget => _pendingKeys.Count > 0;
    public int RestoreCount { get; private set; }
    public int HardwareRestoreCount { get; private set; }
    public int CaptureCount { get; private set; }
    public float LastRestoreMs { get; private set; }
    public float LastCaptureMs { get; private set; }

    /// <summary>Hardware restores applied to just the touched objects, and those that ran the game's full rebuild.</summary>
    public int IncrementalHardwareRestores { get; private set; }
    public int FullHardwareRestores { get; private set; }

    /// <summary>Incremental restores whose settle re-capture did not match and were repaired by a full restore.</summary>
    public int IncrementalFallbacks { get; private set; }

    /// <summary>
    /// Change signals are never dropped; while a restore settles they only postpone the flush.
    /// <paramref name="physicalKeys"/> names fields of physical participants the edit touched, so the next
    /// flush captures them without a hardware capture (they are skipped otherwise, see <see cref="GameWorld.Capture"/>).
    /// </summary>
    public void MarkDirty(bool hardware, IEnumerable<string>? physicalKeys = null)
    {
        // Only registry, inventory and physical events echo a restore a LateUpdate later; an economy signal in those
        // frames is the player's own (a dataset gained, money spent) and must reach the next capture.
        if (Time.frameCount <= _ignoreSignalsUntilFrame && (hardware || physicalKeys != null))
        {
            return;
        }

        if (physicalKeys != null)
        {
            _dirtyPhysicalKeys.UnionWith(physicalKeys);
        }

        Flag(hardware);
        if (hardware)
        {
            // A dropped or delivered box is still falling; capture again once it rests.
            _followUpAt = Time.realtimeSinceStartup + FollowUpSeconds;
            _followUpFromJob = _job != null;
        }
    }

    /// <summary>A hardware capture once things rest (a box spawned without a capture, still falling).</summary>
    public void ScheduleHardwareFollowUp()
    {
        _followUpAt = Time.realtimeSinceStartup + FollowUpSeconds;
        _followUpFromJob = false;
    }

    public void Reset()
    {
        Shown = null;
        _applied = new JObject();
        _settleValues = null;
        _pendingKeys.Clear();
        _dirtyPhysicalKeys.Clear();
        _sweep.Reset();
        _editOpen = false;
        _pendingRetryAt = -1f;
        _capturedFrame = -1;
        _dirty = false;
        _softFlagged = false;
        _hardwareDirty = true;
        _dirtyDuringSettle = false;
        _hardwareDirtyDuringSettle = false;
        _followUpAt = -1f;
        _settleUntil = -1f;
        _motionWaitSince = -1f;
        _ignoreSignalsUntilFrame = -1;
        _settlingIncremental = false;

        // A session ending mid-job leaves this player's own world: the remote edit is finished, not left half-applied.
        if (_job != null && GameWorld.IsReady)
        {
            _job.RunToEnd();
        }

        _job?.Abort();
        _job = null;
        _repairAttempts = 0;
        _groupPrints.Clear();
        Hardware.Staging.Clear();
        Rules = WorldRules.Host;
    }

    /// <summary>Takes the first baseline once the world is loaded. <paramref name="applied"/> is the document the scene was loaded from.</summary>
    public bool TryBaseline(JObject? applied = null)
    {
        if (Shown != null || !GameWorld.IsReady)
        {
            return Shown != null;
        }

        Shown = CaptureTimed("baseline", () => GameWorld.Capture(null, includeHardware: true), hardware: true);
        _inventoryAtHardware = Shown[WorldKeys.Inventory]?.DeepClone();
        _applied = SharedCopy(applied ?? Shown);
        _dirty = false;
        _hardwareDirty = false;
        return true;
    }

    /// <summary>Host only, with nobody connected: the scene itself becomes the shared world again.</summary>
    public JObject Rebase()
    {
        DrainHardwareJob();
        var busy = PlayerBusy.IsBusy();
        Shown = CaptureTimed("rebaseline", () => GameWorld.Capture(null, includeHardware: !busy), hardware: !busy);
        _inventoryAtHardware = Shown[WorldKeys.Inventory]?.DeepClone();
        _applied = SharedCopy(Shown);
        _dirty = false;
        _hardwareDirty = busy;
        return (JObject)Shown.DeepClone();
    }

    /// <summary>Captures local changes into a patch once flagged and debounced.</summary>
    public JObject? TryFlush()
    {
        if (!CanCapture() || !_dirty)
        {
            return null;
        }

        if (Time.realtimeSinceStartup - _dirtyAt < DirtyDebounceSeconds)
        {
            return null;
        }

        if (_frameOfCapture == Time.frameCount && _frameCaptureMs >= SlowCaptureMs)
        {
            // This frame already paid a costly capture (a pre-restore capture of a remote edit): the flush waits a frame.
            return null;
        }

        // Hardware in the player's hands is captured once they let go (the drop/place hooks flag it again).
        var includeHardware = _hardwareDirty && !PlayerBusy.IsBusy() && _job == null;
        if (includeHardware && WaitForRest())
        {
            return null;
        }

        var physical = _dirtyPhysicalKeys.ToList();
        JObject captured;
        if (includeHardware && !_softFlagged)
        {
            // Only hardware signals (a placement, a pickup, a box at rest): the layout, the inventory and the flagged
            // physical fields, not the whole world (edits no hook reports are caught by the sweep anyway).
            var keys = new HashSet<string>(physical, StringComparer.Ordinal) { WorldKeys.Hardware, WorldKeys.Inventory };
            keys.RemoveWhere(k => !WorldKeys.IsShared(k) && k != WorldKeys.Inventory);
            captured = CaptureTimed("flush+hardware-only", () => GameWorld.CaptureKeys(keys), hardware: true);
        }
        else
        {
            captured = CaptureTimed(includeHardware ? "flush+hardware" : "flush", () => GameWorld.Capture(Shown, includeHardware, physical), includeHardware);
        }

        _dirty = false;
        _softFlagged = false;
        _dirtyPhysicalKeys.Clear();
        _hardwareDirty &= !includeHardware;
        return Absorb(captured);
    }

    /// <summary>
    /// Leaving: everything the player changed, now. No debounce, no waiting for boxes to rest or for free hands,
    /// and the hardware layout included, so nothing moved between the world and the inventory in the last moments
    /// is left out of the world while the final inventory upload keeps it.
    /// </summary>
    public JObject? FlushForLeave()
    {
        if (Shown == null || !GameWorld.IsReady)
        {
            return null;
        }

        // A half-applied remote edit must not be sent back as this player's edit: it is finished first.
        var consistent = DrainHardwareJob();
        var captured = CaptureTimed("leave", () => GameWorld.Capture(Shown, includeHardware: consistent), hardware: consistent);
        _dirty = false;
        _softFlagged = false;
        _hardwareDirty = false;
        _dirtyPhysicalKeys.Clear();
        return Absorb(captured);
    }

    /// <summary>A command is about to be sent: local edits flagged but still in their debounce go first, so the host has them.</summary>
    public JObject? FlushBeforeCommand(IEnumerable<string>? keys)
    {
        if (!CanCapture())
        {
            return null;
        }

        var wanted = new HashSet<string>(keys ?? Enumerable.Empty<string>(), StringComparer.Ordinal);
        wanted.RemoveWhere(k => !WorldKeys.IsShared(k) || k == WorldKeys.Hardware);
        if (_dirty && !_hardwareDirty)
        {
            var physical = _dirtyPhysicalKeys.Concat(wanted).ToList();
            _dirty = false;
            _softFlagged = false;
            _dirtyPhysicalKeys.Clear();
            return Absorb(CaptureTimed("pre-command", () => GameWorld.Capture(Shown, includeHardware: false, physical)));
        }

        return wanted.Count == 0 ? null : Absorb(CaptureTimed("pre-command", () => GameWorld.CaptureKeys(wanted)));
    }

    /// <summary>
    /// One slice of the host's periodic simulation commit (<see cref="SimulationSlices"/>), captured for the caller to
    /// commit in the same frame. Fields still pending or settling keep the remote value (their group waits a cycle).
    /// An idle group (its serialised form unchanged since its last capture, and <see cref="Shown"/> still holding what
    /// that capture produced) costs the participant capture and a string compare, nothing more.
    /// </summary>
    public JObject? FlushSimulationGroup(SimulationGroup group)
    {
        if (!CanCapture())
        {
            return null;
        }

        var keys = SimulationSlices.Capturable(group, _pendingKeys, SettlingKeys.ToList());
        if (keys.Count == 0)
        {
            return null;
        }

        var fingerprint = _groupPrints.TryGetValue(group.Id, out var print) && print.Tokens.All(t => ReferenceEquals(Shown![t.Key], t.Value)) ? print.Json : null;
        JObject? captured = null;
        CaptureTimed("simulation:" + group.Id, () => (captured = GameWorld.CaptureKeys(keys, ref fingerprint)) ?? new JObject());
        if (captured == null)
        {
            return null;
        }

        var patch = Absorb(captured);
        _groupPrints[group.Id] = (fingerprint, captured.Properties().ToDictionary(p => p.Name, p => Shown![p.Name], StringComparer.Ordinal));
        return patch;
    }

    /// <summary>
    /// A change the host made itself and already describes as a patch (a box a command spawned): folded into
    /// <see cref="Shown"/> and the applied state like a capture, so the next flush does not send it again, without
    /// capturing the scene for it.
    /// </summary>
    public void AbsorbSynthetic(JObject patch)
    {
        foreach (var property in patch.Properties().Where(p => p.Value is JObject))
        {
            var key = property.Name;
            var conflicts = 0;
            Shown![key] = JsonPatch.Apply(Shown[key]?.DeepClone(), (JObject)property.Value, key, WorldRules.Host, force: true, ref conflicts);
            _applied[key] = JsonPatch.Apply(_applied[key]?.DeepClone(), (JObject)property.Value, key, WorldRules.Host, force: true, ref conflicts);
        }
    }

    /// <summary>Captures <paramref name="keys"/> right now (a command's effect on the host) and returns the shared changes.</summary>
    public JObject? CaptureNow(IEnumerable<string> keys)
    {
        if (!CanCapture())
        {
            return null;
        }

        var list = keys.Where(WorldKeys.IsShared).ToList();
        if (_job != null && list.Remove(WorldKeys.Hardware))
        {
            // The scene is mid-way through a remote hardware edit: the command's hardware effect is captured after it
            // (and the job's settle check knows the difference is a local edit, not a failed restore).
            _hardwareDirtyDuringSettle = true;
            Flag(hardware: true);
        }

        return list.Count == 0 ? null : Absorb(CaptureTimed("command", () => GameWorld.CaptureKeys(list), list.Contains(WorldKeys.Hardware)));
    }

    /// <summary>Seconds between two loose-box drift checks (<see cref="Hardware.BoxDrift"/>).</summary>
    private const float BoxDriftSeconds = 3f;

    private float _nextBoxDrift;

    /// <summary>
    /// Every few seconds, when nothing else is in flight: loose boxes the scene holds differently from the last captured
    /// or restored layout (physics, a box the game's capture skipped for a moment) are flagged as a hardware edit, so the
    /// next flush captures and commits them. Returns true when it ran (the caller gives the frame to nothing else).
    /// </summary>
    public bool CheckBoxDrift()
    {
        var now = Time.realtimeSinceStartup;
        if (now < _nextBoxDrift || !CanCapture() || _dirty || _job != null || _pendingKeys.Count > 0 || PlayerBusy.IsBusy())
        {
            return false;
        }

        _nextBoxDrift = now + BoxDriftSeconds;
        if (Hardware.BoxDrift.Differs(Shown![WorldKeys.Hardware]) == true)
        {
            Plugin.Log.LogWarning($"loose boxes drifted from the synced layout ({Hardware.BoxDrift.Last}): captured as a hardware edit");
            Flag(hardware: true);
        }

        return true;
    }

    /// <summary>
    /// Catches edits no hook reports, one slice of the participants per call (see <see cref="SweepPlanner"/>):
    /// slices are sized by measured capture cost, costly participants that never change rest most cycles, and
    /// physical participants (scene scans, flagged by their own hooks) and <paramref name="excluded"/> are left out,
    /// so an idle player never pays a whole-world capture in one frame.
    /// </summary>
    public JObject? SweepNext(ICollection<string>? excluded = null)
    {
        if (!CanCapture() || _dirty)
        {
            return null;
        }

        if (_sweepDataOnlyDue)
        {
            // The fields no participant writes are swept on a frame of their own (together with a slice they made it
            // the costliest capture of an idle guest).
            _sweepDataOnlyDue = false;
            var dataOnly = new HashSet<string>(WorldOwners.DataOnlyKeys.Where(k => WorldKeys.IsShared(k) && k != WorldKeys.Hardware), StringComparer.Ordinal);
            return dataOnly.Count == 0 ? null : Absorb(CaptureTimed("sweep", () => GameWorld.CaptureKeys(dataOnly)));
        }

        var ids = GameWorld.ParticipantIds()
            .Where(id => !WorldKeys.PhysicalParticipants.Contains(id) && !WorldKeys.LocalParticipants.Contains(id) && (excluded == null || !excluded.Contains(id)))
            .ToList();
        if (ids.Count == 0)
        {
            return null;
        }

        var slice = _sweep.Next(ids, id => GameWorld.ParticipantMs.TryGetValue(id, out var ms) ? ms : double.NaN);
        var keys = WorldOwners.KeysOf(slice);
        _sweepDataOnlyDue |= _sweep.StartedCycle;

        keys.RemoveWhere(k => !WorldKeys.IsShared(k) || k == WorldKeys.Hardware);
        if (keys.Count == 0)
        {
            return null;
        }

        var patch = Absorb(CaptureTimed("sweep", () => GameWorld.CaptureKeys(keys)));
        _sweep.Report(slice, patch != null);
        return patch;
    }

    /// <summary>Everything, flagged or not (before a new guest receives the world).</summary>
    public JObject? FlushAll()
    {
        if (!CanCapture())
        {
            return null;
        }

        var includeHardware = !PlayerBusy.IsBusy() && DrainHardwareJob();
        var physical = WorldOwners.KeysOf(WorldKeys.PhysicalParticipants);
        var captured = CaptureTimed("flush-all", () => GameWorld.Capture(Shown, includeHardware, physical), includeHardware);
        _dirty = false;
        _softFlagged = false;
        _dirtyPhysicalKeys.Clear();
        _hardwareDirty &= !includeHardware;
        return Absorb(captured);
    }

    /// <summary>
    /// Queues <paramref name="keys"/> of <paramref name="target"/> for the scene. Local edits to the same
    /// fields are captured and sent through <paramref name="onLocalPatch"/> first so the restore never erases them.
    /// </summary>
    /// <summary>
    /// Queues remote values for the scene. <paramref name="applyNow"/> restores them in this frame (the host: a
    /// guest's edit must be in its scene before its commands run in the same tick); otherwise (a guest) they restore
    /// on the next frame, so receiving and parsing an update, the restore and its settle re-capture each get their own frame.
    /// </summary>
    public void Push(Func<string, JToken?> target, IEnumerable<string> keys, Action<JObject> onLocalPatch, bool applyNow = true)
    {
        _pendingKeys.UnionWith(keys.Where(WorldKeys.IsShared));
        _pendingRetryAt = -1f;
        if (!applyNow)
        {
            _pushFrame = Time.frameCount;
            return;
        }

        TryApplyPending(target, onLocalPatch, sameFrame: true);
    }

    /// <summary>Host with nobody connected: nothing else syncs, but a job still running finishes (it gates the player's hardware).</summary>
    public void TickHardwareJob()
    {
        if (_job != null)
        {
            TickJob();
        }
    }

    public void Tick(Func<string, JToken?> target, Action<JObject> onLocalPatch)
    {
        if (_job != null)
        {
            TickJob();
        }

        var now = Time.realtimeSinceStartup;
        if (_followUpAt >= 0f && now >= _followUpAt)
        {
            _followUpAt = -1f;
            Flag(hardware: true);
        }

        if (IsSettling && now >= _settleUntil && Time.frameCount > _restoreFrame)
        {
            FinishSettle();

            // The settle re-capture already ran this frame; the next restore (and its capture) waits a frame.
            return;
        }

        if (_pendingKeys.Count > 0 && now >= _pendingRetryAt && Time.frameCount > _pushFrame)
        {
            TryApplyPending(target, onLocalPatch);
        }
    }

    private void Flag(bool hardware)
    {
        _flagCount++;
        _softFlagged |= !hardware;
        if (!_dirty)
        {
            _dirtyAt = Time.realtimeSinceStartup;
        }

        _dirty = true;
        _hardwareDirty |= hardware;
        _dirtyDuringSettle |= IsSettling;

        // A job step's own change events can arrive a LateUpdate later: in those frames a signal is captured later
        // but not taken for the player's edit (that is known from the player's hands, see TickJob).
        var echo = _job != null && Time.frameCount <= _jobEchoUntilFrame;
        _hardwareDirtyDuringSettle |= (IsSettling || _job != null) && hardware && !echo;
    }

    /// <summary>True while a box is still moving, bounded by <see cref="MotionWaitSeconds"/>.</summary>
    private bool WaitForRest()
    {
        var now = Time.realtimeSinceStartup;
        if (!Hardware.BoxMotion.AnyMoving())
        {
            _motionWaitSince = -1f;
            return false;
        }

        _motionWaitSince = _motionWaitSince < 0f ? now : _motionWaitSince;
        if (now - _motionWaitSince < MotionWaitSeconds)
        {
            return true;
        }

        _motionWaitSince = -1f;
        return false;
    }

    private bool CanCapture() => Shown != null && !IsSettling && GameWorld.IsReady;

    /// <summary>
    /// Restores the pending fields that can go now. While the player holds or places something only the
    /// physical fields wait (a restore could move what is in their hands); everything else (wallet, services,
    /// jobs) restores at once. The pre-restore capture skips the hardware layout unless it was flagged: an
    /// unflagged layout has no local edit to protect, and its capture is the expensive part.
    /// </summary>
    private void TryApplyPending(Func<string, JToken?> target, Action<JObject> onLocalPatch, bool sameFrame = false)
    {
        if (!CanCapture())
        {
            return;
        }

        _pendingKeys.RemoveWhere(k => !IsMoved(target, k));
        var keys = Applicable(target);
        if (keys.Count == 0)
        {
            // Held back (busy hands, a box still falling): comparing a large layout every frame would cost more than the wait.
            _pendingRetryAt = Time.realtimeSinceStartup + BusyRetrySeconds;
            _capturedFrame = -1;
            return;
        }

        // A guest restores on the frame after its pre-restore capture (each costs a few ms on a populated world). The
        // capture is repeated when the player changed something since or new fields arrived that it did not cover.
        var split = !sameFrame && Rules != WorldRules.Host;
        if (split && _capturedFrame >= 0 && _capturedFrame < Time.frameCount && _flagCount == _flagsAtCapture && keys.All(_capturedKeys.Contains))
        {
            _capturedFrame = -1;
            RestorePending(keys, target);
            return;
        }

        var started = Time.realtimeSinceStartup;
        var captureKeys = keys.Where(k => k != WorldKeys.Hardware || _hardwareDirty).ToList();
        var local = captureKeys.Count == 0 ? null : Absorb(CaptureTimed("pre-restore", () => GameWorld.CaptureForRestore(captureKeys), captureKeys.Contains(WorldKeys.Hardware)));
        if (captureKeys.Contains(WorldKeys.Hardware))
        {
            _hardwareDirty = false;
        }

        // An edit still open (its hardware job or settle running) keeps its cost so far; only a new edit starts at zero.
        _editCostMs = (_editOpen ? _editCostMs : 0f) + ((Time.realtimeSinceStartup - started) * 1000f);
        _editOpen = true;
        if (local != null)
        {
            onLocalPatch(local);
        }

        if (split)
        {
            _capturedFrame = Time.frameCount;
            _flagsAtCapture = _flagCount;
            _capturedKeys.Clear();
            _capturedKeys.UnionWith(keys);
            return;
        }

        RestorePending(keys, target);
    }

    private void RestorePending(List<string> keys, Func<string, JToken?> target)
    {
        keys = keys.Where(k => IsMoved(target, k)).ToList();
        _pendingKeys.ExceptWith(keys);
        if (keys.Count > 0)
        {
            Restore(keys, target);
        }
    }

    private List<string> Applicable(Func<string, JToken?> target)
    {
        var busy = PlayerBusy.IsBusy();
        var keys = _pendingKeys.Where(k => !busy || !DeferredWhileBusy.Contains(k)).ToList();
        // A box still falling would be sent mid-air as a local edit right before the restore.
        if (keys.Contains(WorldKeys.Hardware) && (_job != null || WaitForRest() || !Hardware.BoxPrefetch.Ready(target(WorldKeys.Hardware))))
        {
            keys.Remove(WorldKeys.Hardware);
        }

        return keys;
    }

    private bool IsMoved(Func<string, JToken?> target, string key) => target(key) != null && !WorldCanon.Equal(target(key), _applied[key], key, WorldRules.Host);

    private static HashSet<string> BuildDeferredWhileBusy()
    {
        var keys = WorldOwners.KeysOf(WorldKeys.PhysicalParticipants.Concat(WorldKeys.HandsParticipants));
        keys.Add(WorldKeys.Inventory);
        return keys;
    }

    private void Restore(List<string> keys, Func<string, JToken?> target)
    {
        var values = new JObject();
        foreach (var key in keys)
        {
            // Ignored (derived) top-level fields keep the local value.
            values[key] = WorldRules.Host.Skips(key) ? Shown![key]?.DeepClone() : target(key)?.DeepClone();
        }

        // The hardware layout is applied by a time-sliced job; everything else restores now.
        var hardwareTarget = values[WorldKeys.Hardware] as JObject;
        var others = (JObject)values.DeepClone();
        others.Remove(WorldKeys.Hardware);
        var started = Time.realtimeSinceStartup;
        var failed = others.Count > 0 ? GameWorld.Restore(others, k => Shown![k]) : new List<string>();
        LastRestoreMs = (Time.realtimeSinceStartup - started) * 1000f;
        _editCostMs += LastRestoreMs;
        _editOpen = true;
        RestoreCount++;
        var hardwareBefore = Shown![WorldKeys.Hardware];
        foreach (var key in keys)
        {
            _applied[key] = values[key]?.DeepClone();
            Shown![key] = values[key]?.DeepClone();
        }

        _ignoreSignalsUntilFrame = Time.frameCount + RestoreEchoFrames;
        if (others.Count > 0)
        {
            _settleValues = others;
            _dirtyDuringSettle = false;
            _settleUntil = Time.realtimeSinceStartup;
            _restoreFrame = Time.frameCount;
        }

        // Started last: a job that finishes at once joins the settle set up above instead of being overwritten by it.
        if (hardwareTarget != null)
        {
            _editHadHardware = true;
            HardwareRestoreCount++;
            _repairAttempts = 0;
            StartHardwareJob(hardwareBefore, hardwareTarget, null);
        }

        var failure = failed.Count > 0 ? $" (restore failed for {string.Join(",", failed)}; kept until the host changes it again)" : string.Empty;
        Plugin.Log.LogInfo($"applied remote state [{string.Join(",", keys)}] in {LastRestoreMs:0.0} ms{(hardwareTarget != null ? " (hardware: job started)" : string.Empty)}{failure}");
    }

    /// <summary>
    /// Starts applying <paramref name="target"/> over frames: targeted ops when the change can be expressed that way,
    /// else the sliced full restore (with a notice). <paramref name="fullReason"/> forces the latter.
    /// </summary>
    private void StartHardwareJob(JToken? before, JObject target, string? fullReason)
    {
        _job?.Abort();
        _hardwareDirtyDuringSettle = false;
        _playerActedDuringJob = false;
        var reason = fullReason ?? string.Empty;
        var job = fullReason == null ? Hardware.Incremental.HardwareJob.Incremental(before, target, out reason) : null;
        if (job == null)
        {
            job = Hardware.Incremental.HardwareJob.Full(target, reason);
            SlicedFullHardwareRestores++;
            FullHardwareRestores++;
            Session.MpSession.Instance?.PostSystemMessage("Resyncing the facility...");
            Plugin.Log.LogWarning($"hardware restore: sliced full restore ({reason})");
        }

        _job = job;
        TickJob();
    }

    /// <summary>Advances the job; on completion its settle starts, on failure a repair (or the sliced full restore) takes over.</summary>
    private void TickJob()
    {
        var job = _job!;
        _playerActedDuringJob |= PlayerBusy.IsBusy();
        var status = job.Tick();
        _jobEchoUntilFrame = Time.frameCount + RestoreEchoFrames;
        if (status == Hardware.Incremental.HardwareJob.Status.Running)
        {
            return;
        }

        _job = null;
        HardwareJobs++;
        MaxJobFrameMs = Math.Max(MaxJobFrameMs, job.MaxFrameMs);
        var commitSeconds = Time.realtimeSinceStartup - job.StartedAt;
        MaxJobCommitSeconds = Mathf.Max(MaxJobCommitSeconds, commitSeconds);
        LastJob = job.Describe();
        _editCostMs += (float)job.TotalMs;
        if (status == Hardware.Incremental.HardwareJob.Status.Done)
        {
            if (job.IsFull)
            {
                Hardware.Incremental.HardwareApply.RecordFull(job.TotalMs, job.Describe());
            }
            else
            {
                Hardware.Incremental.HardwareApply.RecordJob(job);
                IncrementalHardwareRestores++;
            }

            BeginHardwareSettle(job.Target, incremental: !job.IsFull);
            return;
        }

        Hardware.Incremental.HardwareApply.RecordFailure();
        Plugin.Log.LogWarning($"hardware job failed ({job.Failure}) after {job.Describe()}");
        Repair(job.Target, $"step failed: {job.Failure}", job.IsFull);
    }

    /// <summary>
    /// The scene is not what <paramref name="target"/> says: re-plan from the scene as it is now (every op is
    /// idempotent) up to <see cref="MaxRepairs"/> times, then the sliced full restore; the game's monolithic
    /// restore only if even that failed.
    /// </summary>
    private void Repair(JObject target, string why, bool wasFull, JToken? scene = null)
    {
        if (wasFull)
        {
            MonolithicFullRestore(target, $"sliced full restore failed ({why})");
            return;
        }

        _repairAttempts++;
        HardwareRepairs++;
        if (_repairAttempts > MaxRepairs)
        {
            StartHardwareJob(null, target, $"{MaxRepairs} repairs did not converge ({why})");
            return;
        }

        scene ??= CaptureTimed("repair", () => GameWorld.CaptureKeys(new[] { WorldKeys.Hardware }), hardware: true)[WorldKeys.Hardware];
        Plugin.Log.LogWarning($"hardware restore: repairing from the scene (attempt {_repairAttempts}): {why}");
        StartHardwareJob(scene, target, null);
    }

    /// <summary>Last resort: the game's whole hardware restore in one frame (counted; tests expect none after join).</summary>
    private void MonolithicFullRestore(JObject target, string why)
    {
        MonolithicHardwareRestores++;
        Plugin.Log.LogWarning($"hardware restore: monolithic full restore ({why})");
        var values = new JObject { [WorldKeys.Hardware] = target.DeepClone() };
        GameWorld.Restore(values, k => Shown![k], forceFullHardware: true);
        BeginHardwareSettle(target, incremental: false);
    }

    /// <summary>The job's result is verified by the settle re-capture once things rest.</summary>
    private void BeginHardwareSettle(JObject target, bool incremental)
    {
        _hardwareDirtyDuringSettle |= _playerActedDuringJob;
        if (_hardwareDirty)
        {
            // A hardware edit flagged during the job (its capture was held): captured once the settle ends.
            _dirty = true;
            _dirtyAt = Time.realtimeSinceStartup;
        }

        _settlingIncremental = incremental;
        _settleValues ??= new JObject();
        _settleValues[WorldKeys.Hardware] = target.DeepClone();
        _settleUntil = Mathf.Max(_settleUntil, Time.realtimeSinceStartup + HardwareSettleSeconds);
        _restoreFrame = Time.frameCount;
        _ignoreSignalsUntilFrame = Time.frameCount + RestoreEchoFrames;
    }

    /// <summary>Finishes a running job now (leave, join, rebase need a consistent scene); false when the scene is not consistent.</summary>
    private bool DrainHardwareJob()
    {
        if (_job == null)
        {
            return true;
        }

        var job = _job;
        _job = null;
        var status = job.RunToEnd();
        Plugin.Log.LogInfo($"hardware job finished at once ({status}): {job.Describe()}");
        if (status != Hardware.Incremental.HardwareJob.Status.Done)
        {
            return false;
        }

        BeginHardwareSettle(job.Target, incremental: !job.IsFull);
        return true;
    }

    /// <summary>
    /// Re-captures what was restored. Noise (normalisation, physics) is adopted as the baseline. A real
    /// divergence keeps the restored value as baseline, so the next flush sends it, when the player acted
    /// during the settle or this is the host; otherwise a guest adopts it as a lossy round trip.
    /// </summary>
    private void FinishSettle()
    {
        var restored = _settleValues;
        if (restored == null || !GameWorld.IsReady)
        {
            _settleUntil = -1f;
            _settleValues = null;
            CloseEdit();
            return;
        }

        var keys = restored.Properties().Select(p => p.Name).ToList();
        if (keys.Contains(WorldKeys.Hardware) && (PlayerBusy.IsBusy() || WaitForRest()))
        {
            _settleUntil = Time.realtimeSinceStartup + BusyRetrySeconds;
            return;
        }

        _settleUntil = -1f;
        _settleValues = null;
        var captured = CaptureTimed("post-restore", () => GameWorld.CaptureForRestore(keys), keys.Contains(WorldKeys.Hardware));
        _editCostMs += LastCaptureMs;
        if (keys.Contains(WorldKeys.Hardware) && !_hardwareDirtyDuringSettle)
        {
            // Hardware signals raised during the job are its own echoes (the player's hardware was gated and their hands
            // idle): this re-capture already holds the whole layout, so they need no second full capture. Whatever else
            // differs from the target is handled below like any settle difference.
            if (_hardwareDirty)
            {
                _hardwareDirty = false;
                _dirty &= _softFlagged || _dirtyPhysicalKeys.Count > 0;
                EchoCapturesSkipped++;
            }

            if (_followUpFromJob)
            {
                _followUpAt = -1f;
                _followUpFromJob = false;
            }
        }

        if (NeedsFullHardwareRepair(restored[WorldKeys.Hardware], captured[WorldKeys.Hardware]))
        {
            foreach (var key in keys.Where(k => k != WorldKeys.Hardware))
            {
                AdoptSettled(key, restored[key], captured[key]);
            }

            Repair((JObject)restored[WorldKeys.Hardware]!, "the settle re-capture differs from the target", wasFull: false, captured[WorldKeys.Hardware]);
            return;
        }

        foreach (var key in keys)
        {
            AdoptSettled(key, restored[key], captured[key]);
        }

        _dirtyDuringSettle = false;
        _hardwareDirtyDuringSettle = false;
        CloseEdit();
    }

    private void CloseEdit()
    {
        if (!_editOpen)
        {
            return;
        }

        _editOpen = false;
        LastEditCostMs = _editCostMs;
        MaxEditCostMs = Mathf.Max(MaxEditCostMs, LastEditCostMs);
        _editCostMs = 0f;
        if (_editHadHardware)
        {
            LastHardwareEditCostMs = LastEditCostMs;
            HardwareEditCount++;
        }

        if (LastEditCostMs >= SlowCaptureMs)
        {
            Plugin.Log.LogInfo($"remote edit cost {LastEditCostMs:0.0} ms (pre-restore capture + restore + settle capture){(_editHadHardware ? " [hardware]" : string.Empty)}");
        }

        _editHadHardware = false;
    }

    /// <summary>
    /// An incremental hardware restore is verified by the settle re-capture: anything but box physics that
    /// differs (and no local hardware edit explains it) means it missed something, and the full restore
    /// repairs the scene once.
    /// </summary>
    private bool NeedsFullHardwareRepair(JToken? restored, JToken? captured)
    {
        var incremental = _settlingIncremental;
        _settlingIncremental = false;
        if (!incremental || _hardwareDirtyDuringSettle || restored is not JObject wanted || captured is not JObject scene)
        {
            return false;
        }

        var lists = Hardware.Incremental.HardwareDiff.SubstantialDifferences(wanted, scene).Where(n => n != "ShippingBoxes").ToList();
        if (lists.Count == 0)
        {
            return false;
        }

        IncrementalFallbacks++;
        var detail = string.Join("; ", lists.Select(n => $"{n}: {SharedDoc.Describe(JsonPatch.Diff(wanted[n], scene[n], WorldKeys.Hardware + "." + n, WorldRules.Host), 400)}"));
        Plugin.Log.LogWarning($"incremental hardware restore mismatch, repairing from the scene: {detail}");
        return true;
    }

    private void AdoptSettled(string key, JToken? restored, JToken? captured)
    {
        if (WorldCanon.Equal(captured, restored, key, WorldRules.Host))
        {
            Shown![key] = captured?.DeepClone();
            return;
        }

        // Only an edit of the same kind can explain the difference; anything else is a lossy round trip.
        if (key == WorldKeys.Hardware ? _hardwareDirtyDuringSettle : _dirtyDuringSettle)
        {
            return;
        }

        if (WorldCanon.Equal(captured, restored, key, Rules))
        {
            Shown![key] = captured?.DeepClone();
            return;
        }

        var difference = JsonPatch.Diff(restored, captured, key, Rules);
        var diff = SharedDoc.Describe(difference, 2000);
        if (Rules != WorldRules.Host && JsonPatch.OnlyAdds(difference))
        {
            // A quantity changed by the player while the restore settled (a dataset gained in the same frames): a
            // local edit, sent like any other. Adopting it would keep it on this side only.
            Flag(hardware: false);
            Plugin.Log.LogInfo($"restore of {key} settled with a local change on top; sending it: {diff}");
            return;
        }

        if (Rules == WorldRules.Host)
        {
            // The host's scene is the authority: a box that fell after the restore is committed, so the
            // document never keeps a position no scene has (later edits of that box would not match it).
            Flag(key == WorldKeys.Hardware);
            Plugin.Log.LogInfo($"restore of {key} settled differently; committing the scene: {diff}");
            return;
        }

        if (RepinBoxes(key, restored, captured))
        {
            Shown![key] = restored?.DeepClone();
            Plugin.Log.LogInfo($"restore of {key}: boxes settled differently from the host; pinned them to the host's poses: {diff}");
            return;
        }

        Shown![key] = captured?.DeepClone();
        if (key == WorldKeys.Hardware)
        {
            Plugin.Log.LogInfo($"restore of {key} did not round-trip; adopted the scene: {diff}");
            return;
        }

        // The game's restore normalised the host's value (it cannot hold that state here): this side now shows
        // something else than the host. Never silent: warned, counted (tests assert none) and shown to the player.
        LossyAdoptions++;
        LastLossyAdoption = $"{key}: {SharedDoc.Describe(difference, 300)}";
        Plugin.Log.LogWarning($"restore of {key} did not round-trip; this side differs from the host: {diff}");
        Session.MpSession.Instance?.PostSystemMessage($"Note: {key} could not be shown exactly as on the host.");
    }

    /// <summary>
    /// Guest: boxes pinned into overlapping spots are pushed apart by local physics, which resolves the
    /// overlap differently than the host's did. When box poses are the only difference, the host's poses
    /// (a configuration that rests on the host) are pinned once instead of keeping a diverged scene.
    /// </summary>
    private static bool RepinBoxes(string key, JToken? restored, JToken? captured)
    {
        if (key != WorldKeys.Hardware || restored is not JObject wanted || captured is not JObject scene)
        {
            return false;
        }

        var lists = Hardware.Incremental.HardwareDiff.SubstantialDifferences(wanted, scene);
        var sameCount = (wanted["ShippingBoxes"] as JArray)?.Count == (scene["ShippingBoxes"] as JArray)?.Count;
        if (lists.Count != 1 || lists[0] != "ShippingBoxes" || !sameCount)
        {
            return false;
        }

        Hardware.BoxRestore.PinAll(wanted);
        return true;
    }

    /// <summary>Folds a capture into <see cref="Shown"/> and returns the shared changes it contains.</summary>
    private JObject? Absorb(JObject captured)
    {
        var patch = new JObject();
        var hardware = captured[WorldKeys.Hardware] != null;
        if (hardware && captured[WorldKeys.Inventory] == null)
        {
            // A layout capture without the inventory could not be rolled back if the host refuses it.
            captured[WorldKeys.Inventory] = GameWorld.CaptureKeys(new[] { WorldKeys.Inventory })[WorldKeys.Inventory];
        }

        InventoryBeforeCapture = hardware ? _inventoryAtHardware ?? Shown![WorldKeys.Inventory] : null;
        foreach (var property in captured.Properties())
        {
            var key = property.Name;
            var sub = WorldKeys.IsShared(key) ? JsonPatch.Diff(Shown![key], property.Value, key, Rules) : null;
            Shown![key] = property.Value.DeepClone();
            if (sub == null)
            {
                continue;
            }

            patch[key] = sub;
            var conflicts = 0;
            _applied[key] = JsonPatch.Apply(_applied[key]?.DeepClone(), sub, key, WorldRules.Host, force: true, ref conflicts);
        }

        // With no layout edit pending, an inventory change is the player's own (or a rollback): it is the new anchor.
        if (hardware || (!_hardwareDirty && captured[WorldKeys.Inventory] != null))
        {
            _inventoryAtHardware = Shown![WorldKeys.Inventory]?.DeepClone();
        }

        return patch.Count == 0 ? null : patch;
    }

    private JObject CaptureTimed(string kind, Func<JObject> capture, bool hardware = false)
    {
        var started = Time.realtimeSinceStartup;
        var collections = GC.CollectionCount(0);
        var captured = capture();
        LastCaptureMs = (Time.realtimeSinceStartup - started) * 1000f;
        var collected = GC.CollectionCount(0) != collections;
        CapturesWithGc += collected ? 1 : 0;
        if (LastCaptureMs >= SlowCaptureMs)
        {
            Plugin.Log.LogInfo($"slow capture ({kind}): {LastCaptureMs:0.0} ms, slowest participant {GameWorld.SlowestCapture}{(collected ? ", a garbage collection ran during it" : string.Empty)}");
        }

        MaxCaptureMs = Mathf.Max(MaxCaptureMs, LastCaptureMs);
        if (hardware)
        {
            LastHardwareCaptureMs = LastCaptureMs;
        }

        _frameCaptureMs = Time.frameCount == _frameOfCapture ? _frameCaptureMs + LastCaptureMs : LastCaptureMs;
        _frameOfCapture = Time.frameCount;
        MaxFrameCaptureMs = Mathf.Max(MaxFrameCaptureMs, _frameCaptureMs);
        CaptureCount++;
        return captured;
    }

    private static JObject SharedCopy(JObject doc)
    {
        var copy = new JObject();
        foreach (var property in doc.Properties().Where(p => WorldKeys.IsShared(p.Name)))
        {
            copy[property.Name] = property.Value.DeepClone();
        }

        return copy;
    }
}
