using System.Collections.Generic;
using AissMultiplayer.Players;
using AIStartupSimulator.DataCenter.Runtime.AI;
using UnityEngine;
using UnityEngine.AI;

namespace AissMultiplayer.Npc;

/// <summary>
/// Client-side visual copies of the host's NPCs. Proxies reuse the game's own NPC pool so no
/// prefab is instantiated mid-game, and every AI behaviour on them is switched off.
/// </summary>
internal sealed class NpcProxies
{
    private const float InterpolationDelay = 0.15f;

    /// <summary>Unity's built-in "Ignore Raycast" layer: the guest's interactor cannot target a proxy.</summary>
    private const int ProxyLayer = 2;

    private sealed class Proxy
    {
        public required GameObject Body { get; init; }
        public required Animator? Animator { get; init; }
        public required List<Behaviour> Disabled { get; init; }
        public required List<(Transform Transform, int Layer)> Layers { get; init; }
        public bool RootMotion { get; init; }
        public PoseBuffer Buffer { get; } = new();
        public float Speed { get; set; }
        public bool Pooled { get; init; }
    }

    private readonly Dictionary<int, Proxy> _proxies = new();

    public int Count => _proxies.Count;

    public void Receive(List<NpcSample> samples)
    {
        var manager = NpcPopulationManager.Instance;
        if (manager == null)
        {
            Clear();
            return;
        }

        var seen = new HashSet<int>();
        var now = Time.realtimeSinceStartup;
        foreach (var sample in samples)
        {
            seen.Add(sample.Id);
            if (!_proxies.TryGetValue(sample.Id, out var proxy))
            {
                proxy = Spawn(manager, sample);
                if (proxy == null)
                {
                    continue;
                }

                _proxies[sample.Id] = proxy;
            }

            proxy.Buffer.Push(now, new PlayerPose(sample.Position, sample.Yaw, 0f));
            proxy.Speed = sample.Speed;
        }

        var gone = new List<int>();
        foreach (var id in _proxies.Keys)
        {
            if (!seen.Contains(id))
            {
                gone.Add(id);
            }
        }

        foreach (var id in gone)
        {
            Release(manager, _proxies[id]);
            _proxies.Remove(id);
        }
    }

    public void Tick()
    {
        var time = Time.realtimeSinceStartup - InterpolationDelay;
        foreach (var proxy in _proxies.Values)
        {
            if (proxy.Body == null || !proxy.Buffer.TrySample(time, out var pose))
            {
                continue;
            }

            proxy.Body.transform.SetPositionAndRotation(pose.Position, Quaternion.Euler(0f, pose.Yaw, 0f));
            if (proxy.Animator == null)
            {
                continue;
            }

            proxy.Animator.SetFloat(NpcAiController.SpeedHash, proxy.Speed);
            proxy.Animator.SetBool(NpcAiController.IsWalkingHash, proxy.Speed > 0.05f);
        }
    }

    public void Clear()
    {
        var manager = NpcPopulationManager.Instance;
        foreach (var proxy in _proxies.Values)
        {
            Release(manager, proxy);
        }

        _proxies.Clear();
    }

    private static Proxy? Spawn(NpcPopulationManager manager, NpcSample sample)
    {
        var body = TakeFromPool(manager, sample.Appearance);
        var pooled = body != null;
        body ??= InstantiateByName(manager, sample.Appearance);
        if (body == null)
        {
            return null;
        }

        var disabled = DisableBehaviours(body);
        body.transform.SetPositionAndRotation(sample.Position, Quaternion.Euler(0f, sample.Yaw, 0f));
        body.SetActive(true);
        var layers = MoveToProxyLayer(body);
        var animator = body.GetComponentInChildren<Animator>();
        var rootMotion = animator != null && animator.applyRootMotion;
        if (animator != null)
        {
            animator.applyRootMotion = false;
        }

        return new Proxy { Body = body, Animator = animator, Disabled = disabled, Layers = layers, RootMotion = rootMotion, Pooled = pooled };
    }

    /// <summary>Activating a pooled body runs NpcAiController.Awake, which makes the hierarchy interactable.</summary>
    private static List<(Transform, int)> MoveToProxyLayer(GameObject body)
    {
        var layers = new List<(Transform, int)>();
        foreach (var child in body.GetComponentsInChildren<Transform>(true))
        {
            layers.Add((child, child.gameObject.layer));
            child.gameObject.layer = ProxyLayer;
        }

        return layers;
    }

    private static GameObject? TakeFromPool(NpcPopulationManager manager, string appearance)
    {
        for (var i = 0; i < manager.npcPool.Count; i++)
        {
            var candidate = manager.npcPool[i];
            if (candidate != null && NpcPopulationManager.GetAppearanceName(candidate) == appearance)
            {
                manager.npcPool.RemoveAt(i);
                Perf.NpcRenderWarmup.ReleaseStaged(candidate);
                return candidate;
            }
        }

        return null;
    }

    private static GameObject? InstantiateByName(NpcPopulationManager manager, string appearance)
    {
        foreach (var prefab in manager.spawnableNpcPrefabs)
        {
            if (prefab != null && prefab.name == appearance)
            {
                var body = Object.Instantiate(prefab, manager.transform);
                body.SetActive(false);
                return body;
            }
        }

        return null;
    }

    /// <summary>Everything that would think, path or animate by itself on the proxy is switched off.</summary>
    private static List<Behaviour> DisableBehaviours(GameObject body)
    {
        var disabled = new List<Behaviour>();
        foreach (var behaviour in body.GetComponentsInChildren<Behaviour>(true))
        {
            var isAi = behaviour is NavMeshAgent || behaviour is NpcAiController || behaviour is NpcRootMotionRelay;
            if (!isAi || !behaviour.enabled)
            {
                continue;
            }

            behaviour.enabled = false;
            disabled.Add(behaviour);
        }

        return disabled;
    }

    private static void Release(NpcPopulationManager? manager, Proxy proxy)
    {
        if (proxy.Body == null)
        {
            return;
        }

        RestoreBody(proxy);
        proxy.Body.SetActive(false);
        foreach (var behaviour in proxy.Disabled)
        {
            if (behaviour != null)
            {
                behaviour.enabled = true;
            }
        }

        if (proxy.Pooled && manager != null)
        {
            manager.npcPool.Add(proxy.Body);
            return;
        }

        Object.Destroy(proxy.Body);
    }

    /// <summary>A body returning to the game's pool must look untouched to the NPC controller that takes it next.</summary>
    private static void RestoreBody(Proxy proxy)
    {
        foreach (var (transform, layer) in proxy.Layers)
        {
            if (transform != null)
            {
                transform.gameObject.layer = layer;
            }
        }

        if (proxy.Animator == null)
        {
            return;
        }

        proxy.Animator.applyRootMotion = proxy.RootMotion;
        proxy.Animator.Rebind();
    }
}
