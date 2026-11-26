using System;
using System.Collections.Generic;

namespace AissMultiplayer.World;

/// <summary>
/// Chooses which save participants the next fallback sweep captures. A sweep catches edits no hook reports,
/// so it runs on an idle machine and must stay cheap per frame: a slice holds participants until their last
/// measured capture cost reaches <see cref="BudgetMs"/> (always at least one), and a costly participant that
/// has not changed for a few cycles is only swept every <see cref="CostlyEvery"/>th cycle.
/// </summary>
internal sealed class SweepPlanner
{
    public const double BudgetMs = 2.0;
    public const double CostlyMs = 1.0;
    public const int QuietCycles = 3;
    public const int CostlyEvery = 3;
    private const int MaxSlice = 8;
    private const double UnknownCostMs = 0.5;

    private readonly Dictionary<string, int> _quiet = new(StringComparer.Ordinal);
    private int _index;

    /// <summary>Completed passes over the participant list.</summary>
    public int Cycle { get; private set; }

    /// <summary>True when the last <see cref="Next"/> started a new pass (data-only fields are swept then).</summary>
    public bool StartedCycle { get; private set; }

    /// <summary>The next slice; <paramref name="costMs"/> returns a participant's last capture cost (NaN when unknown).</summary>
    public List<string> Next(IReadOnlyList<string> ids, Func<string, double> costMs)
    {
        var slice = new List<string>();
        StartedCycle = false;
        var spent = 0.0;
        for (var visited = 0; visited < ids.Count && slice.Count < MaxSlice; visited++)
        {
            if (_index >= ids.Count)
            {
                _index = 0;
                Cycle++;
            }

            StartedCycle |= _index == 0;
            var id = ids[_index];
            var cost = costMs(id);
            cost = double.IsNaN(cost) ? UnknownCostMs : cost;
            if (slice.Count > 0 && spent + cost > BudgetMs)
            {
                break;
            }

            _index++;
            if (IsResting(id, cost))
            {
                continue;
            }

            slice.Add(id);
            spent += cost;
        }

        return slice;
    }

    /// <summary>Records whether the slice's capture found a change (a change resets every participant of the slice).</summary>
    public void Report(IEnumerable<string> slice, bool changed)
    {
        foreach (var id in slice)
        {
            _quiet[id] = changed ? 0 : Quiet(id) + 1;
        }
    }

    public void Reset()
    {
        _quiet.Clear();
        _index = 0;
        Cycle = 0;
    }

    private bool IsResting(string id, double cost) => cost > CostlyMs && Quiet(id) >= QuietCycles && Cycle % CostlyEvery != 0;

    private int Quiet(string id) => _quiet.TryGetValue(id, out var cycles) ? cycles : 0;
}
