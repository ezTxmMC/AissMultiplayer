using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace AissMultiplayer.Testing;

/// <summary>Command-line switches of the scripted test mode.</summary>
internal sealed class TestOptions
{
    /// <summary>
    /// Full sequential suite. The facility (S11) comes before the scenarios that need compute; S16 races for a free GPU
    /// the facility left on the floor and S28 races again with a second pickup before the refusal arrives (both while
    /// the floor still has room); S27 tries dataset processing on the guest; S15 runs while the clock is still paused
    /// (no income) and S17 trades through host commands; S19 (job work), S20 (same purchase, tutorial suspended) and
    /// S21 (reward claim) also run with the clock paused; S13 and S14 open the shop and earn, so S10 then runs a day
    /// with income to its end and S22 checks the next-day reward delivery; S18 grows the facility and S25 re-checks
    /// the idle budget on that populated world; S23, S24 and S29 leave (quit, overlay, pause menu) and rejoin; S26
    /// checks the host sweep; S7 ends the session, so it runs last. S9 is a separate single-instance run.
    /// </summary>
    public static readonly string[] Suite =
    {
        "S1", "S2", "S3", "S5", "S4", "S6", "S8", "S11", "S12", "S16", "S28", "S27", "S15", "S17", "S19", "S20", "S21", "S13", "S14", "S10", "S22",
        "S18", "S25", "S30", "S32", "S33", "S35", "S36", "S23", "S24", "S31", "S29", "S26", "S7",
    };

    public string? Role { get; private set; }
    public string JoinAddress { get; private set; } = "127.0.0.1";
    public List<string> Scenarios { get; private set; } = Suite.ToList();
    public bool PerfOff { get; private set; }

    /// <summary>True when <c>--mp-perf</c> was given: the perf patches follow it instead of the config.</summary>
    public bool PerfForced { get; private set; }
    public bool ExitWhenDone { get; private set; }
    public int? Fps { get; private set; }
    public string? Name { get; private set; }
    public bool FullHardware { get; private set; }

    /// <summary>Single-instance, single-player runs: S9 (perf patches) and S34 (offline overhead of the mod).</summary>
    public bool IsPerfRun => Scenarios.Count == 1 && Scenarios[0] is "S9" or "S34";
    public bool IsActive => Role != null || IsPerfRun;

    public static TestOptions Parse(IEnumerable<string> args)
    {
        var options = new TestOptions();
        foreach (var arg in args)
        {
            options.Apply(arg);
        }

        return options;
    }

    private void Apply(string arg)
    {
        if (arg == "--mp-test-host")
        {
            Role = "host";
        }

        if (arg == "--mp-exit")
        {
            ExitWhenDone = true;
        }

        if (TryValue(arg, "--mp-test-join=", out var address))
        {
            Role = "guest";
            JoinAddress = address;
        }

        if (TryValue(arg, "--mp-scenario=", out var scenario))
        {
            Scenarios = scenario.Equals("ALL", StringComparison.OrdinalIgnoreCase)
                ? Suite.ToList()
                : scenario.Split(',').Select(s => s.Trim().ToUpperInvariant()).Where(s => s.Length > 0).ToList();
        }

        if (TryValue(arg, "--mp-perf=", out var perf))
        {
            PerfOff = perf.Equals("off", StringComparison.OrdinalIgnoreCase);
            PerfForced = true;
        }

        if (TryValue(arg, "--mp-fps=", out var fps) && int.TryParse(fps, out var rate))
        {
            Fps = rate;
        }

        if (TryValue(arg, "--mp-name=", out var name))
        {
            Name = name;
        }

        if (TryValue(arg, "--mp-hw-full=", out var full))
        {
            FullHardware = full == "1" || full.Equals("on", StringComparison.OrdinalIgnoreCase);
        }
    }

    private static bool TryValue(string arg, string prefix, out string value)
    {
        value = arg.StartsWith(prefix, StringComparison.Ordinal) ? arg.Substring(prefix.Length) : string.Empty;
        return value.Length > 0;
    }
}

