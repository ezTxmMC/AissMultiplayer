using System.Collections.Generic;
using System.Linq;
using AissMultiplayer.Hardware.Incremental;
using AissMultiplayer.World;
using AIStartupSimulator.DataCenter.Interaction;
using AIStartupSimulator.DataCenter.Runtime.Systems;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace AissMultiplayer.Hardware;

/// <summary>
/// Shipping boxes for the incremental hardware restore: removes, moves and spawns single boxes, and after a full
/// restore pins every box where the document says. Scene boxes are matched to document entries by identity
/// (<see cref="HardwareIdentity.BoxIdentity(JObject)"/>) and nearest position (<see cref="BoxMatch"/>), never by exact
/// document equality: a box that settled after the last capture is still the same box, and an edit whose target state
/// already holds (the box is already gone, already there) succeeds instead of failing the whole restore.
/// </summary>
internal static class BoxRestore
{
    /// <summary>A box this close to where the document wants a new one is that box (already spawned, e.g. by a repair).</summary>
    private const double AdoptMeters = 0.5;

    /// <summary>The scene's boxes, read once per job from their save data (no JSON round trip), claimed as entries match them.</summary>
    internal sealed class BoxScene
    {
        public readonly List<ShippingBoxController?> Boxes = new();
        public readonly List<BoxMatch.Candidate> Candidates = new();
        public bool[] Claimed = System.Array.Empty<bool>();

        public static BoxScene Capture()
        {
            var scene = new BoxScene();
            foreach (var box in Object.FindObjectsByType<ShippingBoxController>(FindObjectsInactive.Exclude))
            {
                if (box == null || !box.TryCaptureSaveData(out var data) || data == null)
                {
                    continue;
                }

                scene.Boxes.Add(box);
                scene.Candidates.Add(new BoxMatch.Candidate(Identity(data), data.Position.x, data.Position.y, data.Position.z));
            }

            scene.Claimed = new bool[scene.Boxes.Count];
            return scene;
        }

        public int Count(string identity)
        {
            var count = 0;
            for (var i = 0; i < Candidates.Count; i++)
            {
                count += Boxes[i] != null && Candidates[i].Identity == identity ? 1 : 0;
            }

            return count;
        }

        public int Find(string identity, (double X, double Y, double Z) at, double maxMeters = BoxMatch.MaxMeters) =>
            BoxMatch.Nearest(Candidates, Claimed, identity, at.X, at.Y, at.Z, maxMeters);

        public void Add(ShippingBoxController box, JObject entry)
        {
            var (x, y, z) = HardwareIdentity.Position(entry);
            Boxes.Add(box);
            Candidates.Add(new BoxMatch.Candidate(HardwareIdentity.BoxIdentity(entry), x, y, z));
            var claimed = new bool[Claimed.Length + 1];
            Claimed.CopyTo(claimed, 0);
            claimed[Claimed.Length] = true;
            Claimed = claimed;
        }

        public void Drop(int index)
        {
            Boxes[index] = null;
            Claimed[index] = true;
        }
    }

    public static string Identity(ShippingBoxSaveData data) =>
        HardwareIdentity.BoxIdentity(data.ProductIds ?? new List<string>(), data.IsGpuBoardStockBox, data.IsOpened, data.IsPlaceableRepack, data.GpuBoards?.Count ?? 0, data.WorkbenchBoxDockPath);

    /// <summary>
    /// Removes the scene box <paramref name="entry"/> describes. <paramref name="keepCount"/> is how many boxes of its
    /// identity the scene must still hold for the rest of the job (the target's, minus those the job adds itself):
    /// with no more than that left the removal is already done (the box vanished or was never here), and a nearby box
    /// of the same kind is not taken for it.
    /// </summary>
    public static string? Remove(BoxScene scene, JObject entry, int keepCount)
    {
        var identity = HardwareIdentity.BoxIdentity(entry);
        if (BoxMatch.RemovalSatisfied(scene.Count(identity), keepCount))
        {
            return null;
        }

        var index = scene.Find(identity, HardwareIdentity.Position(entry));
        if (index < 0)
        {
            return $"a removed box ({identity}) is not within {BoxMatch.MaxMeters:0} m and {scene.Count(identity)} such boxes remain for {keepCount} wanted";
        }

        Destroy(scene.Boxes[index]!);
        scene.Drop(index);
        return null;
    }

    /// <summary>Places the box that moved; one already at its new place is adopted; one that is nowhere is spawned.</summary>
    public static string? Move(BoxScene scene, JObject before, JObject after)
    {
        var identity = HardwareIdentity.BoxIdentity(after);
        var index = scene.Find(identity, HardwareIdentity.Position(before));
        if (index < 0)
        {
            index = scene.Find(identity, HardwareIdentity.Position(after));
        }

        if (index < 0)
        {
            return Spawn(scene, after) ? null : "a moved box could not be spawned at its new place";
        }

        scene.Claimed[index] = true;
        Pin(scene.Boxes[index]!, after);
        return null;
    }

