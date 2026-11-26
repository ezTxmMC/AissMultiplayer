using System;
using System.Collections.Generic;
using System.Linq;
using AIStartupSimulator.DataCenter.Communications;
using AIStartupSimulator.DataCenter.Interaction;
using AIStartupSimulator.DataCenter.Runtime.Computer;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace AissMultiplayer.Commands;

/// <summary>
/// Compute jobs are host simulation: their progress, lifecycle, drive I/O and rewards advance only on the
/// host, and a guest's ComputeJobs edit would make the host reload every running job. Every player action on
/// a job (manual work, labelling strokes and saves, model assignment, archive, drive upload, the intake policy,
/// accepting or rejecting the contract mail) therefore runs on the host as a command; the guest's own scene is
/// not changed, the result arrives as a world update. Vision brush strokes are the exception: they are drawn
/// locally at once (a prediction) and sent in batches, and the host applies the same strokes to its mask.
/// </summary>
[HarmonyPatch]
internal static class JobCommands
{
    public const int MaxStrokesPerBatch = 256;
    private const float StrokeBatchSeconds = 0.15f;

    /// <summary>What finishing a job can touch (rewards, datasets, contract mail, day counters).</summary>
    private static readonly string[] RewardKeys =
    {
        "ComputeJobs", "SettledComputeJobIds", "WalletBalance", "DatasetPacks", "DatasetBuckets", "BronzeDatasetAmount", "SilverDatasetAmount",
        "GoldDatasetAmount", "IntelligencePoints", "FacilityCurrentXp", "Mails", "ResearchProgress", "ActivityLogs", "DailyRevenueAccumulated",
        "DailyRequestRevenue", "DailyCollectedDataMb", "DailyManualRequestsCompleted", "DailyRequestsReceived",
    };

    private static readonly string[] JobKeys = { "ComputeJobs", "SettledComputeJobIds" };
    private static readonly string[] PolicyKeys = { "PausedIntakeTypes", "ExcludedIntakeTypes", "PreferredBatchSizeVis", "PreferredBatchSizeAud", "PreferredBatchSizeLlm", "PreferredBatchSizeImg", "PreferredBatchSizeRl", "PreferredBatchSizeEdge", "PreferredBatchSizeAgi" };
    private static readonly string[] MailKeys = { "ComputeJobs", "Mails", "ActivityLogs" };
    private static readonly string[] DependsOn = { "ComputeJobs", "Mails", "ModelRecords", "UnlockedResearchIds" };
    private static readonly string[] AssignDeps = { "ComputeJobs", "ModelRecords", "HardwareLayout", "Services" };

    private static readonly List<JArray> PendingStrokes = new();
    private static string _strokeJob = string.Empty;
    private static int _strokeFile = -1;
    private static float _strokeSince = -1f;

    public static IEnumerable<CommandSpec> Specs()
    {
        yield return new CommandSpec("job.manual", ManualTask, DependsOn);
        yield return new CommandSpec("vision.strokes", Strokes, DependsOn);
        yield return new CommandSpec("vision.save", SaveVisionFile, DependsOn);
        yield return new CommandSpec("job.assign", Assign, AssignDeps);
        yield return new CommandSpec("job.agent", args => WithJob(args, (m, id) => SetAgent(m, id, CommandArgs.Flag(args, "on"))), DependsOn);
        yield return new CommandSpec("job.archive", args => WithJob(args, Archive), DependsOn);
        yield return new CommandSpec("job.sataUpload", args => WithJob(args, StartUpload), DependsOn);
        yield return new CommandSpec("job.disconnect", args => WithJob(args, Disconnect), DependsOn);
        yield return new CommandSpec("jobs.batchSize", BatchSize, PolicyKeys);
        yield return new CommandSpec("jobs.intake", Intake, PolicyKeys);
        yield return new CommandSpec("mail.accept", args => Mail(args, accept: true), DependsOn);
        yield return new CommandSpec("mail.reject", args => Mail(args, accept: false), DependsOn);
    }

    /// <summary>Guest: sends batched strokes once the batch is old enough (called every frame while playing).</summary>
    public static void Tick()
    {
        if (PendingStrokes.Count > 0 && Time.realtimeSinceStartup - _strokeSince >= StrokeBatchSeconds)
        {
            FlushStrokes();
        }
    }

    /// <summary>Guest: sends the strokes drawn so far; a save or completion is sent after them, so the host's mask has them first.</summary>
    public static void FlushStrokes()
    {
        if (PendingStrokes.Count == 0)
        {
            return;
        }

        var args = new JObject { ["jobId"] = _strokeJob, ["file"] = _strokeFile, ["s"] = new JArray(PendingStrokes) };
        PendingStrokes.Clear();
        _strokeSince = -1f;
        GuestCommands.TryForward("vision.strokes", args);
    }

