using System;
using System.Collections.Generic;
using System.Linq;

namespace AissMultiplayer.Commands;

/// <summary>
/// Something the host consumed for a guest that only becomes final once the guest uses it (a sign-change
/// permit: the edit itself is ordinary guest state). Until one of <see cref="ConfirmKeys"/> arrives in a patch
/// of that player the consumption is provisional; <see cref="Refund"/> gives it back when the player leaves,
/// releases it or lets it expire, so nothing paid on the host is lost on the guest's side.
/// </summary>
internal sealed class CommandLease
{
    public int PlayerId { get; init; }
    public int Seq { get; init; }
    public string Verb { get; init; } = string.Empty;
    public IReadOnlyCollection<string> ConfirmKeys { get; init; } = Array.Empty<string>();
    public Action Refund { get; init; } = () => { };
    public float ExpiresAt { get; init; }
}

/// <summary>
/// The host's open leases (pure; the clock is passed in, so the rules are unit tested). Every lease ends exactly
/// once: confirmed by a patch, or refunded by <see cref="Release"/>, <see cref="RemovePlayer"/> or <see cref="Expire"/>.
/// </summary>
internal sealed class LeaseBook
{
    private readonly List<CommandLease> _open = new();

    public int OpenCount => _open.Count;
    public int Confirmed { get; private set; }
    public int Refunded { get; private set; }

    public void Add(CommandLease lease) => _open.Add(lease);

    /// <summary>A patch of <paramref name="playerId"/> changed <paramref name="changedKeys"/>: the oldest lease it confirms ends.</summary>
    public int Confirm(int playerId, IEnumerable<string> changedKeys)
    {
        var changed = new HashSet<string>(changedKeys, StringComparer.Ordinal);
        var lease = _open.FirstOrDefault(l => l.PlayerId == playerId && l.ConfirmKeys.Any(changed.Contains));
        if (lease == null)
        {
            return 0;
        }

        _open.Remove(lease);
        Confirmed++;
        return 1;
    }

    /// <summary>The guest gave one lease of <paramref name="verb"/> back unused (closed the sign editor without an edit).</summary>
    public List<CommandLease> Release(int playerId, string verb) => End(_open.Where(l => l.PlayerId == playerId && l.Verb == verb).Take(1).ToList());

    /// <summary>The player left: every lease they still hold is given back.</summary>
    public List<CommandLease> RemovePlayer(int playerId) => End(_open.Where(l => l.PlayerId == playerId).ToList());

    public List<CommandLease> Expire(float now) => End(_open.Where(l => now >= l.ExpiresAt).ToList());

    public List<CommandLease> Clear() => End(_open.ToList());

    private List<CommandLease> End(List<CommandLease> leases)
    {
        foreach (var lease in leases)
        {
            _open.Remove(lease);
            Refunded++;
            lease.Refund();
        }

        return leases;
    }
}
