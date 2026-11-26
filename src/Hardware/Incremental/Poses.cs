using Newtonsoft.Json.Linq;
using UnityEngine;

namespace AissMultiplayer.Hardware.Incremental;

/// <summary>Reads saved poses and save records back into Unity types.</summary>
internal static class Poses
{
    public static Vector3 Position(JObject entry, string field = "Position") =>
        entry[field] is JObject v ? new Vector3((float?)v["x"] ?? 0f, (float?)v["y"] ?? 0f, (float?)v["z"] ?? 0f) : Vector3.zero;

    public static Quaternion Rotation(JObject entry, string field = "Rotation")
    {
        if (entry[field] is not JObject r)
        {
            return Quaternion.identity;
        }

        var rotation = new Quaternion((float?)r["x"] ?? 0f, (float?)r["y"] ?? 0f, (float?)r["z"] ?? 0f, (float?)r["w"] ?? 1f);
        return rotation.x == 0f && rotation.y == 0f && rotation.z == 0f && rotation.w == 0f ? Quaternion.identity : rotation;
    }

    public static T Record<T>(JToken entry) => JsonUtility.FromJson<T>(entry.ToString(Newtonsoft.Json.Formatting.None));

    public static JObject Json(object record) => JObject.Parse(JsonUtility.ToJson(record));

    /// <summary>Puts a loose physics object exactly at rest where the document says, so it does not fall or bounce into a new pose.</summary>
    public static void Pin(Transform target, Vector3 position, Quaternion rotation)
    {
        target.SetPositionAndRotation(position, rotation);
        if (!target.TryGetComponent<Rigidbody>(out var body))
        {
            return;
        }

        if (!body.isKinematic)
        {
            body.linearVelocity = Vector3.zero;
            body.angularVelocity = Vector3.zero;
        }

        body.position = position;
        body.rotation = rotation;
        body.Sleep();
    }

    /// <summary>Inactive at once so a capture later this frame does not see it; Destroy only happens at the frame end.</summary>
    public static void Discard(GameObject? target)
    {
        if (target == null)
        {
            return;
        }

        target.SetActive(false);
        Object.Destroy(target);
    }
}
