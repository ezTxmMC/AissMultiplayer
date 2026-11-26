using System.Collections;
using System.Linq;
using AissMultiplayer.Session;
using AIStartupSimulator.DataCenter.Interaction;
using AIStartupSimulator.DataCenter.Runtime.Systems;
using UnityEngine;

namespace AissMultiplayer.Testing.Facility;

/// <summary>
/// S16: both players put the same free GPU into their inventories at the same moment. Whichever edit
/// reaches the host second loses: a refused guest patch or a conflicting host edit rolls that player's
/// inventory back, so the GPU exists exactly once (in one inventory) and the world has it nowhere.
/// </summary>
internal static class InventoryRace
{
    private const string S = "S16";

    public static IEnumerator SameGpu(TestRun run)
    {
        yield return run.Begin(S);
        yield return TestRun.Settle(4f);
        if (run.IsHost && TestProbe.FreeGpus().Count == 0)
        {
            var gpu = FacilityBuilder.NewGpu("gpu_tier1");
            if (gpu != null)
            {
                FacilityBuilder.LayDown(gpu, FacilityBuilder.FreeSpot());
            }

            MpSession.Instance!.NotifyLocalChange(hardware: true);
        }

        var target = new TestValue();
        if (run.IsHost)
        {
            yield return TestRun.Settle(6f);
            var first = TestProbe.FreeGpus().FirstOrDefault();
            TestLink.Publish("S16.gpu", first != null ? TestProbe.VectorText(first.transform.position) : "none");
            target.Text = first != null ? TestProbe.VectorText(first.transform.position) : null;
        }
        else
        {
            yield return TestLink.Await("S16.gpu", TestRun.StepTimeout, target);
        }

        var spot = TestProbe.ParseVector(target.Text);
        var inventory = PlayerInventoryManager.Instance;
        var free = TestProbe.FreeGpus().Count;
        var held = inventory != null ? inventory.TotalGpuCount : -1;
        var rollbacks = Rollbacks();
        yield return run.Begin("S16.go");
        var took = spot != null && inventory != null && TakeNearest(inventory, spot.Value);
        run.Check(S, $"{run.Side} put the GPU into its inventory", took, $"spot={target.Text} free={free} held={held}");
        yield return TestRun.Settle(15f);
        var mine = $"{TestProbe.FreeGpus().Count - free}|{(inventory != null ? inventory.TotalGpuCount : -1) - held}|{Rollbacks() - rollbacks}";
        TestLink.Publish($"S16.{run.Side}", mine);
        var other = new TestValue();
        yield return TestLink.Await($"S16.{(run.IsHost ? "guest" : "host")}", TestRun.StepTimeout, other);
        var theirs = (other.Text ?? "0|0|0").Split('|').Select(TestProbe.ParseInt).ToArray();
        var ours = mine.Split('|').Select(TestProbe.ParseInt).ToArray();
        run.Check(S, $"{run.Side} the GPU left the floor", ours[0] == -1, $"freeDelta={ours[0]}");
        run.Check(S, "the GPU exists in exactly one inventory", ours[1] + theirs[1] == 1, $"mine={mine} other={other.Text}");
        run.Check(S, "exactly one player was rolled back", ours[2] + theirs[2] == 1, $"mine={mine} other={other.Text}");
        SyncScenarios.CheckScene(run, S);
        yield return run.IsHost ? SyncScenarios.PublishHashes(run, S) : SyncScenarios.CompareHashes(run, S);
    }

    /// <summary>What a pickup into the inventory does: the board becomes an inventory stack and leaves the world.</summary>
    internal static bool TakeNearest(PlayerInventoryManager inventory, Vector3 spot)
    {
        var gpu = TestProbe.FreeGpus().OrderBy(g => Vector3.Distance(g.transform.position, spot)).FirstOrDefault();
        if (gpu == null || Vector3.Distance(gpu.transform.position, spot) > 1f || !Store(inventory, gpu))
        {
            return false;
        }

        gpu.gameObject.SetActive(false);
        Object.Destroy(gpu.gameObject);
        MpSession.Instance!.NotifyLocalChange(hardware: true);
        return true;
    }

    private static bool Store(PlayerInventoryManager inventory, GpuBoardInteractable gpu) =>
        inventory.TryStoreGpu(gpu) || inventory.TryStoreGpu(new GpuInventoryStackSaveData
        {
            GpuPrefabId = gpu.GpuPrefabId, DisplayName = gpu.DisplayName, ComputeUnits = gpu.ComputeUnits, VramGb = gpu.VramGb,
            PowerWatts = gpu.PowerWatts, HeatUnits = gpu.HeatUnits, SlotWidth = gpu.SlotWidth, Quantity = 1,
        });

    private static int Rollbacks() => MpSession.Instance?.Host?.InventoryRollbacks ?? MpSession.Instance?.Client?.InventoryRollbacks ?? 0;
}
