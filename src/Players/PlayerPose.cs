using AissMultiplayer.Net;
using UnityEngine;

namespace AissMultiplayer.Players;

internal readonly record struct PlayerPose(Vector3 Position, float Yaw, float Pitch)
{
    public PacketWriter WriteTo(PacketWriter writer) => writer.Vec(Position).Float(Yaw).Float(Pitch);

    public static PlayerPose Read(PacketReader reader)
    {
        var pose = new PlayerPose(reader.Vec(), reader.Float(), reader.Float());
        PacketReader.Require(PacketReader.IsFinite(pose.Position) && !float.IsNaN(pose.Yaw) && !float.IsNaN(pose.Pitch), "invalid pose");
        return pose;
    }

    /// <summary>Pose of the local first-person rig, or null before the world exists.</summary>
    public static PlayerPose? CaptureLocal()
    {
        var player = GameObject.FindWithTag("Player");
        var camera = Camera.main;
        if (player == null || camera == null)
        {
            return null;
        }

        var pitch = camera.transform.eulerAngles.x;
        return new PlayerPose(player.transform.position, camera.transform.eulerAngles.y, pitch > 180f ? pitch - 360f : pitch);
    }
}
