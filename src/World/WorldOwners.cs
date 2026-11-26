using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace AissMultiplayer.World;

/// <summary>
/// Which save participant restores each top-level field, taken from the participants' Capture
/// methods in the game source. An empty owner list marks fields that only live in the save
/// object (systems read them from there). Ids ending in <c>*</c> match per-entity participants.
/// </summary>
internal static class WorldOwners
{
    private static readonly (string Participant, string[] Keys)[] Table =
    {
        (WorldKeys.HardwareParticipant, new[] { WorldKeys.Hardware }),
        (WorldKeys.EconomyParticipant, new[]
        {
            WorldKeys.Wallet, "BronzeDatasetAmount", "SilverDatasetAmount", "GoldDatasetAmount", "DatasetBuckets", "DatasetPacks",
            "IntelligencePoints", "DailyRevenueAccumulated", "DailyPowerCostAccumulated", "DailyHardwareExpenses",
            "DailyAdvertisingExpenses", "DailyTotalCustomers", "DailySatisfiedCustomers", "DailyRequestRevenue", "DailyRetailRevenue",
            "DailyCollectedDataMb", "DailyRequestsReceived", "DailyManualRequestsCompleted", "DailyAutomatedRequestsCompleted",
            "DailyTrainingCompleted", "DailyTrainingIpGain", "HasPendingDailySettlement", "CurrentPhase", "GridExpansionCount",
            "HasExplicitGridExpansionLayout", "GridExpansionOwnedCells", "InstalledGpuCount", "ActiveRackCount",
            "MiningAssignedRackIds", "MiningAllocatedComputeUnits", "MiningCoinId", "MiningCoinStates",
        }),
        ("core.facility-progression", new[] { "FacilityLevel", "FacilityCurrentXp" }),
        ("core.company-profile", new[] { "CompanyName", "StorefrontSignDesign" }),
        ("core.storefront-sign-permits", new[] { "StorefrontSignEditPermits" }),
        ("economy.services", new[] { "Services", "BillboardAdvertisements" }),
        ("communications.mail", new[] { "Mails" }),
        ("compute.jobs", new[]
        {
            "ComputeJobs", "SettledComputeJobIds", "ExcludedIntakeTypes", "PausedIntakeTypes", "PreferredBatchSizeVis",
            "PreferredBatchSizeAud", "PreferredBatchSizeLlm", "PreferredBatchSizeImg", "PreferredBatchSizeRl",
            "PreferredBatchSizeEdge", "PreferredBatchSizeAgi",
        }),
        ("system.activity-log", new[] { "ActivityLogs" }),
        ("commerce.customer-reviews", new[] { "CustomerReviews", "PendingCustomerReviews" }),
        ("commerce.oem-retail", new[] { "OemRetail" }),
        ("commerce.megabyte-hardware-store", new[] { "MegabyteHardwareStore" }),
        ("ai.model-vault", new[] { "ModelRecords", "LastModelRunId" }),
        ("world.customer-demand", new[] { "CustomerDemand" }),
        ("world.office-partitions", new[] { "OfficePartitions" }),
        ("world.office-interior-finishes", new[] { "OfficeInteriorFinishes" }),
        ("world.industrial-approach-map-reveal", new[] { "IndustrialApproachMapRevealed" }),
        ("network.facility-connectivity", new[] { "FacilityNetwork" }),
        ("reception.drive-bags.maincity", new[] { "PendingReceptionDriveBags" }),
        ("reception.drive-intake.maincity", new[] { "InstalledReceptionDriveDockCount" }),
        ("minigame.reward-deliveries", new[] { "MinigameRewardDeliveries" }),
        ("minigame.wallpaper-downloads", new[] { "MinigameDigitalRewards" }),
        ("minigame.apple.*", new[] { "AppleGame" }),
        ("minigame.merge-2048.*", new[] { "Merge2048" }),
        ("minigame.minesweeper.*", new[] { "Minesweeper" }),
        ("computer.dreamos.service", new[] { "ServiceOnline" }),
        ("computer.modern-os.*", new[] { "ServiceOnline" }),
        (WorldKeys.InventoryParticipant, new[] { WorldKeys.Inventory }),
        ("music.library", new[] { "MusicLibrary" }),
        (string.Empty, new[]
        {
            "AiLab", "UnlockedUpgrades", "UnlockedResearchIds", "ResearchCompletedToday", "ActiveResearchId", "ResearchProgress",
            "UsbHubPowerStates", "ReceptionOrderNumberDay", "ReceptionLastDailyOrderNumber",
        }),
    };

