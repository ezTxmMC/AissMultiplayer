using System;
using System.Collections.Generic;
using System.Linq;
using AIStartupSimulator.DataCenter.Interaction;
using AissMultiplayer.Hardware.Incremental;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace AissMultiplayer.Hardware;

/// <summary>
/// Loose shipping boxes can change with no hook reporting it: physics pushes a box (a player walking into it, a
/// neighbour waking up) or the game's own capture skips a box for a moment (a fresh delivery before its product list
/// is filled) and nothing flags it again. A low-rate check compares the loose boxes the scene would save with the
/// layout the replica last captured or restored; any difference is flagged as a hardware edit so the normal capture
/// and merge path commits it (no silent divergence between the scene and the shared world).
/// </summary>
internal static class BoxDrift
{
    /// <summary>Further apart than this (metres) is a moved box; restores place boxes exactly and sleeping boxes do not drift.</summary>
    private const double Tolerance = 0.03;

    public static int Detected { get; private set; }

    public static string Last { get; private set; } = "-";

    /// <summary>True when the scene's loose boxes differ from <paramref name="layout"/>; null when a box still moves (not comparable yet).</summary>
    public static bool? Differs(JToken? layout)
    {
        var known = (layout?["ShippingBoxes"] as JArray)?.OfType<JObject>()
            .Where(b => string.IsNullOrEmpty((string?)b["WorkbenchBoxDockPath"]))
            .Select(HardwareIdentity.Position)
            .ToList() ?? new List<(double X, double Y, double Z)>();
        var scene = new List<Vector3>();
        foreach (var box in UnityEngine.Object.FindObjectsByType<ShippingBoxController>(FindObjectsInactive.Exclude))
        {
            if (box == null || box.transform.parent != null)
            {
                continue;
            }

            if (box.TryGetComponent<Rigidbody>(out var body) && !body.isKinematic && !body.IsSleeping()
                && (body.linearVelocity.sqrMagnitude > 0.0025f || body.angularVelocity.sqrMagnitude > 0.01f))
            {
                return null;
            }

            if (box.TryCaptureSaveData(out var data) && data != null)
            {
                scene.Add(box.transform.position);
            }
        }

        if (scene.Count != known.Count)
        {
            return Note($"scene has {scene.Count} loose box(es), the layout {known.Count}");
        }

        // Every scene box needs its own layout entry nearby (closest pairs first).
        var free = known.ToList();
        foreach (var position in scene)
        {
            var best = -1;
            var bestDistance = double.MaxValue;
            for (var i = 0; i < free.Count; i++)
            {
                var dx = free[i].X - position.x;
                var dy = free[i].Y - position.y;
                var dz = free[i].Z - position.z;
                var distance = Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
                if (distance < bestDistance)
                {
                    best = i;
                    bestDistance = distance;
                }
            }

            if (best < 0 || bestDistance > Tolerance)
            {
                return Note($"a box at {position.x:0.00},{position.y:0.00},{position.z:0.00} moved {bestDistance:0.00} m from its layout entry");
            }

            free.RemoveAt(best);
        }

        return false;
    }

    private static bool Note(string what)
    {
        Detected++;
        Last = what;
        return true;
    }
}
