using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using AIStartupSimulator.DataCenter.Interaction;
using AIStartupSimulator.DataCenter.Runtime.Computer;
using AIStartupSimulator.DataCenter.Runtime.Systems;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace AissMultiplayer.World;

/// <summary>
/// Thin adapter over the game's own persistence: capture produces exactly what a save would
/// contain, restore runs the same participants a load would run, but only the owners of the
/// fields that changed (<see cref="WorldOwners"/>), so a remote edit does not rebuild the facility.
/// </summary>
internal static class GameWorld
{
    private static readonly Dictionary<string, FieldInfo?> Fields = new(StringComparer.Ordinal);
    private static readonly FieldInfo[] AllFields = typeof(GameSaveData).GetFields(BindingFlags.Public | BindingFlags.Instance);
    private static readonly HashSet<string> WarnedUnknown = new(StringComparer.Ordinal);

    /// <summary>True while the mod is pushing remote state into the scene; change hooks ignore what that causes.</summary>
    public static bool IsRestoring { get; private set; }

    /// <summary>Marks a step of a time-sliced restore (a hardware job step) as the mod's own scene change.</summary>
    public static IDisposable RestoringScope() => new Restoring();

    private sealed class Restoring : IDisposable
    {
        private readonly bool _was;
        private readonly bool _saveWas;

        public Restoring()
        {
            _was = IsRestoring;
            IsRestoring = true;
            var save = SaveManager.Instance;
            _saveWas = save != null && save.isRestoring;
            if (save != null)
            {
                save.isRestoring = true;
            }
        }

        public void Dispose()
        {
            IsRestoring = _was;
            if (SaveManager.Instance != null)
            {
                SaveManager.Instance.isRestoring = _saveWas;
            }
        }
    }

    /// <summary>Whether the last restore that included hardware applied it incrementally (no facility rebuild).</summary>
    public static bool LastHardwareIncremental { get; private set; }

    /// <summary>Slowest participant of the last capture as "id:ms" (diagnostics).</summary>
    public static string SlowestCapture { get; private set; } = "-";

    public static bool IsReady
    {
        get
        {
            var save = SaveManager.Instance;
            return save != null && !save.IsAtMainMenu && !save.IsPersistenceBusy && save.HasLoadedDataOrSession();
        }
    }

    /// <summary>Last capture cost per participant id, in ms (the sweep plans its slices with it).</summary>
    public static readonly Dictionary<string, double> ParticipantMs = new(StringComparer.Ordinal);

    /// <summary>
    /// Whole document. Without hardware the physical participants (hardware layout, reward items, finish
    /// packages, reception bags: scene scans) are skipped and their previous values carried over, except
    /// those owning one of <paramref name="physicalKeys"/> (flagged by their own change hooks).
    /// </summary>
    public static JObject Capture(JObject? previous, bool includeHardware, ICollection<string>? physicalKeys = null)
    {
        var skipped = new List<string>();
        // Without a previous document there is nothing to carry over: every physical field but the layout is captured.
        var physical = previous == null ? WorldOwners.KeysOf(WorldKeys.PhysicalParticipants) : physicalKeys;
        var data = CaptureInto(Participants().Where(p => Included(p.SaveParticipantId, includeHardware, physical, skipped)));
        var json = JObject.Parse(JsonUtility.ToJson(data));
        if (previous == null)
        {
            return json;
        }

        foreach (var key in WorldOwners.KeysOf(skipped).Where(k => previous[k] != null))
        {
            json[key] = previous[key]!.DeepClone();
        }

        return json;
    }

    private static bool Included(string id, bool includeHardware, ICollection<string>? physicalKeys, List<string> skipped)
    {
        if (includeHardware || !WorldKeys.PhysicalParticipants.Contains(id))
        {
            return true;
        }

        if (id != WorldKeys.HardwareParticipant && physicalKeys != null && WorldOwners.KeysOf(new[] { id }).Any(physicalKeys.Contains))
        {
            return true;
        }

        skipped.Add(id);
        return false;
    }

