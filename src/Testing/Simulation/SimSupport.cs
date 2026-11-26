using System;
using System.Collections;
using System.Globalization;
using AissMultiplayer.Session;
using AissMultiplayer.World;
using AIStartupSimulator.DataCenter.Interaction;
using AIStartupSimulator.DataCenter.Runtime.World;
using AIStartupSimulator.DataCenter.World;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace AissMultiplayer.Testing.Simulation;

/// <summary>
/// Running-simulation helpers: open the shop (which starts the host's clock), set the clock speed, and
/// compare money and day counters between host and guest pinned to one world version, so host income
/// between the two observations is never mistaken for a difference.
/// </summary>
internal static class SimSupport
{
    private const int Attempts = 5;
    private const double MoneyTolerance = 0.01;
    private static readonly string[] Fields = { WorldKeys.Wallet, "DailyRevenueAccumulated", "DailyHardwareExpenses", "DailyPowerCostAccumulated", "HasPendingDailySettlement" };

    public static bool EnsureShopOpen()
    {
        if (OperatingSystemRuntime.IsServiceOnline)
        {
            return true;
        }

        var opened = ShopBusinessControl.TryToggle();
        AutoTest.Log($"shop open requested: {opened} online={OperatingSystemRuntime.IsServiceOnline} clockPaused={GameTimeManager.Instance?.IsClockPaused}");
        return opened;
    }

    public static void SetSpeed(float gameSecondsPerSecond)
    {
        if (GameTimeManager.Instance != null)
        {
            GameTimeManager.Instance.TimeScale = gameSecondsPerSecond;
        }
    }

    /// <summary>Host: publishes the shared document's money and day counters with the version they belong to, until the guest agrees.</summary>
    public static IEnumerator PublishState(TestRun run, string scenario, string key)
    {
        for (var attempt = 1; attempt <= Attempts; attempt++)
        {
            var host = MpSession.Instance!.Host!;
            host.CommitSimulationNow();
            TestLink.Publish($"{key}.state.{attempt}", $"{host.Version}|{Describe(host.World)}");
            var verdict = new TestValue();
            yield return TestLink.Await($"{key}.verdict.{attempt}", TestRun.StepTimeout, verdict);
            if (verdict.Text == null)
            {
                run.Check(scenario, $"{key} guest compared the money state", false, $"no verdict for attempt {attempt}");
                yield break;
            }

            if (verdict.Text == "match")
            {
                yield break;
            }

            yield return new WaitForSecondsRealtime(2f);
        }
    }

    /// <summary>Guest: waits for the published version and checks its mirror and its scene show exactly the host's values.</summary>
    public static IEnumerator CompareState(TestRun run, string scenario, string key)
    {
        for (var attempt = 1; attempt <= Attempts; attempt++)
        {
            var published = new TestValue();
            yield return TestLink.Await($"{key}.state.{attempt}", TestRun.StepTimeout, published);
            var split = (published.Text ?? "-1|").IndexOf('|');
            var version = long.TryParse((published.Text ?? "-1").Substring(0, Math.Max(0, split)), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : -1;
            var hostState = split >= 0 ? published.Text!.Substring(split + 1) : string.Empty;
            var client = MpSession.Instance!.Client;
            yield return TestRun.WaitUntil(() => client != null && client.Version >= version && TestProbe.Quiet(), 15f, $"{key} guest at v{version}", new TestValue());
            var mirror = client != null ? Describe(client.SyncedDocument) : "-";
            var sceneWallet = TestProbe.Wallet();
            var exact = client != null && client.Version == version && mirror == hostState && Math.Abs(sceneWallet - ParseWallet(hostState)) < MoneyTolerance;
            TestLink.Publish($"{key}.verdict.{attempt}", exact ? "match" : "mismatch");
            if (exact || attempt == Attempts)
            {
                run.Check(scenario, $"{key} money and day counters exact at the same version", exact,
                    $"host=v{version}:{hostState} guest=v{client?.Version}:{mirror} guestSceneWallet={sceneWallet:0.00} attempt={attempt}");
                yield break;
            }
        }
    }

    /// <summary>Money and day counters of a document, rounded to cents.</summary>
    public static string Describe(JObject doc)
    {
        var parts = new string[Fields.Length];
        for (var i = 0; i < Fields.Length; i++)
        {
            var value = doc[Fields[i]];
            parts[i] = WorldCanon.IsNumber(value) ? ((double)value!).ToString("0.00", CultureInfo.InvariantCulture) : value?.ToString() ?? "-";
        }

        return string.Join("|", parts);
    }

    public static double Field(JObject doc, string name) => WorldCanon.IsNumber(doc[name]) ? (double)doc[name]! : double.NaN;

    private static double ParseWallet(string state) => TestProbe.ParseNum(state.Split('|')[0]);
}
