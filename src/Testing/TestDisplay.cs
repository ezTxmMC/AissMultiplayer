using System.Collections;
using AIStartupSimulator.DataCenter.Runtime.Systems;
using HarmonyLib;
using UnityEngine;

namespace AissMultiplayer.Testing;

/// <summary>
/// Test mode runs windowed at 960x540 with vsync off and a frame cap. The game applies the player's saved
/// display settings itself (<see cref="RuntimeSettingsManager"/> on Awake, <see cref="GraphicsSettingsManager"/>
/// on Start), after the command line's <c>-screen-width</c> took effect, so the test values are forced again
/// after each of those runs. Nothing is written to PlayerPrefs: only the live screen, vsync count and frame
/// rate change. Unity itself still records the live window in its "Screenmanager" registry values (even when the
/// instance is killed), so scripts/scenario.sh saves those values before a run and restores them afterwards.
/// </summary>
[HarmonyPatch]
[OptionalPatch(OptionalPatchAttribute.TestDisplay)]
internal static class TestDisplay
{
    public const int Width = 960;
    public const int Height = 540;
    private const float VerifySeconds = 30f;

    /// <summary>Frame cap the test runs at; null when test mode is off.</summary>
    public static int? Fps { get; set; }

    public static bool Active => Fps != null;

    public static bool Matches =>
        Screen.width == Width && Screen.height == Height && !Screen.fullScreen && QualitySettings.vSyncCount == 0 && Application.targetFrameRate == Fps;

    public static string Describe() =>
        $"resolution={Screen.width}x{Screen.height} fullscreen={Screen.fullScreen} mode={Screen.fullScreenMode} vsync_count={QualitySettings.vSyncCount} target_fps={Application.targetFrameRate}";

    /// <summary>Applies the test display; session-only (no PlayerPrefs).</summary>
    public static void Enforce()
    {
        if (Fps == null)
        {
            return;
        }

        if (Screen.width != Width || Screen.height != Height || Screen.fullScreenMode != FullScreenMode.Windowed)
        {
            Screen.SetResolution(Width, Height, FullScreenMode.Windowed);
        }

        QualitySettings.vSyncCount = 0;
        Application.targetFrameRate = Fps.Value;
        OutsideInputGuard.DisableDevices();
        var graphics = GraphicsSettingsManager.Instance;
        if (graphics != null)
        {
            // Only the in-memory flag the game's diagnostics report; the saved preference is not touched.
            graphics.VsyncEnabled = false;
        }
    }

    /// <summary>Waits until the screen reports the test display; a run on any other display is aborted, not measured.</summary>
    public static IEnumerator Verify()
    {
        var started = Time.realtimeSinceStartup;
        while (Time.realtimeSinceStartup - started < VerifySeconds)
        {
            Enforce();
            yield return new WaitForSecondsRealtime(0.5f);
            if (Matches)
            {
                AutoTest.Log($"display ok {Describe()}");
                yield break;
            }
        }

        AutoTest.Log($"ABORT display not applied after {VerifySeconds:0} s: {Describe()} (wanted resolution={Width}x{Height} windowed vsync_count=0 target_fps={Fps})");
    }

    [HarmonyPatch(typeof(RuntimeSettingsManager), nameof(RuntimeSettingsManager.ApplyDisplay))]
    [HarmonyPostfix]
    private static void AfterDisplay() => Enforce();

    [HarmonyPatch(typeof(RuntimeSettingsManager), nameof(RuntimeSettingsManager.ApplyFrameRate))]
    [HarmonyPostfix]
    private static void AfterFrameRate() => Enforce();

    [HarmonyPatch(typeof(GraphicsSettingsManager), nameof(GraphicsSettingsManager.SetVsync))]
    [HarmonyPostfix]
    private static void AfterVsync() => Enforce();
}

/// <summary>
/// Test mode: every game call that applies or saves display settings (a graphics tier, fullscreen, a resolution index)
/// is logged with its call stack, so a settings apply during a run (as in run33's unexplained Xhigh apply) can be
/// attributed to its caller. Logging only; the calls run unchanged and the test display is forced again afterwards.
/// </summary>
[HarmonyPatch]
[OptionalPatch(OptionalPatchAttribute.TestDisplay)]
internal static class SettingsApplyProbe
{
    public static int Applies { get; private set; }

    [HarmonyPatch(typeof(GraphicsSettingsManager), nameof(GraphicsSettingsManager.ApplyTier))]
    [HarmonyPatch(typeof(RuntimeSettingsManager), nameof(RuntimeSettingsManager.SetFullscreen))]
    [HarmonyPatch(typeof(RuntimeSettingsManager), nameof(RuntimeSettingsManager.SetResolutionIndex))]
    [HarmonyPrefix]
    private static void LogCaller(System.Reflection.MethodBase __originalMethod, object[] __args)
    {
        Applies++;
        var args = string.Join(",", System.Linq.Enumerable.Select(__args ?? System.Array.Empty<object>(), a => a?.ToString() ?? "null"));
        var stack = new System.Diagnostics.StackTrace(1, false).ToString().Replace("\n", " | ");
        AutoTest.Log($"SETTINGS-APPLY {__originalMethod.DeclaringType?.Name}.{__originalMethod.Name}({args}) frame={Time.frameCount} stack: {stack}");
    }
}

/// <summary>
/// Test mode: input from outside the harness (a real Escape press, a click on the pause menu's Apply) must not pause
/// a measured instance or apply the player's saved display settings (run42's host switched to 2560x1440 that way and
/// the run aborted). The pause toggle and the settings apply are skipped and logged; the harness never calls either.
/// </summary>
[HarmonyPatch]
[OptionalPatch(OptionalPatchAttribute.TestDisplay)]
internal static class OutsideInputGuard
{
    public static int Blocked { get; private set; }

    /// <summary>
    /// The harness drives the game through code, never through devices: keyboard, mouse and gamepads are disabled for
    /// the session, so a key press or mouse move on a test window (focus taken by a newly started instance) cannot move
    /// the player, turn the camera or open a menu in the middle of a measurement.
    /// </summary>
    public static void DisableDevices()
    {
        var disabled = new System.Collections.Generic.List<string>();
        foreach (var device in UnityEngine.InputSystem.InputSystem.devices)
        {
            if (device.enabled && device is UnityEngine.InputSystem.Keyboard or UnityEngine.InputSystem.Pointer or UnityEngine.InputSystem.Gamepad)
            {
                UnityEngine.InputSystem.InputSystem.DisableDevice(device);
                disabled.Add(device.name);
            }
        }

        if (disabled.Count > 0)
        {
            AutoTest.Log($"OUTSIDE-INPUT devices disabled for the test session: {string.Join(",", disabled)}");
        }
    }

    [HarmonyPatch(typeof(AIStartupSimulator.DataCenter.Runtime.Interaction.PauseMenuController), nameof(AIStartupSimulator.DataCenter.Runtime.Interaction.PauseMenuController.TogglePause))]
    [HarmonyPrefix]
    private static bool NoPause() => Block("pause toggle");

    [HarmonyPatch(typeof(AIStartupSimulator.DataCenter.Runtime.Interaction.PauseMenuController), "ApplySettingsChanges")]
    [HarmonyPrefix]
    private static bool NoSettingsApply() => Block("pause-menu settings apply");

    private static bool Block(string what)
    {
        if (!TestDisplay.Active)
        {
            return true;
        }

        Blocked++;
        AutoTest.Log($"OUTSIDE-INPUT blocked {what} in test mode (frame={Time.frameCount})");
        return false;
    }
}
