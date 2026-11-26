using System;
using System.Collections.Generic;
using System.Linq;

namespace AissMultiplayer.World;

/// <summary>One slice of the host's periodic simulation commit: a participant's fields (or the data-only fields).</summary>
internal sealed class SimulationGroup
{
    public SimulationGroup(string id, IEnumerable<string> keys)
    {
        Id = id;
        Keys = new HashSet<string>(keys, StringComparer.Ordinal);
    }

    public string Id { get; }
    public HashSet<string> Keys { get; }
}

/// <summary>
/// Plans the host's simulation commit as atomic slices. Every <c>cycleSeconds</c> a cycle starts and each group
/// is handed out once, one per call (one per frame): the caller captures and commits a group in the same frame,
/// so no scene, world or replica change can happen between a capture and its commit, and a frame pays for one
/// group, not the whole simulation. Groups hold disjoint keys, so splitting them over frames reopens no race.
/// Pure: the clock is passed in.
/// </summary>
internal sealed class SimulationSlices
{
    private readonly float _cycleSeconds;
    private readonly Queue<SimulationGroup> _due = new();
    private List<SimulationGroup> _groups = new();
    private float _nextCycle;

    public SimulationSlices(float cycleSeconds)
    {
        _cycleSeconds = cycleSeconds;
    }

    public IReadOnlyList<SimulationGroup> Groups => _groups;

    /// <summary>True while the current cycle still has groups to hand out.</summary>
    public bool InCycle => _due.Count > 0;

    public int CyclesStarted { get; private set; }

    /// <summary>Builds one group per participant (keys owned by an earlier group are not repeated) plus the data-only group.</summary>
    public static List<SimulationGroup> Build(IEnumerable<(string Id, IEnumerable<string> Keys)> participants, IEnumerable<string> dataOnly)
    {
        var taken = new HashSet<string>(StringComparer.Ordinal);
        var groups = new List<SimulationGroup>();
        foreach (var (id, keys) in participants)
        {
            var own = keys.Where(taken.Add).ToList();
            if (own.Count > 0)
            {
                groups.Add(new SimulationGroup(id, own));
            }
        }

        var rest = dataOnly.Where(taken.Add).ToList();
        if (rest.Count > 0)
        {
            groups.Add(new SimulationGroup(DataOnlyId, rest));
        }

        return groups;
    }

    public void SetGroups(List<SimulationGroup> groups)
    {
        _groups = groups;
        _due.Clear();
    }

    public void Reset(float now)
    {
        _due.Clear();
        _nextCycle = now;
    }

    /// <summary>The next group to capture and commit now, or null (cycle done, next not due yet).</summary>
    public SimulationGroup? Next(float now)
    {
        if (_due.Count == 0 && now >= _nextCycle && _groups.Count > 0)
        {
            _nextCycle = now + _cycleSeconds;
            CyclesStarted++;
            foreach (var group in _groups)
            {
                _due.Enqueue(group);
            }
        }

        return _due.Count > 0 ? _due.Dequeue() : null;
    }

    public const string DataOnlyId = "data-only";

    /// <summary>
    /// Keys of <paramref name="group"/> a capture may take now: a field still waiting for its restore or settling
    /// keeps the remote value. A participant writes all its fields at once, so one held field holds back its whole
    /// group (it is captured next cycle); data-only fields have no participant and are held one by one.
    /// </summary>
    public static List<string> Capturable(SimulationGroup group, ICollection<string> pending, IEnumerable<string> settling)
    {
        var held = new HashSet<string>(settling, StringComparer.Ordinal);
        held.UnionWith(pending);
        if (group.Id != DataOnlyId && group.Keys.Any(held.Contains))
        {
            return new List<string>();
        }

        return group.Keys.Where(k => !held.Contains(k)).OrderBy(k => k, StringComparer.Ordinal).ToList();
    }
}
