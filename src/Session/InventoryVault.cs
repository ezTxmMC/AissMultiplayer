using System;
using System.Collections.Generic;
using System.IO;
using AIStartupSimulator.DataCenter.Runtime.Systems;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace AissMultiplayer.Session;

/// <summary>
/// Guest inventories of the world this machine has loaded, keyed by player name. They are kept
/// next to the save slot and written only when the game saves that world, so they load, save and
/// roll back together with it: a new game or another save never sees them, and an unsaved session
/// cannot leave an item both in the world and in a guest's inventory.
/// </summary>
internal static class InventoryVault
{
    private static Dictionary<string, JToken> _byName = new(StringComparer.Ordinal);

    /// <summary>
    /// False after the side file of the loaded world could not be read: it is kept (renamed to .corrupt) and
    /// nothing overwrites it in this world, so the guests' items can still be recovered from it.
    /// </summary>
    public static bool Writable { get; private set; } = true;

    public static JToken? Get(string name) => _byName.TryGetValue(name, out var inventory) ? inventory.DeepClone() : null;

    public static void Put(string name, JToken inventory) => _byName[name] = inventory.DeepClone();

    public static void OnNewWorld()
    {
        _byName = new Dictionary<string, JToken>(StringComparer.Ordinal);
        Writable = true;
    }

    public static void OnWorldLoaded(int slotIndex)
    {
        var path = PathFor(slotIndex);
        Writable = true;
        _byName = path != null ? Read(path) : new Dictionary<string, JToken>(StringComparer.Ordinal);
        Plugin.Log.LogInfo($"guest inventories for slot {slotIndex}: {_byName.Count}");
    }

    public static void OnWorldSaved(int slotIndex)
    {
        var path = PathFor(slotIndex);
        if (path == null)
        {
            return;
        }

        if (!Writable)
        {
            Plugin.Log.LogWarning($"guest inventories of slot {slotIndex} not written: the earlier file was unreadable and is kept for recovery");
            return;
        }

        if (_byName.Count == 0)
        {
            DeleteIfPresent(path);
            return;
        }

        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonConvert.SerializeObject(_byName, Formatting.Indented));
        if (!File.Exists(path))
        {
            File.Move(temp, path);
            return;
        }

        File.Replace(temp, path, null);
    }

    /// <summary>Single-player saves with no guest data touch no file at all.</summary>
    private static void DeleteIfPresent(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private static string? PathFor(int slotIndex) =>
        SaveManager.Instance != null ? SaveManager.Instance.GetSavePath($"save_{slotIndex}.mp-inventories.json") : null;

    private static Dictionary<string, JToken> Read(string path)
    {
        if (!File.Exists(path))
        {
            return new Dictionary<string, JToken>(StringComparer.Ordinal);
        }

        try
        {
            return JsonConvert.DeserializeObject<Dictionary<string, JToken>>(File.ReadAllText(path)) ?? new Dictionary<string, JToken>(StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            Writable = false;
            var kept = Quarantine(path);
            Plugin.Log.LogError($"guest inventories unreadable ({ex.Message}); kept as {kept ?? path}, not overwritten in this world");
            return new Dictionary<string, JToken>(StringComparer.Ordinal);
        }
    }

    /// <summary>Renames the unreadable file to <c>.corrupt</c> (numbered if one exists); null when that failed (the file stays where it is).</summary>
    private static string? Quarantine(string path)
    {
        try
        {
            var target = path + ".corrupt";
            for (var n = 1; File.Exists(target); n++)
            {
                target = $"{path}.corrupt{n}";
            }

            File.Move(path, target);
            return target;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }
}