    // --- host handlers ------------------------------------------------------------------------------

    private static CommandOutcome ManualTask(JObject args)
    {
        var manager = Manager();
        var id = CommandArgs.Text(args, "jobId");
        if (!manager.activeJobs.TryGetValue(id, out var job) || job == null)
        {
            return CommandOutcome.Fail($"job {id} does not exist on the host");
        }

        var before = (job.completedTasks, job.visionFiles?.Count(f => f.Saved) ?? 0);
        manager.CompleteManualTask(id);
        if ((job.completedTasks, job.visionFiles?.Count(f => f.Saved) ?? 0) == before)
        {
            return CommandOutcome.Fail($"the host did not accept the work on {job.label} ({job.lifecycleState}, {job.completedTasks}/{job.totalTasks})");
        }

        return new CommandOutcome(true, $"work recorded on {job.label}: {job.completedTasks}/{job.totalTasks}", RewardKeys);
    }

    /// <summary>Applies a batch of brush segments to the host's mask. No immediate broadcast: the masks are large and the periodic commit carries them.</summary>
    private static CommandOutcome Strokes(JObject args)
    {
        var manager = Manager();
        var id = CommandArgs.Text(args, "jobId");
        var file = CommandArgs.Integer(args, "file", -1, 4096);
        if (args["s"] is not JArray segments || segments.Count > MaxStrokesPerBatch)
        {
            return CommandOutcome.Fail("bad stroke batch");
        }

        var applied = 0;
        foreach (var segment in segments.OfType<JArray>().Where(a => a.Count == 6))
        {
            var values = new JObject { ["sx"] = segment[0], ["sy"] = segment[1], ["ex"] = segment[2], ["ey"] = segment[3], ["r"] = segment[4], ["a"] = segment[5] };
            applied += manager.ApplyVisionPlayerStrokeSegment(id, CommandArgs.Integer(values, "sx", 0, 16384), CommandArgs.Integer(values, "sy", 0, 16384),
                CommandArgs.Integer(values, "ex", 0, 16384), CommandArgs.Integer(values, "ey", 0, 16384), CommandArgs.Integer(values, "r", 1, 256), file,
                CommandArgs.Number(values, "a", 0.05f, 20f)) ? 1 : 0;
        }

        return new CommandOutcome(true, $"{applied}/{segments.Count} strokes applied");
    }

    private static CommandOutcome SaveVisionFile(JObject args)
    {
        var manager = Manager();
        var id = CommandArgs.Text(args, "jobId");
        var file = CommandArgs.Integer(args, "file", 0, 4096);
        if (manager.TrySaveVisionFile(id, file))
        {
            return new CommandOutcome(true, $"image {file + 1} of {id} saved", RewardKeys);
        }

        var job = manager.GetJob(id);
        var state = job == null ? null : manager.GetVisionFile(job, file);
        var progress = state?.Work?.Progress ?? 0f;
        return CommandOutcome.Fail(state?.Saved == true ? "that image was already saved" : $"the host's copy of image {file + 1} is labelled {progress:P0}; keep labelling");
    }

    private static CommandOutcome Assign(JObject args)
    {
        var manager = Manager();
        var id = CommandArgs.Text(args, "jobId");
        var model = CommandArgs.Text(args, "modelId");
        var ip = CommandArgs.Number(args, "ip", 0f);
        var vram = CommandArgs.Number(args, "vram", 0f, 100_000f);
        var cu = CommandArgs.Number(args, "cu", 0f, 1_000_000f);
        if (!manager.CanAssignModel(id, model, cu, vram))
        {
            return CommandOutcome.Fail("the host has not enough free compute or VRAM for that model (or the job cannot take one now)");
        }

        manager.AssignModelToJob(id, model, ip, vram, cu);
        return manager.activeJobs.TryGetValue(id, out var job) && job.assignedModelId == model
            ? new CommandOutcome(true, $"model assigned to {job.label}", JobKeys)
            : CommandOutcome.Fail("the model could not be assigned on the host");
    }

    private static CommandOutcome SetAgent(ComputeJobManager manager, string id, bool on)
    {
        manager.SetAgentAssigned(id, on);
        return manager.activeJobs[id].isAgentAssigned == on
            ? new CommandOutcome(true, on ? "agent assigned" : "agent unassigned", JobKeys)
            : CommandOutcome.Fail("the job cannot take an agent now");
    }

    private static CommandOutcome Archive(ComputeJobManager manager, string id)
    {
        manager.RemoveJob(id);
        return manager.activeJobs.ContainsKey(id)
            ? CommandOutcome.Fail("the job is not settled yet on the host and cannot be archived")
            : new CommandOutcome(true, "job archived", JobKeys);
    }

