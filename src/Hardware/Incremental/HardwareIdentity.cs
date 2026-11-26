using System;
using System.Collections.Generic;
using System.Linq;
using AissMultiplayer.World;
using Newtonsoft.Json.Linq;

namespace AissMultiplayer.Hardware.Incremental;

/// <summary>
/// Which saved hardware entry is which physical object. Keys never contain world positions: a rack
/// that moves keeps every key below it, so its GPUs and carriers produce no change of their own.
/// </summary>
internal static class HardwareIdentity
{
    public const string Layout = WorldKeys.Hardware;

    /// <summary>A free-standing item (a GPU on the floor) has no key; it is paired by kind and nearest position.</summary>
    public const string Free = "";

    /// <summary>Racks and shelf placeables carry their stable id; everything else is paired by kind and position.</summary>
    public static string PlaceableKey(JObject placeable) => Text(placeable, "RackId");

    /// <summary>A GPU in a rack: by module and socket when both are known, else by slot index.</summary>
    public static string RackGpuKey(JObject gpu)
    {
        var module = Text(gpu, "ModuleId");
        var socket = Text(gpu, "SocketId");
        if (module.Length > 0 && socket.Length > 0)
        {
            return module + "/" + socket;
        }

        return "#" + Int(gpu, "StartSlotIndex");
    }

    /// <summary>A GPU recorded under rack slot -1 without module and socket is a legacy carrier record only the game's own load can place.</summary>
    public static bool IsLegacyRackGpu(JObject gpu) => Int(gpu, "StartSlotIndex") < 0 && Text(gpu, "ModuleId").Length == 0 && Text(gpu, "SocketId").Length == 0;

    public static string ShelfGpuKey(JObject gpu) => "#" + Int(gpu, "StartSlotIndex");

    /// <summary>A loose rack module (unboxed chassis): its persistent module id, as the game's load reads it.</summary>
    public static string UnitKey(JObject unit) => Text(unit, "ModuleId").Length > 0 ? Text(unit, "ModuleId") : Text(unit, "UnitId");

    /// <summary>Where a loose GPU sits: a carrier, a workbench slot, or nowhere in particular (<see cref="Free"/>).</summary>
    public static string LooseGpuKey(JObject gpu)
    {
        var module = Text(gpu, "CarrierOwnerModuleId");
        var mount = Text(gpu, "CarrierMountSlotId");
        if (module.Length > 0 && mount.Length > 0)
        {
            return "cm:" + module + "/" + mount;
        }

        // The mount path comes before the carrier's persistent id: a carrier spawned with a new chassis gets
        // a fresh id on each machine, while the path is built from object names both sides share.
        return Prefixed("cs:", gpu, "CarrierMountSlotPath")
            ?? Prefixed("cp:", gpu, "CarrierPersistentId")
            ?? Prefixed("cb:", gpu, "CarrierBoardSlotPath")
            ?? Prefixed("wb:", gpu, "WorkbenchSlotPath")
            ?? Free;
    }

    /// <summary>
    /// What a shipping box is, independent of where: its products, kind, open state, packed board count and dock.
    /// Boxes are matched to scene boxes by this and the nearest position, never by exact document equality (a box
    /// that settled a few centimetres after a capture is still the same box).
    /// </summary>
    public static string BoxIdentity(JObject box) =>
        BoxIdentity((box["ProductIds"] as JArray)?.Select(t => t.Type == JTokenType.String ? (string?)t ?? string.Empty : string.Empty) ?? Enumerable.Empty<string>(),
            Bool(box, "IsGpuBoardStockBox"), Bool(box, "IsOpened"), Bool(box, "IsPlaceableRepack"), (box["GpuBoards"] as JArray)?.Count ?? 0, Text(box, "WorkbenchBoxDockPath"));

    public static string BoxIdentity(IEnumerable<string> productIds, bool stock, bool opened, bool repack, int boards, string? dock) =>
        $"{string.Join(",", productIds.OrderBy(id => id, StringComparer.Ordinal))}|{stock}|{opened}|{repack}|{boards}|{dock ?? string.Empty}";

    public static bool Bool(JObject item, string field) => item[field]?.Type == JTokenType.Boolean && (bool)item[field]!;

    /// <summary>What a loose GPU is, independent of where: prefab and completed-board state.</summary>
    public static string LooseGpuKind(JObject gpu) => Text(gpu, "GpuPrefabId") + "|" + WorldCanon.Canon(gpu["BoardState"]);

    /// <summary>The placeable kind used to pair unkeyed placeables.</summary>
    public static string PlaceableKind(JObject placeable)
    {
        var copy = (JObject)placeable.DeepClone();
        copy.Remove("Position");
        copy.Remove("Rotation");
        return WorldCanon.Canon(copy);
    }

    /// <summary>Module ids a rack entry holds (before or after an edit), to find carriers inside it.</summary>
    public static string[] ModuleIds(JObject rack) =>
        (rack["InstalledUnits"] as JArray ?? new JArray()).OfType<JObject>()
            .Select(unit => Text(unit, "ModuleId").Length > 0 ? Text(unit, "ModuleId") : Text(unit, "UnitId"))
            .Where(id => id.Length > 0)
            .ToArray();

    public static string Text(JObject item, string field) => item[field]?.Type == JTokenType.String ? (string?)item[field] ?? string.Empty : string.Empty;

    public static int Int(JObject item, string field) => item[field]?.Type == JTokenType.Integer ? (int)item[field]! : 0;

    public static (double X, double Y, double Z) Position(JObject item)
    {
        var p = item["Position"] as JObject;
        return ((double?)p?["x"] ?? 0d, (double?)p?["y"] ?? 0d, (double?)p?["z"] ?? 0d);
    }

    public static double Distance(JObject a, JObject b)
    {
        var (ax, ay, az) = Position(a);
        var (bx, by, bz) = Position(b);
        return Math.Sqrt(((ax - bx) * (ax - bx)) + ((ay - by) * (ay - by)) + ((az - bz) * (az - bz)));
    }

    private static string? Prefixed(string prefix, JObject item, string field)
    {
        var value = Text(item, field);
        return value.Length > 0 ? prefix + value : null;
    }
}
