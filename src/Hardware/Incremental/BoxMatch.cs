using System.Collections.Generic;

namespace AissMultiplayer.Hardware.Incremental;

/// <summary>
/// Finds the scene box a document entry means: same identity (<see cref="HardwareIdentity.BoxIdentity"/>), nearest
/// position within a bound, not yet claimed by another entry. Pure, so the pairing rules are unit tested.
/// </summary>
internal static class BoxMatch
{
    public const double MaxMeters = 3.0;

    public readonly struct Candidate
    {
        public Candidate(string identity, double x, double y, double z)
        {
            Identity = identity;
            X = x;
            Y = y;
            Z = z;
        }

        public string Identity { get; }
        public double X { get; }
        public double Y { get; }
        public double Z { get; }
    }

    /// <summary>Index of the nearest unclaimed candidate of <paramref name="identity"/> within <paramref name="maxMeters"/>, or -1.</summary>
    public static int Nearest(IReadOnlyList<Candidate> scene, bool[] claimed, string identity, double x, double y, double z, double maxMeters = MaxMeters)
    {
        var best = -1;
        var bestSq = maxMeters * maxMeters;
        for (var i = 0; i < scene.Count; i++)
        {
            if (claimed[i] || scene[i].Identity != identity)
            {
                continue;
            }

            var dx = scene[i].X - x;
            var dy = scene[i].Y - y;
            var dz = scene[i].Z - z;
            var sq = (dx * dx) + (dy * dy) + (dz * dz);
            if (sq <= bestSq)
            {
                bestSq = sq;
                best = i;
            }
        }

        return best;
    }

    /// <summary>
    /// A removal whose box is not found is already done when the scene holds no more boxes of that identity than the
    /// target does (someone else's edit, or the scene never had it): nothing to remove, the target state holds.
    /// </summary>
    public static bool RemovalSatisfied(int sceneCount, int targetCount) => sceneCount <= targetCount;

    /// <summary>An addition is already done when the scene holds at least as many boxes of that identity as the target.</summary>
    public static bool AdditionSatisfied(int sceneCount, int targetCount) => sceneCount >= targetCount;
}
