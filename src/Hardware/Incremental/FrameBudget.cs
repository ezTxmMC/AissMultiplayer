using System;
using System.Collections.Generic;

namespace AissMultiplayer.Hardware.Incremental;

/// <summary>
/// Per-frame budget of a time-sliced hardware job. Steps run while the frame's spent time stays under the budget;
/// at least one step runs per frame (the job always progresses), and a step whose expected cost exceeds what is
/// left only starts at the top of a frame, so two expensive steps never share one. Expected costs are a moving
/// average per step kind (the first sample of a kind is taken as is). Pure.
/// </summary>
internal sealed class FrameBudget
{
    public const double DefaultBudgetMs = 4.0;
    private const double Smoothing = 0.3;

    private readonly Dictionary<string, double> _expected = new(StringComparer.Ordinal);

    public FrameBudget(double budgetMs = DefaultBudgetMs)
    {
        BudgetMs = budgetMs;
    }

    public double BudgetMs { get; }

    /// <summary>Unknown kinds are expected to cost the whole budget: they run alone at the top of a frame until measured.</summary>
    public double Expected(string kind) => _expected.TryGetValue(kind, out var ms) ? ms : BudgetMs;

    /// <summary>Whether a step of <paramref name="kind"/> may start after <paramref name="stepsThisFrame"/> steps that spent <paramref name="spentMs"/>.</summary>
    public bool MayStart(string kind, double spentMs, int stepsThisFrame)
    {
        if (stepsThisFrame == 0)
        {
            return true;
        }

        return spentMs < BudgetMs && spentMs + Expected(kind) <= BudgetMs;
    }

    public void Record(string kind, double ms) =>
        _expected[kind] = _expected.TryGetValue(kind, out var old) ? (old * (1 - Smoothing)) + (ms * Smoothing) : ms;
}
