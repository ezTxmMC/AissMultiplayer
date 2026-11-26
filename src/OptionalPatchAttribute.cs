using System;

namespace AissMultiplayer;

/// <summary>
/// Marks a Harmony patch class that is applied only when its feature is on (see <see cref="Plugin"/>), so
/// single-player sessions with the experimental performance switches off run the game's code unpatched.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false)]
internal sealed class OptionalPatchAttribute : Attribute
{
    /// <summary>The perf probe (S9 measurements, warmup hand-back of staged bodies).</summary>
    public const string PerfProbe = "perf-probe";

    /// <summary>Asynchronous wander paths (Performance.AsyncPedestrianPathsExperimental).</summary>
    public const string AsyncPaths = "async-paths";

    /// <summary>Test mode's forced 960x540 windowed display.</summary>
    public const string TestDisplay = "test-display";

    public OptionalPatchAttribute(string feature)
    {
        Feature = feature;
    }

    public string Feature { get; }
}
