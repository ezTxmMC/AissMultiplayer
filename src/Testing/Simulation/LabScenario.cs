using System.Collections;
using System.Linq;
using AissMultiplayer.Commands;
using AissMultiplayer.Session;
using AIStartupSimulator.DataCenter.Economy;
using AIStartupSimulator.DataCenter.Interaction;
using AIStartupSimulator.DataCenter.Runtime.AI;
using AIStartupSimulator.DataCenter.Runtime.Computer;
using AIStartupSimulator.DataCenter.Runtime.Systems;
using UnityEngine;

namespace AissMultiplayer.Testing.Simulation;

/// <summary>
/// S14: a guest starts AI Lab training; the run starts on the host (its CU task appears), the guest's
/// lab shows it running, it completes on the host, the guest saves the model, and the record and the
/// intelligence points arrive on both sides.
/// </summary>
internal static class LabScenario
{
    private const string S = "S14";
    private const string TrainingTask = "AI_STUDIO_TRAINING";
    private const string ModelName = "mp-test";
    private const double DatasetMb = 200_000;

    public static IEnumerator Training(TestRun run)
    {
        yield return run.Begin(S);
        yield return TestRun.Settle(3f);
        yield return run.IsHost ? HostTrains(run) : GuestStarts(run);
    }

    private static IEnumerator HostTrains(TestRun run)
    {
        var type = PrepareHost();
        SimSupport.EnsureShopOpen();
        SimSupport.SetSpeed(60f);
        yield return TestRun.Settle(6f);
        var ipBefore = TestProbe.IntelligencePoints();
        var trainedBefore = MiningOperationController.Instance?.DailyTrainingCompleted ?? 0;
        TestLink.Publish("S14.ready", type ?? "none");
        yield return TestRun.WaitUntil(() => Task() != null, 30f, "host training task", new TestValue());
        var task = Task();
        run.Check(S, "the guest's start reached the host: a training CU task runs there", task != null, $"cu={task?.AllocatedCU} remaining={task?.RemainingSeconds:0.0}s");
        TestLink.Publish("S14.started", task != null ? "1" : "0");
        yield return TestLink.Await("S14.guestSawRun", TestRun.StepTimeout, new TestValue());
        if (task != null)
        {
            // Fast-forward the run: the completion itself is the game's own (Tick sees no time left).
            task.RemainingSeconds = 0f;
        }

        var session = AiLabSession.Shared();
        yield return TestRun.WaitUntil(() => session.HasPendingCompletion, 30f, "host training completed", new TestValue());
        run.Check(S, "training completed on the host", session.HasPendingCompletion, $"gain={session.PendingIpGain:0.00}");
        MpSession.Instance!.Host!.CommitSimulationNow();
        TestLink.Publish("S14.completed", TestProbe.Num(session.PendingIpGain));
        yield return TestRun.WaitUntil(() => HasModel(), 30f, "model saved on the host", new TestValue());
        yield return TestRun.Settle(4f);
        var gained = TestProbe.IntelligencePoints() - ipBefore;
        var trained = (MiningOperationController.Instance?.DailyTrainingCompleted ?? 0) - trainedBefore;
        run.Check(S, "the guest's save created the model record on the host", HasModel(), $"records={ModelVaultManager.Instance?.Records.Count}");
        run.Check(S, "the run counted in the host's day", trained >= 1, $"dailyTrainingCompleted+{trained}");
        TestLink.Publish("S14.host", $"{TestProbe.Num(TestProbe.IntelligencePoints())}|{TestProbe.Num(gained)}");
        SyncScenarios.CheckScene(run, S);
        yield return SyncScenarios.PublishHashes(run, S);
    }

