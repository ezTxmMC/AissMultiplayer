using BepInEx.Configuration;

namespace AissMultiplayer;

internal sealed class MpConfig
{
    public const int ProtocolVersion = 7;

    public ConfigEntry<string> PlayerName { get; }
    public ConfigEntry<int> Port { get; }
    public ConfigEntry<string> LastAddress { get; }
    public ConfigEntry<int> MaxPlayers { get; }
    public ConfigEntry<bool> AsyncPedestrianPaths { get; }
    public ConfigEntry<bool> WarmupNpcRendering { get; }
    public ConfigEntry<UnityEngine.InputSystem.Key> OverlayKey { get; }

    /// <summary>Session-only switch (test flag <c>--mp-perf=on|off</c>) that forces every performance patch on or off without touching the config file.</summary>
    public bool? PerfPatchesForced { get; set; }

    /// <summary>
    /// Session-only player name (test flag <c>--mp-name=</c>): used instead of <see cref="PlayerName"/> and never
    /// written to the config file, so a test run leaves the player's own name untouched.
    /// </summary>
    public string? SessionName { get; set; }

    /// <summary>True in the scripted test mode: nothing the session does is written to the config file.</summary>
    public bool SessionOnly { get; set; }

    /// <summary>The name this player is shown and joins under.</summary>
    public string Name => SessionName ?? PlayerName.Value;

    /// <summary>Session-only protocol number sent in Hello, so the test harness can provoke a mismatch.</summary>
    public int? ProtocolOverride { get; set; }

    public int HelloProtocol => ProtocolOverride ?? ProtocolVersion;

    /// <summary>Session-only switch (test flag <c>--mp-hw-full=1</c>): every remote hardware change runs the game's full restore, for A/B timing.</summary>
    public bool ForceFullHardwareRestore { get; set; }

    public MpConfig(ConfigFile file)
    {
        PlayerName = file.Bind("Multiplayer", "PlayerName", "Player", "Name shown above your avatar.");
        Port = file.Bind("Multiplayer", "Port", 27515, "TCP port used for hosting and joining.");
        LastAddress = file.Bind("Multiplayer", "LastAddress", "127.0.0.1", "Last host address you joined.");
        MaxPlayers = file.Bind("Multiplayer", "MaxPlayers", 4, "Maximum players including the host.");
        // Both are experimental and off: S9 measured no gain (every wander leg is an orthogonal route the
        // async path must leave synchronous, about 0.2 ms per call; first-spawn frames equal with and without warmup).
        // New keys, so an old "true" written by an earlier version does not keep them on.
        AsyncPedestrianPaths = file.Bind("Performance", "AsyncPedestrianPathsExperimental", false,
            "Experimental: hand wandering pedestrians' non-route destinations to the asynchronous path search. No measured gain.");
        WarmupNpcRendering = file.Bind("Performance", "WarmupNpcRenderingExperimental", false,
            "Experimental: render every pooled NPC once behind the loading screen. No measured gain.");
        OverlayKey = file.Bind("Ui", "OverlayKey", UnityEngine.InputSystem.Key.F9, "Toggles the multiplayer panel.");
    }

    public bool IsEnabled(ConfigEntry<bool> perfSwitch) => PerfPatchesForced ?? perfSwitch.Value;
}
