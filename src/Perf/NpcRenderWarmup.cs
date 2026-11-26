using System.Collections;
using System.Collections.Generic;
using System.Linq;
using AissMultiplayer.World;
using AIStartupSimulator.DataCenter.Bootstrap;
using AIStartupSimulator.DataCenter.Runtime.AI;
using UnityEngine;
using UnityEngine.AI;
using UnityEngine.Rendering;

namespace AissMultiplayer.Perf;

/// <summary>
/// The game pre-instantiates its NPC pool but never activates or draws it, so each character's
/// first spawn paid component initialisation plus GPU pipeline creation in one frame
/// (110-205 ms spikes in the game's own hitch logs, always on an NPC spawn). This activates
/// every pooled NPC once far below the world and renders it into an off-screen texture set up
/// like the main camera (HDR, MSAA), because pipelines are specific to the render-target format.
/// </summary>
internal sealed class NpcRenderWarmup : MonoBehaviour
{
    private const int FramesToRender = 3;
    private const float Spacing = 1.5f;
    private const int Columns = 8;
    private const int TargetSize = 512;
    private static readonly Vector3 StageOrigin = new(0f, -2000f, 0f);

    /// <summary>Bodies currently staged for rendering, with the behaviour states to put back.</summary>
    private static readonly Dictionary<GameObject, List<(Behaviour Behaviour, bool Enabled)>> Staged = new();

    private NpcPopulationManager? _warmed;

    public int LastWarmedCount { get; private set; }
    public float LastWarmupMs { get; private set; }

    /// <summary>
    /// Runs behind a world's loading screen; if the world becomes playable without one, it runs once then. Never at
    /// the title screen: the boot loading overlay is visible there too, and every startup "MemoryLabel: Shader" crash
    /// of earlier runs came right after the warmup's off-screen HDR+MSAA camera rendered on the title screen.
    /// </summary>
    private void Update()
    {
        var manager = NpcPopulationManager.Instance;
        if (!Plugin.Settings.IsEnabled(Plugin.Settings.WarmupNpcRendering) || manager == null || manager == _warmed || manager.npcPool.Count == 0)
        {
            return;
        }

        if (TitleScreenController.IsTitleScreenActive || AIStartupSimulator.DataCenter.Runtime.Systems.SaveManager.Instance?.IsAtMainMenu != false)
        {
            return;
        }

        var overlay = LoadingOverlay.Instance;
        if ((overlay == null || !overlay.IsVisible) && !GameWorld.IsReady)
        {
            return;
        }

        _warmed = manager;
        StartCoroutine(Warm(manager));
    }

    /// <summary>
    /// Staged bodies stay in the pool. If the game (or a guest proxy) takes one mid-warmup it is released
    /// at once (<see cref="ReleaseStaged"/>) and spawns like any pooled body, instead of the pool looking
    /// empty and the spawn instantiating a fresh, unwarmed character.
    /// </summary>
    private IEnumerator Warm(NpcPopulationManager manager)
    {
        var started = Time.realtimeSinceStartup;
        var bodies = new List<GameObject>(manager.npcPool);
        for (var i = 0; i < bodies.Count; i++)
        {
            if (bodies[i] != null)
            {
                Staged[bodies[i]] = Stage(bodies[i], i);
            }
        }

        var camera = CreateStageCamera(bodies.Count, out var target);
        for (var frame = 0; frame < FramesToRender; frame++)
        {
            yield return null;
        }

        Destroy(camera.gameObject);
        target.Release();
        Destroy(target);
        var released = bodies.Count(body => body != null && !Staged.ContainsKey(body));
        foreach (var body in bodies)
        {
            ReleaseStaged(body, manager.transform);
        }

        LastWarmedCount = bodies.Count;
        LastWarmupMs = (Time.realtimeSinceStartup - started) * 1000f;
        Plugin.Log.LogInfo($"warmed {bodies.Count} pooled NPCs for rendering in {LastWarmupMs:0} ms ({released} taken early by spawns)");
    }

    /// <summary>Puts a staged body back to its pooled state (inactive, behaviours restored); a no-op for bodies that are not staged.</summary>
    public static void ReleaseStaged(GameObject? body, Transform? poolParent = null)
    {
        if (body == null || !Staged.TryGetValue(body, out var states))
        {
            return;
        }

        Staged.Remove(body);
        body.SetActive(false);
        if (poolParent != null)
        {
            body.transform.SetParent(poolParent, false);
        }

        foreach (var (behaviour, enabled) in states)
        {
            if (behaviour != null)
            {
                behaviour.enabled = enabled;
            }
        }
    }

    /// <summary>AI and navigation stay off while staged so nothing reacts to being far below the map.</summary>
    private static List<(Behaviour, bool)> Stage(GameObject body, int index)
    {
        var states = new List<(Behaviour, bool)>();
        if (body == null)
        {
            return states;
        }

        foreach (var behaviour in body.GetComponentsInChildren<Behaviour>(true))
        {
            if (behaviour is NavMeshAgent || behaviour is MonoBehaviour)
            {
                states.Add((behaviour, behaviour.enabled));
                behaviour.enabled = false;
            }
        }

        var cell = new Vector3(index % Columns * Spacing, 0f, index / Columns * Spacing);
        body.transform.SetPositionAndRotation(StageOrigin + cell, Quaternion.Euler(0f, 180f, 0f));
        body.SetActive(true);
        return states;
    }

    private static Camera CreateStageCamera(int count, out RenderTexture target)
    {
        var rows = Mathf.Max(1, Mathf.CeilToInt(count / (float)Columns));
        var center = StageOrigin + new Vector3((Columns - 1) * Spacing * 0.5f, 1f, (rows - 1) * Spacing * 0.5f);
        var host = new GameObject("NPC Warmup Camera");
        var camera = host.AddComponent<Camera>();
        var main = Camera.main;
        if (main != null)
        {
            camera.CopyFrom(main);
        }

        var hdr = main == null || main.allowHDR;
        target = new RenderTexture(TargetSize, TargetSize, 24, hdr ? RenderTextureFormat.DefaultHDR : RenderTextureFormat.Default)
        {
            antiAliasing = PipelineMsaa(),
        };
        host.transform.position = center + new Vector3(0f, 2f, -(rows * Spacing + 6f));
        host.transform.LookAt(center);
        camera.targetTexture = target;
        camera.nearClipPlane = 0.1f;
        camera.farClipPlane = 100f;
        camera.fieldOfView = 75f;
        camera.depth = -100f;
        camera.enabled = true;
        return camera;
    }

    /// <summary>URP keeps its MSAA setting on the pipeline asset, which this mod does not reference at compile time.</summary>
    private static int PipelineMsaa()
    {
        var pipeline = GraphicsSettings.currentRenderPipeline;
        var property = pipeline?.GetType().GetProperty("msaaSampleCount");
        var value = property?.GetValue(pipeline);
        return value is int samples && samples > 0 ? samples : Mathf.Max(1, QualitySettings.antiAliasing);
    }
}