    /// <summary>
    /// Only <paramref name="keys"/> plus every other field their owners write. Runs just those
    /// participants and serialises just those fields.
    /// </summary>
    public static JObject CaptureKeys(ICollection<string> keys)
    {
        string? unused = null;
        return CaptureKeys(keys, ref unused, compare: false)!;
    }

    /// <summary>
    /// <see cref="CaptureKeys(ICollection{string})"/> around a restore of <paramref name="keys"/>: the economy
    /// participant's other fields are left out when the restore applies the economy keys as targeted slices (it then
    /// writes nothing else of that participant, so nothing else needs a fresh baseline). That participant owns most of
    /// the world's economy (datasets, coins, grid), and serialising all of it was most of a wallet update's cost.
    /// </summary>
    public static JObject CaptureForRestore(ICollection<string> keys)
    {
        var economyKeys = WorldOwners.KeysOf(new[] { WorldKeys.EconomyParticipant });
        var touched = keys.Where(economyKeys.Contains).ToList();
        if (touched.Count == 0 || MiningOperationController.Instance == null || EconomySlicePlan.Plan(touched, out _) == null)
        {
            return CaptureKeys(keys);
        }

        string? unused = null;
        return CaptureKeys(keys, ref unused, compare: false, skipOwnerFieldsOf: WorldKeys.EconomyParticipant)!;
    }

    /// <summary>
    /// <see cref="CaptureKeys(ICollection{string})"/> for a slice the host captures every few seconds: the slice's
    /// serialised form is compared with the previous one (<paramref name="fingerprint"/>) and, when it did not change,
    /// null is returned without parsing, picking or diffing it (most slices are idle most of the time).
    /// </summary>
    public static JObject? CaptureKeys(ICollection<string> keys, ref string? fingerprint, bool compare = true, string? skipOwnerFieldsOf = null)
    {
        var participants = Participants();
        var owners = WorldOwners.Resolve(keys, participants.Select(p => p.SaveParticipantId).ToList(), new List<string>());
        var fields = new HashSet<string>(keys, StringComparer.Ordinal);
        fields.UnionWith(WorldOwners.KeysOf(owners.Where(o => o != skipOwnerFieldsOf)));
        var data = CaptureInto(participants.Where(p => owners.Contains(p.SaveParticipantId)), WorldOwners.KeysOf(owners), checkpoint: fields.Contains("AiLab"));
        var scratch = new GameSaveData();
        foreach (var name in fields)
        {
            Field(name)?.SetValue(scratch, Field(name)!.GetValue(data));
        }

        var json = JsonUtility.ToJson(scratch);
        if (compare && string.Equals(json, fingerprint, StringComparison.Ordinal))
        {
            FingerprintHits++;
            return null;
        }

        fingerprint = json;
        return SharedDoc.Pick(JObject.Parse(json), fields.Where(f => Field(f) != null));
    }

    /// <summary>Slice captures skipped because their serialised form had not changed (diagnostics).</summary>
    public static int FingerprintHits { get; private set; }

