using System;
using System.Collections;
using System.Collections.Generic;
using AissMultiplayer.Session;
using UnityEngine;

namespace AissMultiplayer.Testing;

/// <summary>Holds the result of a coroutine wait.</summary>
internal sealed class TestValue
{
    public string? Text { get; set; }
    public bool Ok => Text != null;
}

/// <summary>
/// Key/value channel between the two test instances over the session's own connection
/// (<c>TestSignal</c> packets). Values persist for the whole process, so a key published before
/// the other side asks for it is not lost; keys are unique per scenario step.
/// </summary>
internal static class TestLink
{
    private const float ResendSeconds = 2f;

    private static readonly Dictionary<string, string> Received = new(StringComparer.Ordinal);

    public static bool Enabled { get; set; }

    public static void Receive(string text)
    {
        if (!Enabled)
        {
            return;
        }

        var split = text.IndexOf('=');
        if (split <= 0)
        {
            return;
        }

        Received[text.Substring(0, split)] = text.Substring(split + 1);
    }

    public static void Publish(string key, string value)
    {
        AutoTest.Log($"publish {key}={value}");
        MpSession.Instance?.SendTestSignal($"{key}={value}");
    }

    /// <summary>Waits for the other instance to publish <paramref name="key"/>; <paramref name="result"/> stays empty on timeout.</summary>
    public static IEnumerator Await(string key, float timeoutSeconds, TestValue result)
    {
        var started = Time.realtimeSinceStartup;
        while (!Received.ContainsKey(key))
        {
            if (Time.realtimeSinceStartup - started > timeoutSeconds)
            {
                AutoTest.Log($"TIMEOUT waiting for remote {key}");
                yield break;
            }

            yield return null;
        }

        result.Text = Received[key];
    }

    /// <summary>Both sides publish and wait for the same name; re-sent every 2 s in case the other side was not connected yet.</summary>
    public static IEnumerator Barrier(string name, float timeoutSeconds, TestValue result)
    {
        var key = $"barrier.{name}";
        Publish(key, "1");
        var started = Time.realtimeSinceStartup;
        var nextResend = started + ResendSeconds;
        while (!Received.ContainsKey(key))
        {
            var now = Time.realtimeSinceStartup;
            if (now - started > timeoutSeconds)
            {
                AutoTest.Log($"TIMEOUT at barrier {name}");
                yield break;
            }

            if (now >= nextResend)
            {
                nextResend = now + ResendSeconds;
                MpSession.Instance?.SendTestSignal($"{key}=1");
            }

            yield return null;
        }

        // The other side is reachable now; repeat once in case our first signal predates its connection.
        MpSession.Instance?.SendTestSignal($"{key}=1");
        result.Text = Received[key];
    }
}