    private static CommandOutcome StartUpload(ComputeJobManager manager, string id) =>
        manager.TryStartSataDriveUpload(id) ? new CommandOutcome(true, "writing the results to the drive", JobKeys) : CommandOutcome.Fail("the drive upload cannot start now on the host");

    private static CommandOutcome Disconnect(ComputeJobManager manager, string id)
    {
        manager.DisconnectJob(id);
        return new CommandOutcome(true, "job disconnected", JobKeys);
    }

    private static CommandOutcome BatchSize(JObject args)
    {
        Manager().SetPreferredSizeForType(CommandArgs.Text(args, "type"), CommandArgs.Number(args, "size", 1f, 1_000_000f));
        return new CommandOutcome(true, "intake batch size set", PolicyKeys);
    }

    private static CommandOutcome Intake(JObject args)
    {
        Manager().SetIntakeTypeEnabled(CommandArgs.Text(args, "type"), CommandArgs.Flag(args, "on"));
        return new CommandOutcome(true, "intake policy set", PolicyKeys);
    }

    private static CommandOutcome Mail(JObject args, bool accept)
    {
        var id = CommandArgs.Text(args, "requestId");
        var session = HostClientOperations();
        if (session == null)
        {
            return CommandOutcome.Fail("the host has no client operations");
        }

        var ok = accept ? session.AcceptRequest(id) : session.RejectRequest(id);
        if (!ok)
        {
            return CommandOutcome.Fail(accept ? $"request {id} cannot be accepted (already rejected, locked or gone)" : $"request {id} cannot be rejected (already accepted or answered)");
        }

        return new CommandOutcome(true, accept ? $"request {id} accepted" : $"request {id} rejected", MailKeys);
    }

    private static CommandOutcome WithJob(JObject args, Func<ComputeJobManager, string, CommandOutcome> action)
    {
        var manager = Manager();
        var id = CommandArgs.Text(args, "jobId");
        return manager.activeJobs.ContainsKey(id) ? action(manager, id) : CommandOutcome.Fail($"job {id} does not exist on the host");
    }

    private static ComputeJobManager Manager() => ComputeJobManager.Instance ?? throw new InvalidOperationException("the host has no job manager");

    private static ClientOperationsSession? HostClientOperations()
    {
        var hub = UnityEngine.Object.FindAnyObjectByType<DesktopAppServiceHub>(FindObjectsInactive.Include);
        if (hub != null)
        {
            return hub.GetClientOperationsSession();
        }

        var manager = ComputeJobManager.Instance;
        var mail = MailManager.Instance;
        return manager != null && mail != null ? new ClientOperationsSession(new ComputeJobManagerClientStore(manager), new MailManagerClientStore(mail)) : null;
    }

    // --- guest prefixes -----------------------------------------------------------------------------

    private static bool Forward(string verb, JObject args, string? notice = null)
    {
        if (!GuestCommands.ShouldForward)
        {
            return false;
        }

        FlushStrokes();
        return GuestCommands.TryForward(verb, args, notice: notice);
    }

    [HarmonyPatch(typeof(ComputeJobManager), nameof(ComputeJobManager.CompleteManualTask))]
    [HarmonyPrefix]
    private static bool GuestManualTask(string jobId) => !Forward("job.manual", new JObject { ["jobId"] = jobId ?? string.Empty });

    /// <summary>The stroke is drawn locally (the brush must feel immediate) and queued for the host.</summary>
    [HarmonyPatch(typeof(ComputeJobManager), nameof(ComputeJobManager.ApplyVisionPlayerStrokeSegment))]
    [HarmonyPrefix]
    private static void GuestStrokeSegment(string jobId, int startX, int startY, int endX, int endY, int radius, int fileIndex, float brushAspect) =>
        QueueStroke(jobId, fileIndex, startX, startY, endX, endY, radius, brushAspect);

    [HarmonyPatch(typeof(ComputeJobManager), nameof(ComputeJobManager.ApplyVisionPlayerStroke))]
    [HarmonyPrefix]
    private static void GuestStroke(string jobId, int centerX, int centerY, int radius) =>
        QueueStroke(jobId, -1, centerX, centerY, centerX, centerY, radius, 1f);

    private static void QueueStroke(string jobId, int file, int sx, int sy, int ex, int ey, int radius, float aspect)
    {
        if (!GuestCommands.ShouldForward || string.IsNullOrEmpty(jobId))
        {
            return;
        }

        if (PendingStrokes.Count > 0 && (jobId != _strokeJob || file != _strokeFile))
        {
            FlushStrokes();
        }

        _strokeJob = jobId;
        _strokeFile = file;
        _strokeSince = _strokeSince < 0f ? Time.realtimeSinceStartup : _strokeSince;
        PendingStrokes.Add(new JArray(sx, sy, ex, ey, radius, aspect));
        if (PendingStrokes.Count >= MaxStrokesPerBatch)
        {
            FlushStrokes();
        }
    }

