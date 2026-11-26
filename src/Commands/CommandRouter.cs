using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace AissMultiplayer.Commands;

/// <summary>
/// Host side of guest commands. A guest action the host simulates (training, service plans, the open
/// sign, purchases with stock, job work) is not merged as state: the host runs the same game method, so the
/// simulation sees exactly what a local click would have caused and validates it against the host's own
/// wallet and stock. Waiting, ordering and refusal rules live in <see cref="CommandQueue"/>.
/// </summary>
internal sealed class CommandRouter
{
    public const int MaxQueuedPerPlayer = CommandQueue.MaxQueuedPerPlayer;
    public const float StaleMoneySeconds = CommandQueue.StaleMoneySeconds;

    private static readonly Dictionary<string, CommandSpec> Specs = BuildSpecs();

    private readonly CommandQueue _queue = new(() => Time.realtimeSinceStartup, verb => Specs.TryGetValue(verb, out var spec) ? spec : null);

    public int Executed { get; private set; }
    public int Failures => _queue.Failures;
    public int Purged => _queue.Purged;
    public int StaleRefused => _queue.StaleRefused;
    public float LastExecuteMs { get; private set; }
    public int QueuedCount => _queue.QueuedCount;

    /// <summary>True while the host runs a guest's command (host-side patches use it to skip local UI effects).</summary>
    public static bool Executing { get; private set; }

    /// <summary>The player whose command runs now (-1 outside a command).</summary>
    public static int CurrentPlayerId { get; private set; } = -1;

    /// <summary>Where a player's avatar stands on the host (set by the host session; null when unknown).</summary>
    public static Func<int, Vector3?> PlayerPosition { get; set; } = _ => null;

    /// <summary>Queues a command; null, or why it was refused at once.</summary>
    public string? TryEnqueue(PendingCommand command) => _queue.TryEnqueue(command);

    /// <summary>A departed player's waiting commands are dropped: nobody would see their result, and a purchase must not run later.</summary>
    public int Purge(int playerId) => _queue.Purge(playerId);

    /// <summary>Runs the commands that can run (see <see cref="CommandQueue.Tick"/>).</summary>
    public void Tick(Func<IReadOnlyCollection<string>?, string?> blockedBy, Action<PendingCommand, CommandOutcome> done, Action<PendingCommand, string> queued) =>
        _queue.Tick(blockedBy, Execute, done, queued);

    public CommandOutcome Execute(string verb, JObject args)
    {
        if (!Specs.TryGetValue(verb, out var spec))
        {
            return CommandOutcome.Fail($"unknown command '{verb}'");
        }

        var watch = System.Diagnostics.Stopwatch.StartNew();
        Executing = true;
        CurrentPlayerId = _queue.Current?.PlayerId ?? -1;
        try
        {
            var outcome = spec.Handler(args);
            Executed++;
            Plugin.Log.LogInfo($"command {verb} {args.ToString(Newtonsoft.Json.Formatting.None)} -> {(outcome.Ok ? "ok" : "failed")}: {outcome.Message}");
            return outcome;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NullReferenceException or FormatException or KeyNotFoundException)
        {
            Plugin.Log.LogWarning($"command {verb} failed: {ex}");
            return CommandOutcome.Fail($"{verb}: {ex.Message}");
        }
        finally
        {
            Executing = false;
            CurrentPlayerId = -1;
            LastExecuteMs = (float)watch.Elapsed.TotalMilliseconds;
        }
    }

    public static bool IsKnown(string verb) => Specs.ContainsKey(verb);

    private static Dictionary<string, CommandSpec> BuildSpecs()
    {
        var specs = new Dictionary<string, CommandSpec>(StringComparer.Ordinal);
        var legacy = LabCommands.Handlers().Select(h => new CommandSpec(h.Verb, h.Handler, LabCommands.DependsOn))
            .Concat(ServiceCommands.Handlers().Select(h => new CommandSpec(h.Verb, h.Handler, ServiceCommands.DependsOn, h.Verb == "svc.billboard")))
            .Concat(ShopCommands.Handlers().Select(h => new CommandSpec(h.Verb, h.Handler, ShopCommands.DependsOn)))
            .Concat(MarketCommands.Handlers().Select(h => new CommandSpec(h.Verb, h.Handler, MarketCommands.DependsOn, h.Verb == "coin.buy")));
        foreach (var spec in legacy.Concat(JobCommands.Specs()).Concat(StoreCommands.Specs()).Concat(MinigameCommands.Specs()).Concat(MiningCommands.Specs()))
        {
            specs[spec.Verb] = spec;
        }

        return specs;
    }
}
