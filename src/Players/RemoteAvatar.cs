using UnityEngine;

namespace AissMultiplayer.Players;

/// <summary>Visible stand-in for another player: body, head with visor, floating name tag.</summary>
internal sealed class RemoteAvatar : MonoBehaviour
{
    private const float InterpolationDelay = 0.1f;
    private const float BodyHeight = 1.8f;

    private static readonly Color[] Palette =
    {
        new(0.25f, 0.6f, 1f), new(1f, 0.45f, 0.25f), new(0.35f, 0.85f, 0.4f), new(0.9f, 0.3f, 0.75f),
        new(1f, 0.85f, 0.2f), new(0.3f, 0.9f, 0.9f), new(0.65f, 0.4f, 1f), new(0.95f, 0.95f, 0.95f),
    };

    private readonly PoseBuffer _buffer = new();
    private Transform _head = null!;
    private TextMesh _label = null!;

    public int PlayerId { get; private set; }

    public static RemoteAvatar Create(int playerId, string name)
    {
        var root = new GameObject($"MP Avatar {playerId} ({name})");
        DontDestroyOnLoad(root);
        var avatar = root.AddComponent<RemoteAvatar>();
        avatar.Build(playerId, name);
        return avatar;
    }

    public void Push(PlayerPose pose)
    {
        _buffer.Push(Time.realtimeSinceStartup, pose);
    }

    private void Build(int playerId, string displayName)
    {
        PlayerId = playerId;
        var color = Palette[playerId % Palette.Length];
        var material = CreateMaterial(color);

        var body = CreatePart(PrimitiveType.Capsule, transform, new Vector3(0f, 0.85f, 0f), new Vector3(0.6f, 0.75f, 0.6f), material);
        body.name = "Body";
        _head = CreatePart(PrimitiveType.Sphere, transform, new Vector3(0f, 1.62f, 0f), Vector3.one * 0.36f, material).transform;
        var visor = CreatePart(PrimitiveType.Cube, _head, new Vector3(0f, 0.05f, 0.42f), new Vector3(0.8f, 0.28f, 0.2f), CreateMaterial(new Color(0.08f, 0.08f, 0.1f)));
        visor.name = "Visor";

        var tag = new GameObject("NameTag");
        tag.transform.SetParent(transform, false);
        tag.transform.localPosition = new Vector3(0f, BodyHeight + 0.35f, 0f);
        _label = tag.AddComponent<TextMesh>();
        _label.text = displayName;
        _label.characterSize = 0.05f;
        _label.fontSize = 64;
        _label.anchor = TextAnchor.MiddleCenter;
        _label.alignment = TextAlignment.Center;
        _label.color = color;
    }

    private static GameObject CreatePart(PrimitiveType type, Transform parent, Vector3 position, Vector3 scale, Material material)
    {
        var part = GameObject.CreatePrimitive(type);
        Destroy(part.GetComponent<Collider>());
        part.transform.SetParent(parent, false);
        part.transform.localPosition = position;
        part.transform.localScale = scale;
        var renderer = part.GetComponent<Renderer>();
        renderer.sharedMaterial = material;
        renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.On;
        return part;
    }

    private static Material CreateMaterial(Color color)
    {
        var shader = Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Universal Render Pipeline/Simple Lit") ?? Shader.Find("Standard");
        var material = new Material(shader) { color = color };
        material.SetColor("_BaseColor", color);
        return material;
    }

    private void LateUpdate()
    {
        if (!_buffer.TrySample(Time.realtimeSinceStartup - InterpolationDelay, out var pose))
        {
            return;
        }

        transform.SetPositionAndRotation(pose.Position, Quaternion.Euler(0f, pose.Yaw, 0f));
        _head.localRotation = Quaternion.Euler(Mathf.Clamp(pose.Pitch, -80f, 80f), 0f, 0f);
        FaceLabelToCamera();
    }

    private void FaceLabelToCamera()
    {
        var camera = Camera.main;
        if (camera == null)
        {
            return;
        }

        _label.transform.rotation = Quaternion.LookRotation(_label.transform.position - camera.transform.position);
    }
}
