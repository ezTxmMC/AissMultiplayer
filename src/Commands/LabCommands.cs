using System;
using System.Collections.Generic;
using System.Reflection;
using AIStartupSimulator.DataCenter.Economy;
using AIStartupSimulator.DataCenter.Runtime.Computer;
using HarmonyLib;
using Newtonsoft.Json.Linq;

namespace AissMultiplayer.Commands;

/// <summary>
/// AI Lab training runs on the host: its CU task, epochs and completion are host simulation. A guest's
/// start/stop/save/discard/delete/rename clicks are sent as commands carrying the guest's wizard
/// configuration, and the host runs the same <see cref="AiLabSession"/> methods.
/// </summary>
[HarmonyPatch]
internal static class LabCommands
{
    public const string SentMessage = "Sent to the host; training starts there.";

    /// <summary>Fields a lab command reads on the host: datasets, models, money and the compute the run needs.</summary>
    public static readonly string[] DependsOn =
    {
        "AiLab", "ModelRecords", "LastModelRunId", "IntelligencePoints", "WalletBalance", "BronzeDatasetAmount", "SilverDatasetAmount",
        "GoldDatasetAmount", "DatasetBuckets", "DatasetPacks", "HardwareLayout",
    };

    public static IEnumerable<(string Verb, Func<JObject, CommandOutcome> Handler)> Handlers()
    {
        yield return ("lab.start", Start);
        yield return ("lab.stop", _ => Run(s => s.StopTraining(), "training stopped"));
        yield return ("lab.save", args => Save(CommandArgs.OptionalText(args, "name") ?? string.Empty));
        yield return ("lab.discard", _ => Run(s => s.DiscardCompletedModel(), "result discarded"));
        yield return ("lab.delete", args => Delete(CommandArgs.Integer(args, "runId")));
        yield return ("lab.rename", args => Rename(CommandArgs.Integer(args, "runId"), CommandArgs.Text(args, "name")));
    }

    /// <summary>Everything the host needs to start the run the guest configured.</summary>
    public static JObject Config(AiLabSession session)
    {
        var parameters = new JObject();
        foreach (var pair in session.Parameters)
        {
            parameters[pair.Key] = pair.Value;
        }

        return new JObject
        {
            ["type"] = session.SelectedType ?? string.Empty,
            ["arch"] = session.SelectedArchitectureId ?? string.Empty,
            ["dataset"] = session.SelectedDatasetProfileId ?? string.Empty,
            ["scale"] = session.ScaleIndex,
            ["depth"] = session.ArchitectureDepthPercent,
            ["width"] = session.ArchitectureWidthPercent,
            ["opt"] = (int)session.OptimizationMode,
            ["quant"] = (int)session.DeploymentQuantization,
            ["bronze"] = session.BronzePercent,
            ["silver"] = session.SilverPercent,
            ["gold"] = session.GoldPercent,
            ["cu"] = session.CuPercent,
            ["params"] = parameters,
        };
    }

    private static CommandOutcome Start(JObject args)
    {
        var session = AiLabSession.Shared();
        if (session.IsTraining)
        {
            return CommandOutcome.Fail("a training run is already in progress on the host");
        }

        if (session.HasPendingCompletion)
        {
            return CommandOutcome.Fail("save or discard the finished model first");
        }

        var type = CommandArgs.Text(args, "type");
        session.SelectType(type);
        if (session.SelectedType != type)
        {
            return CommandOutcome.Fail($"model type '{type}' is not available on the host");
        }

        ApplyConfig(session, args);
        if (!session.StartTraining(out var error))
        {
            return CommandOutcome.Fail(error ?? "training could not start");
        }

        return new CommandOutcome(true, $"training {session.SelectedType} started (run {session.TrainingRunId})", "AiLab");
    }