/// <summary>
/// Scripted test mode, enabled only by command-line flags: <c>--mp-test-host</c> or
/// <c>--mp-test-join=ADDRESS</c>, plus <c>--mp-scenario=S1,S2,...|ALL</c> (default ALL),
/// <c>--mp-name=NAME</c>, <c>--mp-exit</c>; <c>--mp-scenario=S9 --mp-perf=on|off</c> runs the
/// single-instance performance measurement. Every observation and verdict is logged with an
/// <c>[MPTEST]</c> prefix; verdict lines read <c>[MPTEST] PASS|FAIL Sx ...</c>.
/// </summary>
internal sealed class AutoTest : MonoBehaviour
{
    private const float ReportSeconds = 5f;
    private const int DefaultFps = 30;

    /// <summary>Frames since the last state line.</summary>
    public static readonly FrameStats Window = new();

    /// <summary>Frames since the current scenario began.</summary>
    public static readonly FrameStats Scenario = new();

    /// <summary>Frames while at least one other player was connected, for the whole run.</summary>
    public static readonly FrameStats Connected = new();

    /// <summary>Extra windows a scenario measures (e.g. one per phase of the working day).</summary>
    public static List<FrameStats> FrameSinks { get; set; } = new();

    private bool _active;
    private TestOptions? _options;

    /// <summary>Called by the plugin right after it parsed the command line, before anything is patched.</summary>
    public void Configure(TestOptions options) => _options = options;

    private void Start()
    {
        var options = _options ?? TestOptions.Parse(Environment.GetCommandLineArgs());
        if (!options.IsActive)
        {
            return;
        }

        _active = true;
        TestLink.Enabled = true;
        Application.logMessageReceivedThreaded += CountGameDiagnostics;
        Log($"role={options.Role ?? "single"} name={Plugin.Settings.Name} scenarios={string.Join(",", options.Scenarios)} perf={(options.PerfOff ? "off" : "on")} startScreen={Screen.width}x{Screen.height}");
        StartCoroutine(TestDisplay.Verify());
        StartCoroutine(new TestRun(this, options).Execute());
        StartCoroutine(Report());
    }

    private void Update()
    {
        if (!_active)
        {
            return;
        }

        var delta = Time.unscaledDeltaTime;
        Window.Add(delta);
        Scenario.Add(delta);
        if (IsConnected())
        {
            Connected.Add(delta);
        }

        foreach (var sink in FrameSinks)
        {
            sink.Add(delta);
        }
    }

    private static bool IsConnected()
    {
        var session = Session.MpSession.Instance;
        return session != null && ((session.Host?.JoinedCount ?? 0) > 0 || session.Client?.Phase == Session.ClientPhase.Playing);
    }

    public static void Log(string message) => Plugin.Log.LogInfo($"[MPTEST] {message}");

    private static int _performanceDrops;
    private static int _navMeshRebuilds;

    /// <summary>The game's own "[Performance Drop #n]" hitch reports so far (whole-frame stalls the session tick cannot see).</summary>
    public static int PerformanceDrops => System.Threading.Volatile.Read(ref _performanceDrops);

    /// <summary>The game's customer NavMesh rebuilds so far ("[Facility NavMesh] Rebuilt").</summary>
    public static int NavMeshRebuilds => System.Threading.Volatile.Read(ref _navMeshRebuilds);

    private static void CountGameDiagnostics(string message, string stackTrace, LogType type)
    {
        if (message.StartsWith("[Performance Drop", StringComparison.Ordinal))
        {
            System.Threading.Interlocked.Increment(ref _performanceDrops);
        }
        else if (message.StartsWith("[Facility NavMesh] Rebuilt", StringComparison.Ordinal))
        {
            System.Threading.Interlocked.Increment(ref _navMeshRebuilds);
        }
    }

    /// <summary>
    /// Session-only settings of the test mode: nothing here is written to the config file or PlayerPrefs
    /// (the player's own name, address and display settings stay as they are).
    /// </summary>
    public static void ApplySession(TestOptions options)
    {
        if (!options.IsActive)
        {
            return;
        }

        Plugin.Settings.SessionOnly = true;
        Plugin.Settings.SessionName = options.Name;
        Plugin.Settings.PerfPatchesForced = options.PerfForced ? !options.PerfOff : null;
        Plugin.Settings.ForceFullHardwareRestore = options.FullHardware;
        TestDisplay.Fps = options.Fps ?? DefaultFps;
        TestDisplay.Enforce();
    }

    private static IEnumerator Report()
    {
        while (true)
        {
            yield return new WaitForSecondsRealtime(ReportSeconds);
            Log($"{TestProbe.Describe()} window[{Window.Describe()}]");
            Window.Clear();
        }
    }
}