    /// <summary>The save is checked against the guest's own mask first (no request for an image that is not done), then decided by the host.</summary>
    [HarmonyPatch(typeof(ComputeJobManager), nameof(ComputeJobManager.TrySaveVisionFile))]
    [HarmonyPrefix]
    private static bool GuestSaveVisionFile(ComputeJobManager __instance, string jobId, int fileIndex, ref bool __result)
    {
        if (!GuestCommands.ShouldForward)
        {
            return true;
        }

        var job = __instance.GetJob(jobId);
        var file = job == null ? null : __instance.GetVisionFile(job, fileIndex);
        __result = file != null && !file.Saved && file.Work != null && file.Work.Progress >= 0.98f
            && Forward("vision.save", new JObject { ["jobId"] = jobId, ["file"] = fileIndex }, "image sent to the host to save");
        return false;
    }

    [HarmonyPatch(typeof(ComputeJobManager), nameof(ComputeJobManager.AssignModelToJob))]
    [HarmonyPrefix]
    private static bool GuestAssign(string jobId, string modelId, float ip, float vram, float computeUnits) =>
        !Forward("job.assign", new JObject { ["jobId"] = jobId ?? string.Empty, ["modelId"] = modelId ?? string.Empty, ["ip"] = ip, ["vram"] = vram, ["cu"] = computeUnits },
            "model assignment sent to the host");

    [HarmonyPatch(typeof(ComputeJobManager), nameof(ComputeJobManager.SetAgentAssigned))]
    [HarmonyPrefix]
    private static bool GuestAgent(string id, bool assigned) => !Forward("job.agent", new JObject { ["jobId"] = id ?? string.Empty, ["on"] = assigned });

    [HarmonyPatch(typeof(ComputeJobManager), nameof(ComputeJobManager.RemoveJob))]
    [HarmonyPrefix]
    private static bool GuestArchive(string id) => !Forward("job.archive", new JObject { ["jobId"] = id ?? string.Empty });

    [HarmonyPatch(typeof(ComputeJobManager), nameof(ComputeJobManager.TryStartSataDriveUpload))]
    [HarmonyPrefix]
    private static bool GuestUpload(string jobId, ref bool __result)
    {
        if (!Forward("job.sataUpload", new JObject { ["jobId"] = jobId ?? string.Empty }, "drive upload sent to the host"))
        {
            return true;
        }

        __result = true;
        return false;
    }

    [HarmonyPatch(typeof(ComputeJobManager), nameof(ComputeJobManager.DisconnectJob))]
    [HarmonyPrefix]
    private static bool GuestDisconnect(string id) => !Forward("job.disconnect", new JObject { ["jobId"] = id ?? string.Empty });

    /// <summary>Sent as the wanted value, so a repeated or late command cannot step the size twice.</summary>
    [HarmonyPatch(typeof(ComputeJobManager), nameof(ComputeJobManager.SetPreferredSizeForType))]
    [HarmonyPrefix]
    private static bool GuestBatchSize(string type, float sizeMb) =>
        !Forward("jobs.batchSize", new JObject { ["type"] = type ?? string.Empty, ["size"] = float.IsNaN(sizeMb) || float.IsInfinity(sizeMb) ? 1f : sizeMb });

    [HarmonyPatch(typeof(ComputeJobManager), nameof(ComputeJobManager.SetIntakeTypeEnabled))]
    [HarmonyPrefix]
    private static bool GuestIntake(string type, bool enabled) => !Forward("jobs.intake", new JObject { ["type"] = type ?? string.Empty, ["on"] = enabled });

    [HarmonyPatch(typeof(ClientOperationsSession), nameof(ClientOperationsSession.AcceptRequest))]
    [HarmonyPrefix]
    private static bool GuestAccept(string requestId, ref bool __result)
    {
        if (!Forward("mail.accept", new JObject { ["requestId"] = requestId ?? string.Empty }, "accepting the request on the host"))
        {
            return true;
        }

        __result = true;
        return false;
    }

    [HarmonyPatch(typeof(ClientOperationsSession), nameof(ClientOperationsSession.RejectRequest))]
    [HarmonyPrefix]
    private static bool GuestReject(string requestId, ref bool __result)
    {
        if (!Forward("mail.reject", new JObject { ["requestId"] = requestId ?? string.Empty }, "rejecting the request on the host"))
        {
            return true;
        }

        __result = true;
        return false;
    }
}