    private static readonly Dictionary<string, List<string>> ByKey = BuildByKey();

    /// <summary>Fields no participant writes; systems update them in the live save object directly.</summary>
    public static readonly string[] DataOnlyKeys = ByKey.Where(kv => kv.Value.Count == 0).Select(kv => kv.Key).ToArray();

    /// <summary>Participants whose state the host simulation advances over time; the periodic commit captures only these.</summary>
    public static readonly string[] SimulationParticipants =
    {
        WorldKeys.EconomyParticipant, "core.facility-progression", "world.customer-demand", "compute.jobs", "economy.services",
        "communications.mail", "system.activity-log", "commerce.customer-reviews",
    };

    public static bool IsKnown(string key) => ByKey.ContainsKey(key);

    /// <summary>Owner patterns for <paramref name="key"/>; empty for data-only fields, null when the table does not know it.</summary>
    public static IReadOnlyList<string>? PatternsFor(string key) => ByKey.TryGetValue(key, out var owners) ? owners : null;

    /// <summary>Live participant ids that restore <paramref name="keys"/>. Keys missing from the table land in <paramref name="unknown"/>.</summary>
    public static HashSet<string> Resolve(IEnumerable<string> keys, IReadOnlyCollection<string> liveIds, List<string> unknown)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            if (!ByKey.TryGetValue(key, out var patterns))
            {
                unknown.Add(key);
                continue;
            }

            foreach (var pattern in patterns)
            {
                result.UnionWith(liveIds.Where(id => Matches(id, pattern)));
            }
        }

        return result;
    }

    /// <summary>Top-level fields written by the given participants.</summary>
    public static HashSet<string> KeysOf(IEnumerable<string> participantIds)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in participantIds)
        {
            foreach (var (participant, keys) in Table)
            {
                if (participant.Length > 0 && Matches(id, participant))
                {
                    result.UnionWith(keys);
                }
            }
        }

        return result;
    }

    /// <summary>
    /// <paramref name="values"/> plus every other field the given participants own, taken from
    /// <paramref name="current"/>: a participant restores all its fields, so the save object must hold
    /// the current value of the ones that did not change.
    /// </summary>
    public static JObject WithOwnedFields(JObject values, IEnumerable<string> participantIds, Func<string, JToken?> current)
    {
        var written = (JObject)values.DeepClone();
        foreach (var key in KeysOf(participantIds).Where(k => written[k] == null))
        {
            var value = current(key);
            if (value != null)
            {
                written[key] = value.DeepClone();
            }
        }

        return written;
    }

    public static bool Matches(string id, string pattern) =>
        pattern.EndsWith("*", StringComparison.Ordinal)
            ? id.StartsWith(pattern.Substring(0, pattern.Length - 1), StringComparison.Ordinal)
            : string.Equals(id, pattern, StringComparison.Ordinal);

    private static Dictionary<string, List<string>> BuildByKey()
    {
        var byKey = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (participant, keys) in Table)
        {
            foreach (var key in keys)
            {
                if (!byKey.TryGetValue(key, out var owners))
                {
                    owners = new List<string>();
                    byKey[key] = owners;
                }

                if (participant.Length > 0)
                {
                    owners.Add(participant);
                }
            }
        }

        return byKey;
    }
}