    /// <summary>
    /// A GPU case that was only opened or closed (same boards, same place): the scene's case is opened or closed in place,
    /// as the player's own action does, instead of destroying it and restoring a new one (that rebuilt the case and its
    /// boards in one frame: 60-80 ms). Returns false when no such case is found (the caller removes and spawns instead).
    /// </summary>
    public static bool TryReopen(BoxScene scene, JObject before, JObject after)
    {
        var index = scene.Find(HardwareIdentity.BoxIdentity(before), HardwareIdentity.Position(before), AdoptMeters);
        var box = index >= 0 ? scene.Boxes[index] : null;
        if (box == null || !box.IsGpuBoardStockBox)
        {
            return false;
        }

        box.SetGpuStockOpened((bool?)after["IsOpened"] == true);
        var selected = (int?)after["SelectedGpuStockIndex"];
        if (selected != null)
        {
            box.selectedGpuStockIndex = Mathf.Clamp(selected.Value, 0, Mathf.Max(0, box.GpuStockCount - 1));
        }

        Pin(box, after);
        var (x, y, z) = HardwareIdentity.Position(after);
        scene.Candidates[index] = new BoxMatch.Candidate(HardwareIdentity.BoxIdentity(after), x, y, z);
        scene.Claimed[index] = true;
        return true;
    }

    /// <summary>Spawns the box; when enough boxes of its kind already exist and one sits right there, that one is adopted and pinned.</summary>
    public static string? Add(BoxScene scene, JObject entry, int targetCount)
    {
        var identity = HardwareIdentity.BoxIdentity(entry);
        if (BoxMatch.AdditionSatisfied(scene.Count(identity), targetCount))
        {
            var index = scene.Find(identity, HardwareIdentity.Position(entry), AdoptMeters);
            if (index >= 0)
            {
                scene.Claimed[index] = true;
                Pin(scene.Boxes[index]!, entry);
                return null;
            }
        }

        return Spawn(scene, entry) ? null : "a box could not be spawned";
    }

    /// <summary>After a full restore: puts every box exactly where the document says and lets it rest, so physics does not shove overlapping spawns apart.</summary>
    public static void PinAll(JToken? target)
    {
        if (target is not JObject layout)
        {
            return;
        }

        var scene = BoxScene.Capture();
        foreach (var entry in Boxes(layout))
        {
            var index = scene.Find(HardwareIdentity.BoxIdentity(entry), HardwareIdentity.Position(entry));
            if (index < 0)
            {
                continue;
            }

            scene.Claimed[index] = true;
            Pin(scene.Boxes[index]!, entry);
        }
    }

    public static List<JObject> Boxes(JObject layout) => (layout["ShippingBoxes"] as JArray)?.OfType<JObject>().ToList() ?? new List<JObject>();

    private static void Destroy(ShippingBoxController box)
    {
        box.GetComponentInParent<GpuWorkbenchBoxDock>()?.Release(box);
        // Inactive at once so a capture later in this frame does not see it; Destroy waits for the frame end.
        box.gameObject.SetActive(false);
        Object.Destroy(box.gameObject);
    }

    public static bool Spawn(JObject entry) => Spawn(null, entry);

    /// <summary>
    /// The game's own box restore, with the packed GPU boards created without their detailed visuals (they are hidden
    /// in the box anyway and built when it is opened): that visual work was most of a box's 65-130 ms.
    /// </summary>
    private static bool Spawn(BoxScene? scene, JObject entry)
    {
        var data = JsonUtility.FromJson<ShippingBoxSaveData>(entry.ToString(Newtonsoft.Json.Formatting.None));
        Patches.BoxPatches.LastSetUp = null;
        bool spawned;
        using (PackedVisuals.Defer())
        {
            spawned = DeliveryService.ResolveOrCreate().TryRestoreShippingBox(data);
        }

        if (!spawned)
        {
            Plugin.Log.LogWarning($"box restore: could not spawn {SharedDoc.Describe(entry, 200)}");
            return false;
        }

        var box = Patches.BoxPatches.LastSetUp;
        if (box != null)
        {
            Pin(box, entry);
            scene?.Add(box, entry);
        }

        return true;
    }

    /// <summary>Docked boxes follow their dock; loose ones are placed and put to sleep.</summary>
    public static void Pin(ShippingBoxController box, JObject entry)
    {
        if (box.transform.parent != null)
        {
            return;
        }

        var rotation = entry["Rotation"] is JObject r
            ? new Quaternion((float?)r["x"] ?? 0f, (float?)r["y"] ?? 0f, (float?)r["z"] ?? 0f, (float?)r["w"] ?? 1f)
            : box.transform.rotation;
        var (x, y, z) = HardwareIdentity.Position(entry);
        box.transform.SetPositionAndRotation(new Vector3((float)x, (float)y, (float)z), rotation);
        if (!box.TryGetComponent<Rigidbody>(out var body))
        {
            return;
        }

        if (!body.isKinematic)
        {
            body.linearVelocity = Vector3.zero;
            body.angularVelocity = Vector3.zero;
        }

        body.position = box.transform.position;
        body.rotation = box.transform.rotation;
        body.Sleep();
    }
}
