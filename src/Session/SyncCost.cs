using System;
using System.Collections.Generic;
using System.Linq;

namespace AissMultiplayer.Session;

/// <summary>
/// CPU time of the whole multiplayer path per frame (receive, merge, capture, diff, commit, broadcast,
/// restore), measured with a stopwatch around the session tick, so the cost is never under-reported by
/// timing only one stage. Every figure of one description comes from the same sample list: the rolling
/// window (about a minute at 30 fps) or the current phase (tests start one per measured window).
/// </summary>
internal static class SyncCost
{
    private const int Window = 1800;
    private const int MaxPhaseSamples = 200_000;

    private static readonly Queue<double> Samples = new();
    private static readonly List<double> Phase = new();

    /// <summary>Phase frames whose sync work contained a garbage collection (the pause counts in the frame's time).</summary>
    private static readonly List<double> PhaseWithGc = new();

    public static long Frames { get; private set; }

    /// <summary>Set by the session for a frame that serves a join (welcome, baseline, the joining guest's world load).</summary>
    private static bool _joinFrame;

    /// <summary>Worst frame of sync work since the scenario began (join frames excluded), and where its time went.</summary>
    public static double ScenarioMaxMs { get; private set; }
    public static string ScenarioWorst { get; private set; } = "-";

    /// <summary>Worst frame of sync work over the whole session (join frames excluded), in which scenario, and where its time went.</summary>
    public static double SessionMaxMs { get; private set; }
    public static string SessionWorst { get; private set; } = "-";

    /// <summary>Worst frame that served a join (reported apart: a join may load the whole world).</summary>
    public static double JoinMaxMs { get; private set; }

    /// <summary>Sync frames over the 50 ms smoothness budget, per scenario and over the session (join frames excluded).</summary>
    public static int ScenarioOverBudget { get; private set; }
    public static int SessionOverBudget { get; private set; }
    public const double BudgetMs = 50d;
    private static string _scenario = "-";

    public static void MarkJoinFrame() => _joinFrame = true;

    public static void BeginScenario(string name)
    {
        _scenario = name;
        ScenarioMaxMs = 0d;
        ScenarioWorst = "-";
        ScenarioOverBudget = 0;
    }

    /// <param name="collected">A garbage collection ran during the measured work (its pause is in the figure).</param>
    public static void Record(double milliseconds, bool collected = false)
    {
        if (_joinFrame)
        {
            _joinFrame = false;
            JoinMaxMs = Math.Max(JoinMaxMs, milliseconds);
        }
        else
        {
            TrackWorst(milliseconds, collected);
        }

        if (collected && PhaseWithGc.Count < MaxPhaseSamples)
        {
            PhaseWithGc.Add(milliseconds);
        }
        else if (!collected)
        {
            PhaseMaxWithoutGcMs = Math.Max(PhaseMaxWithoutGcMs, milliseconds);
        }

        Frames++;
        Samples.Enqueue(milliseconds);
        if (Samples.Count > Window)
        {
            Samples.Dequeue();
        }

        if (Phase.Count < MaxPhaseSamples)
        {
            Phase.Add(milliseconds);
        }
    }

    /// <summary>Most sync work of one frame in the current phase (ms; 0 when none).</summary>
    public static double PhaseMaxMs => Phase.Count == 0 ? 0d : Phase.Max();

    /// <summary>Most sync work of one frame in the current phase among frames without a garbage collection (ms).</summary>
    public static double PhaseMaxWithoutGcMs { get; private set; }

    /// <summary>Most sync work of one frame in the current phase that contained a garbage collection (ms; 0 when none).</summary>
    public static double PhaseGcMaxMs => PhaseWithGc.Count == 0 ? 0d : PhaseWithGc.Max();

    /// <summary>Starts a new measured window for <see cref="DescribePhase"/>.</summary>
    public static void BeginPhase()
    {
        Phase.Clear();
        PhaseWithGc.Clear();
        PhaseMaxWithoutGcMs = 0d;
    }

    private static void TrackWorst(double milliseconds, bool collected)
    {
        if (milliseconds > BudgetMs)
        {
            ScenarioOverBudget++;
            SessionOverBudget++;
        }

        if (milliseconds <= ScenarioMaxMs && milliseconds <= SessionMaxMs)
        {
            return;
        }

        var where = $"{milliseconds:0.0} ms{(collected ? " (gc)" : string.Empty)} frame {UnityEngine.Time.frameCount}: {FrameTrace.Describe()}";
        if (milliseconds > ScenarioMaxMs)
        {
            ScenarioMaxMs = milliseconds;
            ScenarioWorst = where;
        }

        if (milliseconds > SessionMaxMs)
        {
            SessionMaxMs = milliseconds;
            SessionWorst = $"[{_scenario}] {where}";
        }
    }

    public static string Describe() => Summarize(Samples.ToList(), "syncMs");

    public static string DescribePhase() =>
        $"{Summarize(new List<double>(Phase), "phaseSyncMs")} gcFrames={PhaseWithGc.Count}" +
        (PhaseWithGc.Count > 0 ? $" gcFrameMaxMs={PhaseWithGc.Max():0.0}" : string.Empty);

    private static string Summarize(List<double> samples, string label)
    {
        if (samples.Count == 0)
        {
            return $"{label}=none";
        }

        var sorted = samples.OrderBy(s => s).ToList();
        double At(double q) => sorted[Math.Max(0, (int)Math.Ceiling(sorted.Count * q) - 1)];
        return $"{label} p50={At(0.5):0.00} p95={At(0.95):0.00} p99={At(0.99):0.00} max={sorted[sorted.Count - 1]:0.0} avg={sorted.Average():0.000} n={sorted.Count}";
    }
}
