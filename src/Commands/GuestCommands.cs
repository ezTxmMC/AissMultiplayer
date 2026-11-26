using System;
using System.Collections.Generic;
using AissMultiplayer.Session;
using AissMultiplayer.World;
using Newtonsoft.Json.Linq;

namespace AissMultiplayer.Commands;

/// <summary>
/// Guest side of commands. Patched game methods call <see cref="TryForward"/>: while connected the
/// call is sent to the host instead of running locally (no prediction: a rejected guess would stick,
/// because the replica only restores keys whose host value moved). The effect arrives as a world update.
/// </summary>
internal static class GuestCommands
{
    private static readonly Dictionary<int, Action<bool, string>?> Callbacks = new();
    private static readonly Dictionary<int, string> Verbs = new();

    public static int Sent { get; private set; }

    /// <summary>
    /// A sent command whose answer runs local code (a callback) is still unanswered: a graceful leave waits for it
    /// (bounded), so the answer is handled before the session ends. The host makes the outcome safe either way.
    /// </summary>
    public static bool AwaitingCallbacks
    {
        get
        {
            foreach (var callback in Callbacks.Values)
            {
                if (callback != null)
                {
                    return true;
                }
            }

            return false;
        }
    }
    public static int Succeeded { get; private set; }
    public static int Failures { get; private set; }
    public static int Queued { get; private set; }
    public static string LastMessage { get; private set; } = string.Empty;

    /// <summary>World patches (not commands) the host refused; counted apart so command failures stay exact.</summary>
    public static int PatchRefusals { get; private set; }
    public static string LastRefusal { get; private set; } = string.Empty;

    /// <summary>Last result per verb (tests read what the host answered to a specific action).</summary>
    public static readonly Dictionary<string, (bool Ok, string Message)> LastByVerb = new(StringComparer.Ordinal);

    /// <summary>True when this machine is a guest in the world and not replaying the host's state.</summary>
    public static bool ShouldForward
    {
        get
        {
            var client = MpSession.Instance?.Client;
            return MpSession.IsClient && client != null && client.Phase == ClientPhase.Playing && !GameWorld.IsRestoring;
        }
    }

    /// <summary>
    /// Sends the command if this machine is a guest; false means "run the original method". <paramref name="notice"/>
    /// is shown at once (the action is on its way, not done); <paramref name="flushKeys"/> are captured and sent
    /// before the command so the host has them.
    /// </summary>
    public static bool TryForward(string verb, JObject args, Action<bool, string>? onResult = null, string? notice = null, IEnumerable<string>? flushKeys = null)
    {
        if (MpSession.Instance?.Client?.IsLeaving == true)
        {
            // Leaving: the action can no longer reach the host and must not run locally either.
            GuestNotice.Show("leaving", "You are leaving the session; that action was not sent to the host.");
            return true;
        }

        if (!ShouldForward)
        {
            return false;
        }

        var seq = MpSession.Instance!.Client!.SendCommand(verb, args, flushKeys);
        Callbacks[seq] = onResult;
        Verbs[seq] = verb;
        Sent++;
        Plugin.Log.LogInfo($"sent command #{seq} {verb} {args.ToString(Newtonsoft.Json.Formatting.None)}");
        if (notice != null)
        {
            GuestNotice.Show(verb, notice);
        }

        return true;
    }

    public static void OnQueued(int seq, string reason)
    {
        Queued++;
        Plugin.Log.LogInfo($"command #{seq} queued on the host: {reason}");
        GuestNotice.Show("queued", $"host busy ({reason}); your action is queued and runs when the host is ready");
    }

    /// <summary>The host refused a world patch (a purchase it could not pay, an item another player took first).</summary>
    public static void OnPatchRefused(int seq, string message)
    {
        PatchRefusals++;
        LastRefusal = message;
        Plugin.Log.LogInfo($"patch {seq} refused: {message}");
        MpSession.Instance?.PostSystemMessage($"host: {message}");
    }

    public static void OnResult(int seq, bool ok, string message)
    {
        Succeeded += ok ? 1 : 0;
        Failures += ok ? 0 : 1;
        LastMessage = message;
        if (Verbs.TryGetValue(seq, out var verb))
        {
            LastByVerb[verb] = (ok, message);
            Verbs.Remove(seq);
        }

        Plugin.Log.LogInfo($"command #{seq} {(ok ? "done" : "failed")}: {message}");
        if (!ok)
        {
            MpSession.Instance?.PostSystemMessage($"host: {message}");
        }

        if (!Callbacks.TryGetValue(seq, out var callback))
        {
            return;
        }

        Callbacks.Remove(seq);
        try
        {
            callback?.Invoke(ok, message);
        }
        catch (Exception e)
        {
            // A callback only updates the guest's own UI or replays a confirmed call; its failure must not
            // close the session as a protocol error.
            Plugin.Log.LogError($"command #{seq} result handler failed: {e}");
        }
    }

    public static void Reset()
    {
        Callbacks.Clear();
        Verbs.Clear();
        StoreCommands.ResetGuest();
    }
}

/// <summary>
/// In-game notice for guests: the game has no general toast, so notices use the session's on-screen feed
/// (always drawn while a line is recent, see Ui.MpOverlay), throttled per topic so a held key does not spam it.
/// </summary>
internal static class GuestNotice
{
    private const float RepeatSeconds = 6f;
    private static readonly Dictionary<string, float> NextByTopic = new(StringComparer.Ordinal);

    public static void Show(string topic, string text)
    {
        var now = UnityEngine.Time.realtimeSinceStartup;
        if (NextByTopic.TryGetValue(topic, out var next) && now < next)
        {
            return;
        }

        NextByTopic[topic] = now + RepeatSeconds;
        MpSession.Instance?.PostSystemMessage(text);
    }

    /// <summary>Guest-only block: true (and a notice) when this machine is a connected guest.</summary>
    public static bool Blocked(string topic, string text)
    {
        if (!MpSession.IsClient)
        {
            return false;
        }

        Show(topic, text);
        Plugin.Log.LogInfo($"guest action blocked ({topic})");
        BlockedCount++;
        return true;
    }

    public static int BlockedCount { get; private set; }
}
