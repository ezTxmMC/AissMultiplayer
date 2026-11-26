using System;
using System.Reflection;
using AIStartupSimulator.DataCenter.Interaction;
using AIStartupSimulator.DataCenter.Runtime.AI;
using AIStartupSimulator.DataCenter.Runtime.Computer;
using AIStartupSimulator.DataCenter.Runtime.Systems;
using UnityEngine;

namespace AissMultiplayer.Commands;

/// <summary>
/// Shows the host's AI Lab run on a guest. The guest's own lab never ticks (training is host
/// simulation); when the shared <c>AiLab</c> checkpoint changes it is loaded into the existing session
/// object (the lab app keeps a reference to it) and the training task bar mirrors the host's.
/// </summary>
internal static class LabMirror
{
    private const string TrainingTask = "AI_STUDIO_TRAINING";
    private static readonly Color TaskColor = new(0.1f, 0.75f, 0.38f);
    private static readonly FieldInfo? ChangedField = typeof(AiLabSession).GetField("Changed", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

    public static int Applied { get; private set; }

    /// <summary>Loads the checkpoint the restore just wrote into the save object.</summary>
    public static void Apply()
    {
        var checkpoint = SaveManager.Instance?.CurrentSaveData?.AiLab;
        if (checkpoint == null)
        {
            return;
        }

        var session = AiLabSession.Shared();
        session.RestoreCheckpoint(checkpoint);
        session.deferredTaskRestore = null;
        MirrorTask(session, checkpoint);
        Applied++;
        (ChangedField?.GetValue(session) as Action)?.Invoke();
    }

    /// <summary>
    /// The game creates the model vault lazily (when the OS boots or a model is saved), so a guest that
    /// never saved one has no vault to restore the host's records into. Creating it the game's way loads
    /// the records the restore just wrote into the save object.
    /// </summary>
    public static void EnsureVault()
    {
        if (ModelVaultManager.Instance != null)
        {
            return;
        }

        var vault = AiLabSession.ResolveModelVault();
        Plugin.Log.LogInfo($"model vault created for the host's records: {vault.Records.Count} records");
    }

    public static void OnStartResult(bool ok, string message)
    {
        if (ok)
        {
            return;
        }

        Plugin.Log.LogInfo($"AI Lab start refused by the host: {message}");
    }

    private static void MirrorTask(AiLabSession session, AiLabCheckpoint checkpoint)
    {
        var resources = CUResourceManager.Instance;
        if (resources == null)
        {
            return;
        }

        if (!checkpoint.Running)
        {
            resources.RemoveTask(TrainingTask);
            return;
        }

        var projection = session.activeProjection;
        resources.RegisterOrUpdateTask(TrainingTask, session.SelectedType, projection.AllocatedCu, Mathf.Max(0.01f, checkpoint.Remaining), TaskColor, projection.RequiredVramGb);
    }
}