    /// <summary>
    /// Writes <paramref name="values"/> into the live save object and re-runs the participants owning
    /// them. Returns the keys whose owner failed to restore.
    /// </summary>
    /// <remarks>
    /// A participant restores every field it owns from the save object, which the game only refreshes
    /// when it saves. The owners' other fields are therefore written too, from <paramref name="current"/>
    /// (the scene as last captured), or the restore would roll them back to the last save.
    /// </remarks>
    public static List<string> Restore(JObject values, Func<string, JToken?> current, bool forceFullHardware = false)
    {
        var save = SaveManager.Instance!;
        var data = save.CurrentSaveData;
        var keys = values.Properties().Select(p => p.Name).Where(WorldKeys.IsShared).ToList();
        var participants = Participants();
        var unknown = new List<string>();
        var targets = WorldOwners.Resolve(keys, participants.Select(p => p.SaveParticipantId).ToList(), unknown);
        targets.ExceptWith(WorldKeys.LocalParticipants);
        if (SataDrivesMoved(keys, values, current) && participants.Any(p => p.SaveParticipantId == ReceptionIntakeParticipant))
        {
            // Bay visuals are rebuilt from the jobs only by the intake's own restore (RestoreDriveVisualsFromJobs),
            // which otherwise runs only when the dock count changes: a guest would never see drives enter or leave a bay.
            targets.Add(ReceptionIntakeParticipant);
        }
        WarnUnknown(unknown);
        var failed = new List<string>();
        IsRestoring = true;
        save.isRestoring = true;
        try
        {
            var economySlices = targets.Contains(WorldKeys.EconomyParticipant) ? PlanEconomySlices(keys, values) : null;
            if (economySlices != null)
            {
                targets.Remove(WorldKeys.EconomyParticipant);
            }

            var written = WorldOwners.WithOwnedFields(values, targets, current);
            JsonUtility.FromJsonOverwrite(written.ToString(Newtonsoft.Json.Formatting.None), data);
            if (economySlices != null)
            {
                ApplyEconomySlices(economySlices, keys, values, data);
            }
            else if (targets.Contains(WorldKeys.EconomyParticipant))
            {
                FullEconomyRestores++;
                Plugin.Log.LogWarning($"full economy restore (resets facility temperature, mining and the office grid) for [{string.Join(",", keys)}]");
            }
            var fullReason = TryIncrementalHardware(targets, values, current, forceFullHardware);
            foreach (var participant in participants.Where(p => targets.Contains(p.SaveParticipantId)))
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                RestoreOne(save, participant, data, failed);
                if (participant.SaveParticipantId == WorldKeys.HardwareParticipant)
                {
                    Hardware.Incremental.HardwareApply.RecordFull(watch.Elapsed.TotalMilliseconds, fullReason);
                }
            }

            if (targets.Contains(WorldKeys.HardwareParticipant))
            {
                Hardware.BoxRestore.PinAll(values[WorldKeys.Hardware]);
            }

            if (keys.Contains("AiLab") && Session.MpSession.IsClient)
            {
                Commands.LabMirror.Apply();
            }

            if (keys.Contains("ModelRecords") && Session.MpSession.IsClient)
            {
                Commands.LabMirror.EnsureVault();
            }
        }
        finally
        {
            save.isRestoring = false;
            IsRestoring = false;
        }