    private static void ApplyConfig(AiLabSession session, JObject args)
    {
        var architecture = CommandArgs.OptionalText(args, "arch");
        if (!string.IsNullOrEmpty(architecture))
        {
            session.SelectNamedArchitecture(architecture);
        }

        var dataset = CommandArgs.OptionalText(args, "dataset");
        if (!string.IsNullOrEmpty(dataset))
        {
            session.SelectDatasetProfile(dataset);
        }

        session.SetScaleIndex(CommandArgs.Integer(args, "scale", 0, 64));
        session.SetArchitecture(CommandArgs.Number(args, "depth", 0f, 100f), CommandArgs.Number(args, "width", 0f, 100f));
        session.SetOptimizationMode(CommandArgs.Enum<AiLabOptimizationMode>(args, "opt"));
        session.SetDeploymentQuantization(CommandArgs.Enum<ModelQuantizationMode>(args, "quant"));
        session.SetDatasetMix(CommandArgs.Number(args, "bronze", 0f, 100f), CommandArgs.Number(args, "silver", 0f, 100f), CommandArgs.Number(args, "gold", 0f, 100f));
        session.SetCuPercent(CommandArgs.Number(args, "cu", 0f, 100f));
        if (args["params"] is not JObject parameters)
        {
            return;
        }

        foreach (var property in parameters.Properties())
        {
            var value = parameters[property.Name]?.Type is JTokenType.Float or JTokenType.Integer ? CommandArgs.Number(parameters, property.Name) : float.NaN;
            if (!float.IsNaN(value))
            {
                session.SetParameter(property.Name, value);
            }
        }
    }

    private static CommandOutcome Save(string name)
    {
        var session = AiLabSession.Shared();
        if (!session.HasPendingCompletion)
        {
            return CommandOutcome.Fail("there is no finished model to save");
        }

        session.SaveCompletedModel(name);
        return new CommandOutcome(true, $"model '{session.LastSavedModelName}' saved", "AiLab", "ModelRecords", "LastModelRunId", "IntelligencePoints", "FacilityCurrentXp", "WalletBalance");
    }

    private static CommandOutcome Delete(int runId)
    {
        AiLabSession.Shared().DeleteModel(runId);
        return new CommandOutcome(true, $"model {runId} deleted", "AiLab", "ModelRecords");
    }

    private static CommandOutcome Rename(int runId, string name)
    {
        var ok = AiLabSession.Shared().RenameModel(runId, name);
        return ok ? new CommandOutcome(true, $"model {runId} renamed", "AiLab", "ModelRecords") : CommandOutcome.Fail($"model {runId} could not be renamed");
    }

    private static CommandOutcome Run(Action<AiLabSession> action, string message)
    {
        action(AiLabSession.Shared());
        return new CommandOutcome(true, message, "AiLab");
    }

    [HarmonyPatch(typeof(AiLabSession), nameof(AiLabSession.StartTraining))]
    [HarmonyPrefix]
    private static bool GuestStart(AiLabSession __instance, ref string error, ref bool __result)
    {
        if (!GuestCommands.TryForward("lab.start", Config(__instance), LabMirror.OnStartResult))
        {
            return true;
        }

        error = SentMessage;
        __result = false;
        return false;
    }

    [HarmonyPatch(typeof(AiLabSession), nameof(AiLabSession.StopTraining))]
    [HarmonyPrefix]
    private static bool GuestStop() => !GuestCommands.TryForward("lab.stop", new JObject());

    [HarmonyPatch(typeof(AiLabSession), nameof(AiLabSession.SaveCompletedModel))]
    [HarmonyPrefix]
    private static bool GuestSave(string requestedName) => !GuestCommands.TryForward("lab.save", new JObject { ["name"] = requestedName ?? string.Empty });

    [HarmonyPatch(typeof(AiLabSession), nameof(AiLabSession.DiscardCompletedModel))]
    [HarmonyPrefix]
    private static bool GuestDiscard() => !GuestCommands.TryForward("lab.discard", new JObject());

    [HarmonyPatch(typeof(AiLabSession), nameof(AiLabSession.DeleteModel))]
    [HarmonyPrefix]
    private static bool GuestDelete(int runId) => !GuestCommands.TryForward("lab.delete", new JObject { ["runId"] = runId });

    [HarmonyPatch(typeof(AiLabSession), nameof(AiLabSession.RenameModel))]
    [HarmonyPrefix]
    private static bool GuestRename(int runId, string name, ref bool __result)
    {
        if (string.IsNullOrWhiteSpace(name) || !GuestCommands.TryForward("lab.rename", new JObject { ["runId"] = runId, ["name"] = name }))
        {
            return true;
        }

        __result = true;
        return false;
    }
}

/// <summary>A guest must not touch the training session prefs: both test instances share one Wine prefix's PlayerPrefs.</summary>
[HarmonyPatch]
internal static class GuestLabPrefsPatch
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        var prefs = AccessTools.TypeByName("AIStartupSimulator.DataCenter.Runtime.Computer.AiStudioTrainingSessionPrefs");
        if (prefs == null)
        {
            yield break;
        }

        foreach (var name in new[] { "Save", "Clear" })
        {
            var method = AccessTools.Method(prefs, name);
            if (method != null)
            {
                yield return method;
            }
        }
    }

    private static bool Prefix() => !Session.MpSession.IsClient;
}
