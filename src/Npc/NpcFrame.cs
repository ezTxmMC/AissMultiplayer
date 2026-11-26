using System.Collections.Generic;
using AissMultiplayer.Net;
using AIStartupSimulator.DataCenter.Runtime.AI;
using UnityEngine;

namespace AissMultiplayer.Npc;

internal readonly record struct NpcSample(int Id, string Appearance, Vector3 Position, float Yaw, float Speed);

/// <summary>Host-side snapshot of every simulated NPC, streamed so clients can show proxies.</summary>
internal static class NpcFrame
{
    private const int MaxNpcs = 512;

    public static PacketWriter Capture()
    {
        var writer = new PacketWriter(PacketKind.NpcFrame);
        var manager = NpcPopulationManager.Instance;
        var samples = new List<NpcSample>();
        if (manager != null)
        {
            foreach (var npc in manager.activeNpcs)
            {
                if (npc == null || !npc.activeInHierarchy || samples.Count >= MaxNpcs)
                {
                    continue;
                }

                samples.Add(Sample(npc));
            }
        }

        writer.Int(samples.Count);
        foreach (var sample in samples)
        {
            writer.Int(sample.Id).Str(sample.Appearance).Vec(sample.Position).Float(sample.Yaw).Float(sample.Speed);
        }

        return writer;
    }

    public static int CountActive() => NpcPopulationManager.Instance?.activeNpcs.Count ?? 0;

    public static List<NpcSample> Read(PacketReader reader)
    {
        var count = reader.Int();
        PacketReader.Require(count >= 0 && count <= MaxNpcs, "npc count out of range");
        var samples = new List<NpcSample>(count);
        for (var i = 0; i < count; i++)
        {
            var sample = new NpcSample(reader.Int(), reader.Str(), reader.Vec(), reader.Float(), reader.Float());
            PacketReader.Require(PacketReader.IsFinite(sample.Position), "invalid npc position");
            samples.Add(sample);
        }

        return samples;
    }

    private static NpcSample Sample(GameObject npc)
    {
        var controller = npc.GetComponent<NpcAiController>();
        var speed = 0f;
        if (controller != null && controller.agent != null && controller.agent.enabled)
        {
            speed = controller.agent.velocity.magnitude;
        }

        if (controller != null && controller.animator != null && speed <= 0.01f)
        {
            speed = controller.animator.GetFloat(NpcAiController.SpeedHash);
        }

        return new NpcSample(npc.GetHashCode(), NpcPopulationManager.GetAppearanceName(npc), npc.transform.position, npc.transform.eulerAngles.y, speed);
    }
}
