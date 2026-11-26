using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace AissMultiplayer.Commands;

/// <summary>What a command did on the host: success, a message for the guest and the save fields it touched.</summary>
internal sealed class CommandOutcome
{
    public CommandOutcome(bool ok, string message, params string[] keys)
    {
        Ok = ok;
        Message = message;
        Keys = keys;
    }

    public bool Ok { get; }
    public string Message { get; }
    public IReadOnlyList<string> Keys { get; }

    /// <summary>A change the handler already describes as a patch (a box it spawned): committed without a scene capture.</summary>
    public JObject? Patch { get; init; }

    /// <summary>A provisional consumption the host refunds unless the guest confirms it (see <see cref="LeaseBook"/>).</summary>
    public CommandLease? Lease { get; init; }

    /// <summary>The guest gives back one open lease of this verb unused.</summary>
    public string? ReleaseVerb { get; init; }

    public static CommandOutcome Fail(string message) => new(false, message);
}

/// <summary>
/// One command verb: its handler, the save fields it reads or writes (it waits only while one of those is
/// still being applied to the host scene; null means any), and whether it spends money (such a command is
/// refused when it waited too long, instead of charging for a decision the guest made long ago).
/// </summary>
internal sealed class CommandSpec
{
    public CommandSpec(string verb, Func<JObject, CommandOutcome> handler, string[]? dependsOn, bool spends = false)
    {
        Verb = verb;
        Handler = handler;
        DependsOn = dependsOn;
        Spends = spends;
    }

    public string Verb { get; }
    public Func<JObject, CommandOutcome> Handler { get; }
    public string[]? DependsOn { get; }
    public bool Spends { get; }
}

/// <summary>One guest command waiting for the host scene.</summary>
internal sealed class PendingCommand
{
    public int PlayerId { get; init; }
    public int Seq { get; init; }
    public string Verb { get; init; } = string.Empty;
    public JObject Args { get; init; } = new();
    public float ReceivedAt { get; init; }
    public bool QueuedNotified { get; set; }
}

/// <summary>
/// The host's queue of guest commands, free of the game: the clock and the verb table are passed in, so its
/// rules are unit tested. A command waits only while a field it depends on is still being applied to the host
/// scene; the guest is told once that it waits. One player's commands keep their order; other players' commands
/// may pass a waiting one. A purchase that waited <see cref="StaleMoneySeconds"/> is refused rather than charged.
/// </summary>
internal sealed class CommandQueue
{
    /// <summary>Commands one guest may have waiting; more are refused at once (a flood cannot grow the queue).</summary>
    public const int MaxQueuedPerPlayer = 32;

    /// <summary>A purchase that waited this long is refused rather than charged.</summary>
    public const float StaleMoneySeconds = 20f;

    /// <summary>Any other command fails after waiting this long for the host's free hands.</summary>
    public const float BusyTimeoutSeconds = 120f;

    private readonly List<PendingCommand> _queue = new();
    private readonly Func<float> _clock;
    private readonly Func<string, CommandSpec?> _specOf;

    public CommandQueue(Func<float> clock, Func<string, CommandSpec?> specOf)
    {
        _clock = clock;
        _specOf = specOf;
    }

    public int Failures { get; private set; }
    public int Purged { get; private set; }
    public int StaleRefused { get; private set; }
    public int QueuedCount => _queue.Count;

    /// <summary>The command whose handler is running (its player id: handlers that act near the player need it).</summary>
    public PendingCommand? Current { get; private set; }

    /// <summary>Queues a command; null, or why it was refused at once.</summary>
    public string? TryEnqueue(PendingCommand command)
    {
        if (_queue.Count(c => c.PlayerId == command.PlayerId) >= MaxQueuedPerPlayer)
        {
            return $"too many actions waiting on the host ({MaxQueuedPerPlayer}); '{command.Verb}' was not run";
        }

        _queue.Add(command);
        return null;
    }

    /// <summary>A departed player's waiting commands are dropped: nobody would see their result, and a purchase must not run later.</summary>
    public int Purge(int playerId)
    {
        var removed = _queue.RemoveAll(c => c.PlayerId == playerId);
        Purged += removed;
        return removed;
    }

    /// <summary>
    /// Runs the commands that can run. <paramref name="blockedBy"/> says why a command's fields are not in the
    /// scene yet (null when they are); <paramref name="execute"/> runs one; <paramref name="done"/> commits and
    /// answers; <paramref name="queued"/> tells the guest once that its command waits.
    /// </summary>
    public void Tick(Func<IReadOnlyCollection<string>?, string?> blockedBy, Func<string, JObject, CommandOutcome> execute, Action<PendingCommand, CommandOutcome> done, Action<PendingCommand, string> queued)
    {
        var held = new HashSet<int>();
        for (var i = 0; i < _queue.Count;)
        {
            var command = _queue[i];
            if (held.Contains(command.PlayerId))
            {
                i++;
                continue;
            }

            var spec = _specOf(command.Verb);
            var waited = _clock() - command.ReceivedAt;
            var blocker = blockedBy(spec?.DependsOn);
            if (blocker != null && waited < (spec?.Spends == true ? StaleMoneySeconds : BusyTimeoutSeconds))
            {
                if (!command.QueuedNotified)
                {
                    command.QueuedNotified = true;
                    queued(command, blocker);
                }

                held.Add(command.PlayerId);
                i++;
                continue;
            }

            _queue.RemoveAt(i);
            Current = command;
            CommandOutcome outcome;
            try
            {
                outcome = blocker == null ? execute(command.Verb, command.Args) : TimedOut(spec, blocker, waited);
            }
            finally
            {
                Current = null;
            }

            Failures += outcome.Ok ? 0 : 1;
            done(command, outcome);
        }
    }

    /// <summary>
    /// The first of <paramref name="keys"/> that holds a command back (null: none; null keys: any pending or settling
    /// field). A key written <c>~Key</c> only waits while that field is being applied (a restore settling, a hardware
    /// job), not while it is queued behind the host's busy hands: the command needs a consistent scene, not that value.
    /// </summary>
    public static string? Blocking(IReadOnlyCollection<string>? keys, ICollection<string> pending, ICollection<string> settling)
    {
        if (keys == null)
        {
            return pending.Concat(settling).FirstOrDefault();
        }

        foreach (var key in keys)
        {
            var settleOnly = key.StartsWith("~", StringComparison.Ordinal);
            var name = settleOnly ? key.Substring(1) : key;
            if (settling.Contains(name) || (!settleOnly && pending.Contains(name)))
            {
                return name;
            }
        }

        return null;
    }

    private CommandOutcome TimedOut(CommandSpec? spec, string blocker, float waited)
    {
        if (spec?.Spends == true)
        {
            StaleRefused++;
            return CommandOutcome.Fail($"'{spec.Verb}' waited {waited:0} s on the host ({blocker}) and was not run; nothing was charged, try again");
        }

        return CommandOutcome.Fail($"host busy ({blocker}), retry");
    }
}