        return keys.Where(k => WorldOwners.KeysOf(failed).Contains(k)).ToList();
    }

    /// <summary>Applies the hardware change to just the touched objects; returns why the full restore still has to run (or null when it does not).</summary>
    private static string TryIncrementalHardware(HashSet<string> targets, JObject values, Func<string, JToken?> current, bool forceFull)
    {
        if (!targets.Contains(WorldKeys.HardwareParticipant))
        {
            return string.Empty;
        }

        LastHardwareIncremental = false;
        if (forceFull)
        {
            return "verification found the incremental restore incomplete";
        }

        string summary;
        try
        {
            if (!Hardware.Incremental.HardwareApply.TryApply(current(WorldKeys.Hardware), values[WorldKeys.Hardware], out summary))
            {
                return summary;
            }
        }
        catch (Exception ex) when (Hardware.Incremental.HardwareApply.IsRecoverable(ex))
        {
            Plugin.Log.LogWarning($"incremental hardware restore threw: {ex}");
            return $"incremental restore threw {ex.GetType().Name}";
        }

        targets.Remove(WorldKeys.HardwareParticipant);
        LastHardwareIncremental = true;
        return string.Empty;
    }

    private const string ReceptionIntakeParticipant = "reception.drive-intake.maincity";
    private const string SataJobPrefix = "sata-drive-maincity-";

    /// <summary>True when the reception SATA jobs (ids, connection or drive I/O state) differ between the scene and the restore.</summary>
    private static bool SataDrivesMoved(List<string> keys, JObject values, Func<string, JToken?> current) =>
        keys.Contains("ComputeJobs") && SataSignature(values["ComputeJobs"]) != SataSignature(current("ComputeJobs"));

    private static string SataSignature(JToken? jobs)
    {
        if (jobs is not JArray list)
        {
            return string.Empty;
        }

        var parts = list.OfType<JObject>()
            .Where(j => ((string?)j["Id"] ?? string.Empty).StartsWith(SataJobPrefix, StringComparison.Ordinal))
            .Select(j => $"{j["Id"]}:{j["IsConnected"]}:{j["IsReadingFromSataDrive"]}:{j["IsWritingToSataDrive"]}:{j["SataDriveWriteComplete"]}:{j["LifecycleState"]}")
            .OrderBy(t => t, StringComparer.Ordinal);
        return string.Join("|", parts);
    }

    /// <summary>An inventory with nothing in it, as a fresh game has.</summary>
    public static JObject EmptyInventory() => JObject.Parse(JsonUtility.ToJson(new PlayerInventorySaveData()));

    /// <summary>
    /// Puts stored slots straight back into the inventory. A normal load restores the inventory before
    /// the hardware layout and spills every item into the world, where the hardware restore then drops it.
    /// </summary>
    public static bool LoadInventorySlots(JToken inventory)
    {
        var manager = PlayerInventoryManager.Instance;
        if (manager == null)
        {
            return false;
        }

        var data = new GameSaveData { PlayerInventory = JsonUtility.FromJson<PlayerInventorySaveData>(inventory.ToString(Newtonsoft.Json.Formatting.None)) };
        manager.HandleLoad(data);
        manager.NotifyContentChanged();
        return true;
    }

    private static void RestoreOne(SaveManager save, ISaveParticipant participant, GameSaveData data, List<string> failed)
    {
        if (participant.SaveParticipantId == "compute.jobs" && ComputeJobManager.Instance != null)
        {
            // HandleLoadCompleted skips a save object it has already applied, and ours is always the same instance.
            ComputeJobManager.Instance.lastAppliedSaveData = null;
        }

        save.persistenceCoordinator.RestoreParticipant(participant, data);
        var report = save.persistenceCoordinator.LastRestoreReport;
        if (report == null || !report.HasFailures)
        {
            return;
        }

        failed.Add(participant.SaveParticipantId);
        Plugin.Log.LogWarning($"restore failed for {participant.SaveParticipantId}");
    }

    /// <summary>
    /// Economy fields the simulation advances every few seconds (wallet, day counters, intelligence points) and that
    /// are plain values on the controller. A change limited to these is set directly: re-running the economy
    /// restore also resets thermal state, re-applies the office grid and rebuilds the customer NavMesh (a 45-58 ms
    /// frame on a guest at every simulation commit). Clamped the way the game's own load clamps them.
    /// </summary>
    private static readonly Dictionary<string, Action<MiningOperationController, JToken>> DirectEconomy = new(StringComparer.Ordinal)
    {
        [WorldKeys.Wallet] = (m, v) => m.SetWalletBalance((double)v),
        ["IntelligencePoints"] = (m, v) => SetProperty(m, "IntelligencePoints", (float)v),
        ["HasPendingDailySettlement"] = (m, v) => SetProperty(m, "HasPendingDailySettlement", (bool)v),
        ["DailyRevenueAccumulated"] = (m, v) => SetProperty(m, "DailyRevenueAccumulated", Mathf.Max(0f, (float)v)),
        ["DailyPowerCostAccumulated"] = (m, v) => SetProperty(m, "DailyPowerCostAccumulated", Mathf.Max(0f, (float)v)),
        ["DailyHardwareExpenses"] = (m, v) => SetProperty(m, "DailyHardwareExpenses", Mathf.Max(0f, (float)v)),
        ["DailyAdvertisingExpenses"] = (m, v) => SetProperty(m, "DailyAdvertisingExpenses", Mathf.Max(0f, (float)v)),
        ["DailyRequestRevenue"] = (m, v) => SetProperty(m, "DailyRequestRevenue", (float)v),
        ["DailyRetailRevenue"] = (m, v) => SetProperty(m, "DailyRetailRevenue", (float)v),
        ["DailyCollectedDataMb"] = (m, v) => SetProperty(m, "DailyCollectedDataMb", (double)v),
        ["DailyRequestsReceived"] = (m, v) => SetProperty(m, "DailyRequestsReceived", (int)v),
        ["DailyManualRequestsCompleted"] = (m, v) => SetProperty(m, "DailyManualRequestsCompleted", (int)v),
        ["DailyAutomatedRequestsCompleted"] = (m, v) => SetProperty(m, "DailyAutomatedRequestsCompleted", (int)v),
        ["DailyTrainingCompleted"] = (m, v) => SetProperty(m, "DailyTrainingCompleted", (int)v),
        ["DailyTrainingIpGain"] = (m, v) => SetProperty(m, "DailyTrainingIpGain", (float)v),
        ["DailyTotalCustomers"] = (m, v) => SetProperty(m, "DailyTotalCustomers", Mathf.Max(0, (int)v)),
        ["DailySatisfiedCustomers"] = (m, v) => SetProperty(m, "DailySatisfiedCustomers", Mathf.Clamp((int)v, 0, m.DailyTotalCustomers)),
    };

    /// <summary>Economy restores applied slice by slice (<see cref="EconomySlicePlan"/>) instead of the full participant restore.</summary>
    public static int EconomySliceRestores { get; private set; }

    /// <summary>Economy restores that still ran the game's full economy load after join (each resets temperature, mining and the grid).</summary>
    public static int FullEconomyRestores { get; private set; }

    /// <summary>Office grid re-applications by an economy slice (only a real floor purchase causes one).</summary>
    public static int GridApplies { get; private set; }

    private static void SetProperty<T>(MiningOperationController mining, string name, T value) =>
        HarmonyLib.AccessTools.Property(typeof(MiningOperationController), name).SetValue(mining, value);

    /// <summary>The slices the touched economy fields need; null when one is unknown or a value cannot be applied directly (full restore).</summary>
    private static HashSet<EconomySlice>? PlanEconomySlices(List<string> keys, JObject values)
    {
        var economyKeys = WorldOwners.KeysOf(new[] { WorldKeys.EconomyParticipant });
        var touched = keys.Where(economyKeys.Contains).ToList();
        if (MiningOperationController.Instance == null || touched.Count == 0)
        {
            return null;
        }

        var slices = EconomySlicePlan.Plan(touched, out var unknown);
        if (slices == null)
        {
            Plugin.Log.LogWarning($"economy fields without a targeted restore: [{string.Join(",", unknown)}]");
            return null;
        }

        var scalarsOk = touched.Where(k => EconomySlicePlan.Table[k] == EconomySlice.Scalar)
            .All(k => (DirectEconomy.ContainsKey(k) || k == "CurrentPhase") && values[k] is JValue { Type: JTokenType.Integer or JTokenType.Float or JTokenType.Boolean });
        return scalarsOk ? slices : null;
    }

    /// <summary>
    /// Applies each touched economy slice from the save object (already overwritten with the remote values). Never
    /// resets the facility temperature, the running mining coins or the office grid (the grid only on a real change).
    /// </summary>
    private static void ApplyEconomySlices(HashSet<EconomySlice> slices, List<string> keys, JObject values, GameSaveData data)
    {
        var mining = MiningOperationController.Instance!;
        if (slices.Contains(EconomySlice.Scalar))
        {
            // Customers first: the satisfied count is clamped to the total.
            foreach (var key in keys.Where(k => EconomySlicePlan.Table.TryGetValue(k, out var slice) && slice == EconomySlice.Scalar).OrderBy(k => k == "DailySatisfiedCustomers" ? 1 : 0))
            {
                if (key == "CurrentPhase")
                {
                    SetProperty(mining, "CurrentPhase", (int)values[key]!);
                    continue;
                }

                DirectEconomy[key](mining, values[key]!);
            }
        }

        if (slices.Contains(EconomySlice.Datasets))
        {
            // The dataset inventory reloads its own lists only; bound to the save object so it does not reload again.
            mining.datasetInventory.LoadFrom(data);
            mining.datasetSourceSave = data;
        }

        if (slices.Contains(EconomySlice.Coins))
        {
            ApplyCoinStates(mining, data);
        }

        if (slices.Contains(EconomySlice.RackAssignments))
        {
            mining.miningAssignedRackIds.Clear();
            foreach (var id in data.MiningAssignedRackIds ?? new List<string>())
            {
                if (!string.IsNullOrWhiteSpace(id))
                {
                    mining.miningAssignedRackIds.Add(id);
                }
            }

            mining.hardwareTelemetryDirty = true;
        }

        if (slices.Contains(EconomySlice.SelectedCoin))
        {
            mining.SelectMiningCoin(MiningOperationController.ParseMiningCoin(data.MiningCoinId));
        }

        if (slices.Contains(EconomySlice.Grid))
        {
            ApplyGrid(mining, data);
        }

        EconomySliceRestores++;
    }

    /// <summary>Holdings and allocations as the load sets them; the running state (not saved) and the assignment stay as they are.</summary>
    private static void ApplyCoinStates(MiningOperationController mining, GameSaveData data)
    {
        foreach (var entry in data.MiningCoinStates ?? new List<MiningCoinStateSaveData>())
        {
            if (entry == null)
            {
                continue;
            }

            var state = mining.GetMiningCoinState(MiningOperationController.ParseMiningCoin(entry.CoinId));
            state.HasExplicitAllocation = true;
            state.RequestedComputeUnits = Math.Max(0, entry.AllocatedComputeUnits);
            state.HeldAmount = NonNegative(entry.HeldAmount);
            state.AverageAcquisitionPrice = state.HeldAmount > 0d ? NonNegative(entry.AverageAcquisitionPrice) : 0d;
        }

        mining.hardwareTelemetryDirty = true;
    }

    private static double NonNegative(double value) => double.IsNaN(value) || double.IsInfinity(value) ? 0d : Math.Max(0d, value);

    /// <summary>The office grid is re-applied (and the customer NavMesh rebuilt) only when the owned floor really changed.</summary>
    private static void ApplyGrid(MiningOperationController mining, GameSaveData data)
    {
        var cells = new List<Vector2Int>();
        if (data.HasExplicitGridExpansionLayout && data.GridExpansionOwnedCells != null)
        {
            foreach (var cell in data.GridExpansionOwnedCells)
            {
                var point = cell != null ? new Vector2Int(cell.X, cell.Z) : default;
                if (cell != null && !cells.Contains(point))
                {
                    cells.Add(point);
                }
            }
        }

        var explicitLayout = cells.Count > 0;
        if (mining.GridExpansionCount == data.GridExpansionCount && mining.HasExplicitGridExpansionLayout == explicitLayout
            && mining.gridExpansionOwnedCells.Count == cells.Count && cells.All(mining.gridExpansionOwnedCells.Contains))
        {
            return;
        }

        SetProperty(mining, "GridExpansionCount", data.GridExpansionCount);
        mining.gridExpansionOwnedCells.Clear();
        mining.gridExpansionOwnedCells.AddRange(cells);
        SetProperty(mining, "HasExplicitGridExpansionLayout", explicitLayout);
        mining.ApplyGridExpansionToWorld(false);
        GridApplies++;
    }

    private static void WarnUnknown(List<string> unknown)
    {
        foreach (var key in unknown.Where(WarnedUnknown.Add))
        {
            Plugin.Log.LogWarning($"no restore owner known for '{key}'; it is kept in the save data only");
        }
    }

    /// <summary>
    /// Runs the participants' captures into a copy of the save object. With <paramref name="ownedFields"/>
    /// only those fields are deep-copied (the participants write them); the rest are shared read-only
    /// references, which spares serialising the whole save (hardware, logs, mails) for a small capture.
    /// </summary>
    private static GameSaveData CaptureInto(IEnumerable<ISaveParticipant> selected, ICollection<string>? ownedFields = null, bool checkpoint = true)
    {
        var participants = selected.ToList();
        var save = SaveManager.Instance!;
        var logger = Debug.unityLogger;
        var wasLogging = logger.logEnabled;
        logger.logEnabled = false;
        try
        {
            if (checkpoint)
            {
                // The lab's checkpoint writes the save object's AiLab field; only captures that include it need it.
                AiLabSession.CaptureCheckpoint();
            }

            var data = ownedFields == null ? JsonUtility.FromJson<GameSaveData>(JsonUtility.ToJson(save.CurrentSaveData)) : PartialCopy(save.CurrentSaveData, ownedFields);
            using (OpenSceneQuery(participants))
            {
                SlowestCapture = CaptureEach(participants, data);
            }

            if (participants.Any(p => p.SaveParticipantId == WorldKeys.HardwareParticipant))
            {
                Hardware.CarrierIds.DropUnsaved(data);
            }

            return data;
        }
        finally
        {
            logger.logEnabled = wasLogging;
        }
    }

    /// <summary>
    /// A query scope caches lookups for the hardware capture, which asks for many types (one scan of the
    /// scene shared by all of them). Without hardware the few lookups left run as per-type finds.
    /// </summary>
    private static SaveCaptureSceneQuery? OpenSceneQuery(List<ISaveParticipant> participants)
    {
        return participants.Any(p => p.SaveParticipantId == WorldKeys.HardwareParticipant) ? SaveCaptureSceneQuery.Begin() : null;
    }

    /// <summary>Runs every participant's capture and returns the slowest one as "id:ms".</summary>
    private static string CaptureEach(List<ISaveParticipant> participants, GameSaveData data)
    {
        var watch = new System.Diagnostics.Stopwatch();
        var slowest = "-";
        var slowestMs = 0.0;
        foreach (var participant in participants)
        {
            watch.Restart();
            CaptureOne(participant, data);
            var spent = watch.Elapsed.TotalMilliseconds;
            ParticipantMs[participant.SaveParticipantId] = spent;
            slowest = spent > slowestMs ? participant.SaveParticipantId : slowest;
            slowestMs = Math.Max(slowestMs, spent);
        }

        return $"{slowest}:{slowestMs:0.0}";
    }

    private static void CaptureOne(ISaveParticipant participant, GameSaveData data)
    {
        try
        {
            participant.Capture(data);
        }
        catch (Exception ex)
        {
            Plugin.Log.LogWarning($"capture failed for {participant.SaveParticipantId}: {ex.Message}");
        }
    }

    private static GameSaveData PartialCopy(GameSaveData source, ICollection<string> ownedFields)
    {
        var owned = new GameSaveData();
        foreach (var field in AllFields.Where(f => ownedFields.Contains(f.Name)))
        {
            field.SetValue(owned, field.GetValue(source));
        }

        var copy = JsonUtility.FromJson<GameSaveData>(JsonUtility.ToJson(owned));
        foreach (var field in AllFields.Where(f => !ownedFields.Contains(f.Name)))
        {
            field.SetValue(copy, field.GetValue(source));
        }

        return copy;
    }

    private static FieldInfo? Field(string name)
    {
        if (!Fields.TryGetValue(name, out var field))
        {
            field = typeof(GameSaveData).GetField(name, BindingFlags.Public | BindingFlags.Instance);
            Fields[name] = field;
        }

        return field;
    }

    /// <summary>Ids of the live save participants, in the game's order.</summary>
    public static List<string> ParticipantIds() => Participants().Select(p => p.SaveParticipantId).ToList();

    private static List<ISaveParticipant>? _participants;
    private static int _participantsFrame = -1;

    /// <summary>The live participants in the game's order; resolved once per frame (several captures can share a frame).</summary>
    private static List<ISaveParticipant> Participants()
    {
        if (_participants != null && _participantsFrame == Time.frameCount)
        {
            return _participants;
        }

        var coordinator = SaveManager.Instance!.persistenceCoordinator;
        coordinator.EnsureOrder();
        _participants = coordinator.participants.Where(p => !PersistenceCoordinator.IsUnavailable(p)).ToList();
        _participantsFrame = Time.frameCount;
        return _participants;
    }

    private static bool HasLoadedDataOrSession(this SaveManager save) => save.hasActiveSessionState || save.HasLoadedData;
}
