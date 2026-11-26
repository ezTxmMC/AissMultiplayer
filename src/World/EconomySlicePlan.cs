using System;
using System.Collections.Generic;
using System.Linq;

namespace AissMultiplayer.World;

/// <summary>Parts of the economy participant's state that can be set on their own, without its full restore.</summary>
internal enum EconomySlice
{
    /// <summary>Plain values on the controller (wallet, IP, day counters, phase).</summary>
    Scalar,

    /// <summary>Dataset tiers, buckets and packs: reloaded into the dataset inventory only.</summary>
    Datasets,

    /// <summary>Per-coin holdings and allocations (never the running state, which a save does not hold).</summary>
    Coins,
    RackAssignments,
    SelectedCoin,

    /// <summary>Owned floor cells: applied to the office grid only when they really changed (a floor purchase).</summary>
    Grid,

    /// <summary>Derived counters the controller recomputes itself; nothing to apply.</summary>
    Derived,
}

/// <summary>
/// Which economy fields a remote change touches and how each is applied. The game's economy restore
/// (<c>HandleGlobalLoad</c>) also resets the facility temperature, stops every running mining coin and rebuilds
/// the office grid and customer NavMesh, so it runs only at join or load; every field the table knows is applied
/// in its own slice. A field the table does not know falls back to the full restore (and is logged). Pure.
/// </summary>
internal static class EconomySlicePlan
{
    public static readonly Dictionary<string, EconomySlice> Table = new(StringComparer.Ordinal)
    {
        [WorldKeys.Wallet] = EconomySlice.Scalar,
        ["IntelligencePoints"] = EconomySlice.Scalar,
        ["HasPendingDailySettlement"] = EconomySlice.Scalar,
        ["DailyRevenueAccumulated"] = EconomySlice.Scalar,
        ["DailyPowerCostAccumulated"] = EconomySlice.Scalar,
        ["DailyHardwareExpenses"] = EconomySlice.Scalar,
        ["DailyAdvertisingExpenses"] = EconomySlice.Scalar,
        ["DailyRequestRevenue"] = EconomySlice.Scalar,
        ["DailyRetailRevenue"] = EconomySlice.Scalar,
        ["DailyCollectedDataMb"] = EconomySlice.Scalar,
        ["DailyRequestsReceived"] = EconomySlice.Scalar,
        ["DailyManualRequestsCompleted"] = EconomySlice.Scalar,
        ["DailyAutomatedRequestsCompleted"] = EconomySlice.Scalar,
        ["DailyTrainingCompleted"] = EconomySlice.Scalar,
        ["DailyTrainingIpGain"] = EconomySlice.Scalar,
        ["DailyTotalCustomers"] = EconomySlice.Scalar,
        ["DailySatisfiedCustomers"] = EconomySlice.Scalar,
        ["CurrentPhase"] = EconomySlice.Scalar,
        ["BronzeDatasetAmount"] = EconomySlice.Datasets,
        ["SilverDatasetAmount"] = EconomySlice.Datasets,
        ["GoldDatasetAmount"] = EconomySlice.Datasets,
        ["DatasetBuckets"] = EconomySlice.Datasets,
        ["DatasetPacks"] = EconomySlice.Datasets,
        ["MiningCoinStates"] = EconomySlice.Coins,
        ["MiningAssignedRackIds"] = EconomySlice.RackAssignments,
        ["MiningCoinId"] = EconomySlice.SelectedCoin,
        ["GridExpansionCount"] = EconomySlice.Grid,
        ["HasExplicitGridExpansionLayout"] = EconomySlice.Grid,
        ["GridExpansionOwnedCells"] = EconomySlice.Grid,
        ["InstalledGpuCount"] = EconomySlice.Derived,
        ["ActiveRackCount"] = EconomySlice.Derived,
        ["MiningAllocatedComputeUnits"] = EconomySlice.Derived,
    };

    /// <summary>The slices <paramref name="touched"/> needs, or null when one of them has no slice (full restore).</summary>
    public static HashSet<EconomySlice>? Plan(IEnumerable<string> touched, out List<string> unknown)
    {
        var slices = new HashSet<EconomySlice>();
        unknown = new List<string>();
        foreach (var key in touched)
        {
            if (Table.TryGetValue(key, out var slice))
            {
                slices.Add(slice);
            }
            else
            {
                unknown.Add(key);
            }
        }

        return unknown.Count == 0 ? slices : null;
    }

    /// <summary>Every economy field in <see cref="WorldOwners"/> has a slice (checked by the unit tests and at startup).</summary>
    public static List<string> Uncovered(IEnumerable<string> economyKeys) => economyKeys.Where(k => !Table.ContainsKey(k)).ToList();
}
