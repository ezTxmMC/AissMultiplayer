using System.Collections.Generic;
using UnityEngine;

namespace AissMultiplayer.Players;

/// <summary>Short history of timestamped poses for smooth rendering slightly in the past.</summary>
internal sealed class PoseBuffer
{
    private const int Capacity = 32;

    private readonly List<(float Time, PlayerPose Pose)> _samples = new(Capacity);

    public void Push(float time, PlayerPose pose)
    {
        if (_samples.Count == Capacity)
        {
            _samples.RemoveAt(0);
        }

        _samples.Add((time, pose));
    }

    public bool TrySample(float time, out PlayerPose pose)
    {
        pose = default;
        if (_samples.Count == 0)
        {
            return false;
        }

        if (time <= _samples[0].Time || _samples.Count == 1)
        {
            pose = _samples[0].Pose;
            return true;
        }

        for (var i = 1; i < _samples.Count; i++)
        {
            if (_samples[i].Time < time)
            {
                continue;
            }

            var (fromTime, from) = _samples[i - 1];
            var (toTime, to) = _samples[i];
            var t = Mathf.InverseLerp(fromTime, toTime, time);
            pose = new PlayerPose(Vector3.Lerp(from.Position, to.Position, t), Mathf.LerpAngle(from.Yaw, to.Yaw, t), Mathf.Lerp(from.Pitch, to.Pitch, t));
            return true;
        }

        pose = _samples[_samples.Count - 1].Pose;
        return true;
    }
}
