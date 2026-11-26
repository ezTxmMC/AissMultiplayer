using System;
using System.Linq;
using AissMultiplayer.Perf;
using AissMultiplayer.Testing;
using AissMultiplayer.Session;
using AissMultiplayer.Ui;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;

namespace AissMultiplayer;

[BepInPlugin(Guid, Name, Version)]
public sealed class Plugin : BaseUnityPlugin
{
    public const string Guid = "aiss.multiplayer";
    public const string Name = "AISS Multiplayer";
    public const string Version = "1.0.0";

    internal static ManualLogSource Log { get; private set; } = null!;
    internal static MpConfig Settings { get; private set; } = null!;

    private Harmony? _harmony;
    private TestOptions? _options;
    private static Plugin? _instance;

    /// <summary>
    /// Test mode only (S34, single player): removes every patch of the mod except the forced test display, so the
    /// offline frame time can be measured without the mod's hooks; <see cref="RepatchForTest"/> puts them back.
    /// </summary>
    internal static bool UnpatchForTest()
    {
        if (_instance?._harmony == null || _instance._options == null || !_instance._options.IsActive)
        {
            return false;
        }

        _instance._harmony.UnpatchSelf();
        _instance._harmony.CreateClassProcessor(typeof(TestDisplay)).Patch();
        return true;
    }

    internal static bool RepatchForTest()
    {
        if (_instance?._harmony == null || _instance._options == null || !_instance._options.IsActive)
        {
            return false;
        }

        _instance._harmony.UnpatchSelf();
        PatchSelected(_instance._harmony, _instance._options);
        return true;
    }

    private void Awake()
    {
        Log = Logger;
        Settings = new MpConfig(Config);
    }

    /// <summary>
    /// Under Unity 6 the chainloader runs inside Application's static constructor, before the
    /// engine can attach script components, so setup waits for the first frame.
    /// </summary>
    private void Update()
    {
        if (_harmony != null)
        {
            return;
        }

        var options = TestOptions.Parse(Environment.GetCommandLineArgs());
        AutoTest.ApplySession(options);
        _instance = this;
        _options = options;
        _harmony = new Harmony(Guid);
        var skipped = PatchSelected(_harmony, options);
        gameObject.AddComponent<MpSession>();
        gameObject.AddComponent<MpOverlay>();
        if (Settings.IsEnabled(Settings.WarmupNpcRendering))
        {
            gameObject.AddComponent<NpcRenderWarmup>();
        }

        if (Settings.IsEnabled(Settings.AsyncPedestrianPaths))
        {
            gameObject.AddComponent<PedestrianPathMonitor>();
        }

        if (options.IsActive)
        {
            gameObject.AddComponent<AutoTest>().Configure(options);
        }

        Log.LogInfo($"{Name} {Version} loaded (optional patches off: {(skipped.Length == 0 ? "none" : string.Join(",", skipped))})");
    }

    /// <summary>Every patch class of the mod, except optional ones whose feature is off; returns the features left out.</summary>
    private static string[] PatchSelected(Harmony harmony, TestOptions options)
    {
        var skipped = new System.Collections.Generic.SortedSet<string>(StringComparer.Ordinal);
        foreach (var type in AccessTools.GetTypesFromAssembly(typeof(Plugin).Assembly))
        {
            var optional = type.GetCustomAttributes(typeof(OptionalPatchAttribute), false).OfType<OptionalPatchAttribute>().FirstOrDefault();
            if (optional != null && !FeatureOn(optional.Feature, options))
            {
                skipped.Add(optional.Feature);
                continue;
            }

            harmony.CreateClassProcessor(type).Patch();
        }

        return skipped.ToArray();
    }

    private static bool FeatureOn(string feature, TestOptions options) => feature switch
    {
        OptionalPatchAttribute.PerfProbe => options.IsPerfRun || Settings.IsEnabled(Settings.WarmupNpcRendering),
        OptionalPatchAttribute.AsyncPaths => Settings.IsEnabled(Settings.AsyncPedestrianPaths),
        OptionalPatchAttribute.TestDisplay => options.IsActive,
        _ => false,
    };

    private void OnDestroy()
    {
        _harmony?.UnpatchSelf();
    }
}