    private static IEnumerator GuestStarts(TestRun run)
    {
        var ready = new TestValue();
        yield return TestLink.Await("S14.ready", TestRun.StepTimeout, ready);
        var type = ready.Text ?? "none";
        var session = AiLabSession.Shared();
        yield return TestRun.WaitUntil(() => session.IsTypeUnlocked(type), 20f, "model type unlocked on the guest", new TestValue());
        session.SelectType(type);
        session.SetCuPercent(100f);
        var results = GuestCommands.Succeeded + GuestCommands.Failures;
        var failures = GuestCommands.Failures;
        var started = session.StartTraining(out var message);
        run.Check(S, "the guest's start is sent to the host instead of running locally", !started && message == LabCommands.SentMessage && CUResourceManager.Instance?.GetActiveTasks().Find(t => t.Id == TrainingTask) == null,
            $"localResult={started} message='{message}'");
        yield return TestRun.WaitUntil(() => GuestCommands.Succeeded + GuestCommands.Failures > results, 20f, "command result", new TestValue());
        run.Check(S, "the host accepted the training command", GuestCommands.Failures == failures && GuestCommands.LastMessage.Contains("started"), $"last='{GuestCommands.LastMessage}'");
        yield return TestLink.Await("S14.started", TestRun.StepTimeout, new TestValue());
        yield return TestRun.WaitUntil(() => session.IsTraining, 20f, "guest lab shows the run", new TestValue());
        run.Check(S, "the guest's lab shows the host's run", session.IsTraining, $"mirrored={LabMirror.Applied} progress={session.GetProgress01():0.00}");
        TestLink.Publish("S14.guestSawRun", "1");
        var completed = new TestValue();
        yield return TestLink.Await("S14.completed", TestRun.StepTimeout, completed);
        yield return TestRun.WaitUntil(() => session.HasPendingCompletion, 30f, "guest lab shows the finished run", new TestValue());
        run.Check(S, "the guest's lab shows the finished run with the host's gain", session.HasPendingCompletion && TestProbe.Num(session.PendingIpGain) == completed.Text,
            $"guestGain={session.PendingIpGain:0.00} hostGain={completed.Text}");
        session.SaveCompletedModel(ModelName);
        var host = new TestValue();
        yield return TestLink.Await("S14.host", TestRun.StepTimeout * 2f, host);
        yield return TestRun.WaitUntil(HasModel, 20f, "model record on the guest", new TestValue());
        yield return TestRun.Settle(4f);
        var hostIp = TestProbe.ParseNum((host.Text ?? "nan").Split('|')[0]);
        run.Check(S, "the saved model is on the guest too", HasModel(), $"records={ModelVaultManager.Instance?.Records.Count}");
        run.Check(S, "intelligence points equal on both sides", System.Math.Abs(TestProbe.IntelligencePoints() - hostIp) < 0.01, $"host={hostIp:0.00} guest={TestProbe.IntelligencePoints():0.00}");
        SyncScenarios.CheckScene(run, S);
        yield return SyncScenarios.CompareHashes(run, S);
    }

    /// <summary>Unlocks a trainable model type and gives it data on the host (test fixture); returns the type.</summary>
    private static string? PrepareHost()
    {
        var session = AiLabSession.Shared();
        var type = session.ModelTypes.FirstOrDefault(session.IsTypeUnlocked) ?? Unlock(session.ModelTypes.FirstOrDefault());
        if (type == null)
        {
            AutoTest.Log($"{S} no model type can be unlocked");
            return null;
        }

        session.SelectType(type);
        var mining = MiningOperationController.Instance;
        mining?.AddDataset(session.CurrentDatasetDomain, DatasetTier.Bronze, DatasetMb);
        mining?.AddDataset(session.CurrentDatasetDomain, DatasetTier.Silver, DatasetMb);
        MpSession.Instance!.NotifyLocalChange(hardware: false);
        AutoTest.Log($"{S} host prepared type {type}: unlocked={session.IsTypeUnlocked(type)} availableCu={session.AvailableTrainingCu:0}");
        return type;
    }

    private static string? Unlock(string? type)
    {
        if (type == null || !AiStudioCatalog.Types.TryGetValue(type, out var definition))
        {
            return null;
        }

        var unlocked = SaveManager.Instance?.CurrentSaveData?.UnlockedResearchIds;
        if (unlocked != null && !string.IsNullOrEmpty(definition.RequiredResearchId) && !unlocked.Contains(definition.RequiredResearchId))
        {
            unlocked.Add(definition.RequiredResearchId);
        }

        return type;
    }

    private static CUTask? Task() => CUResourceManager.Instance?.GetActiveTasks().Find(t => t.Id == TrainingTask);

    private static bool HasModel() => ModelVaultManager.Instance != null && ModelVaultManager.Instance.Records.Any(r => r.ModelName == ModelName);
}
