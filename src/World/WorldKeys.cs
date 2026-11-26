using System;
using System.Collections.Generic;

namespace AissMultiplayer.World;

/// <summary>
/// Top-level save fields and how multiplayer treats them. Paths use <c>Key.Field</c> for object
/// members and <c>List[]</c> for "any element"; <c>*</c> matches within one segment. A pattern also
/// covers everything below the path it names.
/// </summary>
internal static class WorldKeys
{
    public const string Hardware = "HardwareLayout";
    public const string Inventory = "PlayerInventory";
    public const string Wallet = "WalletBalance";
    public const string HardwareParticipant = "core.hardware-layout";
    public const string PlayerWorldParticipant = "core.player-world";
    public const string InventoryParticipant = "core.player-inventory";
    public const string EconomyParticipant = "core.economy-progression";

    /// <summary>Per-player or bookkeeping fields: never merged between players.</summary>
    public static readonly HashSet<string> Local = new(StringComparer.Ordinal)
    {
        "Version", "SaveDate", "SlotName", "DisplaySummary", "PlayTime",
        "HasPlayerTransform", "PlayerPosition", "PlayerRotation", "CurrentDay", "CurrentHour", Inventory,
        "MusicLibrary",
    };

    /// <summary>Participants that only hold per-player state and are never restored from shared data.</summary>
    public static readonly HashSet<string> LocalParticipants = new(StringComparer.Ordinal)
    {
        PlayerWorldParticipant, InventoryParticipant, "music.library",
    };

    /// <summary>Derived or per-player UI values: excluded from diffs, equality and hashes; restores keep the local value.</summary>
    public static readonly string[] IgnoredPaths =
    {
        "HardwareLayout.CaptureIsAuthoritative",
        "HardwareLayout.ShippingBoxes[].SelectedGpuStockIndex",
        "InstalledGpuCount",
        "ActiveRackCount",
        "MiningAllocatedComputeUnits",
        "Services[].lastUpdateTicks",
        "Services[].assignedModelId",
        "Services[].assignedModelName",
        "AiLab.WizardStep",
        "MiningCoinId",
        "ComputeJobs[].SelectedVisionFile",
    };

    /// <summary>Advanced only by the host's simulation. Guests accept these but never send them back.</summary>
    public static readonly string[] HostOnlyPaths =
    {
        "CustomerDemand",
        "AiLab",
        "Daily*",
        "HasPendingDailySettlement",
        "MiningCoinStates[].HeldAmount",
        "ComputeJobs[].CompletedTasks",
        "ComputeJobs[].AiTps",
        "ComputeJobs[].AllocatedCu",
        "ComputeJobs[].IsConnected",
        "ComputeJobs[].LifecycleState",
        "ComputeJobs[].SataDrive*",
        "ComputeJobs[].IsReadingFromSataDrive",
        "ComputeJobs[].IsWritingToSataDrive",
        "ComputeJobs[].VisionAi*",
        "ComputeJobs[].VisionMaskBase64",
        "ComputeJobs[].VisionFiles",
        "Services[].stability",
        "Services[].qualityScore",
        "Services[].performanceScore",
        "Services[].hype",
        "Services[].staleness",
        "Services[].requiredCu",
        "Services[].allocatedCu",
        "Services[].requiredVramGb",
        "Services[].allocatedVramGb",
        "Services[].dailyAdRevenue",
        "Services[].freeConversionRemainder",
        "Services[].serviceQualityFactor",
        "Services[].hourlySubscribers",
        "Services[].status",
        "Services[].hourlyRevenue",
        "Services[].plans[].activeUsers",
        "Services[].plans[].dailyRevenue",
        "Services[].plans[].subscribers",
        "Services[].plans[].subscriberChangeRemainder",
        "Services[].plans[].acquisitionRemainder",
        "Services[].plans[].departureRemainder",
        "Services[].plans[].downgradeRemainder",
        "Services[].plans[].pending*",
        "Services[].plans[].customerHistory",
        "BillboardAdvertisements",
        "MiningCoinStates[].AverageAcquisitionPrice",
        "MegabyteHardwareStore.StockDay",
        "MegabyteHardwareStore.DaysWithoutSpecial",
        "OemRetail.OpportunityScheduledDay",
        "OemRetail.OpportunityMailSent",
        "MinigameRewardDeliveries.Trophies[].ScheduledDay",
        "MinigameRewardDeliveries.Trophies[].Delivered",
        "MinigameRewardDeliveries.Hardware[].ScheduledDay",
        "MinigameRewardDeliveries.Hardware[].Delivered",
        "MinigameDigitalRewards.ActiveWallpaperDownloads[].Progress",
        "ReceptionOrderNumberDay",
        "ReceptionLastDailyOrderNumber",
        "CustomerReviews",
        "PendingCustomerReviews",
        "ResearchProgress",
    };

    /// <summary>
    /// Host-only counters a guest's own actions also advance (a guest purchase adds to the day's hardware
    /// expenses). A guest sends its change as an additive delta, never the absolute value.
    /// </summary>
    public static readonly string[] GuestDeltaPaths =
    {
        "Daily*",
    };

    /// <summary>
    /// State a guest changes only through commands the host runs (see Commands.CommandRouter).
    /// A guest never sends it: its own scene can change it as a side effect (the open sign is forced off
    /// while a guest loads the world), which must not reach the host.
    /// </summary>
    public static readonly string[] CommandOnlyPaths =
    {
        "ServiceOnline",

        // Jobs and their contracts: accept/reject, manual work, model assignment, archive, uploads and the
        // intake policy all run on the host (Commands.JobCommands). A guest's ComputeJobs edit would make the
        // host restore compute.jobs, which reloads every running job.
        "ComputeJobs",
        "SettledComputeJobIds",
        "PausedIntakeTypes",
        "ExcludedIntakeTypes",
        "PreferredBatchSize*",
        "Mails[].contractAccepted",
        "Mails[].contractRejected",
        "Mails[].contractCompleted",

        // Purchases with stock or a counter: the host charges once and checks the stock (Commands.StoreCommands).
        "MegabyteHardwareStore.Stock[].Quantity",
        "MegabyteHardwareStore.Stock[].AwaitingPickup",
        "UnlockedResearchIds",
        "ResearchCompletedToday",
        "GridExpansionCount",
        "GridExpansionOwnedCells",
        "HasExplicitGridExpansionLayout",
        "StorefrontSignEditPermits",
        "InstalledReceptionDriveDockCount",
        "OemRetail.PartnershipAccepted",
        "OemRetail.PartnershipDeclined",
        "OemRetail.NextSkuSerial",
        "OemRetail.Skus",
        "OemRetail.Orders",
        "OemRetail.TotalUnitsSold",
        "OemRetail.GrossRetailRevenue",
        "OemRetail.ManufacturerRoyaltiesPaid",
        "OfficeInteriorFinishes.Applied",

        // Minigame reward claims: the host schedules the delivery (Commands.MinigameCommands).
        "MinigameRewardDeliveries.Trophies[].Claimed",
        "MinigameRewardDeliveries.Trophies[].Unlocked",
        "MinigameRewardDeliveries.Hardware[].Claimed",
        "MinigameRewardDeliveries.Hardware[].Unlocked",
        "AppleGame.ClaimedRewardMask",
        "Merge2048.ClaimedRewardMask",
        "Minesweeper.ClaimedRewardMask",

        // Mining settings: the host runs the same controller call (Commands.MiningCommands); merged as state, a guest's
        // allocation made the host run the whole economy restore (which also stopped every running coin).
        "MiningCoinStates[].AllocatedComputeUnits",
        "MiningAssignedRackIds",
    };

    /// <summary>
    /// Participants of physical objects (hardware, reward items, finish packages) whose capture scans the scene
    /// (10 ms for the reward items on a populated facility): they ride on hardware flushes (the carry and drop
    /// hooks flag those) or are flagged by their own change hooks, instead of every small edit and the idle sweep.
    /// </summary>
    public static readonly HashSet<string> PhysicalParticipants = new(StringComparer.Ordinal)
    {
        HardwareParticipant, "minigame.reward-deliveries", "world.office-interior-finishes",
    };

    /// <summary>Restored only while the player's hands are free: the restore may move or take what they hold.</summary>
    public static readonly string[] HandsParticipants = { "reception.drive-bags.maincity" };

    /// <summary>Quantities where concurrent changes add up (two purchases both subtract). Every other number is last-writer state.</summary>
    public static readonly string[] AccumulatorPaths =
    {
        Wallet,
        "IntelligencePoints",
        "Daily*",
        "FacilityCurrentXp",
        "BronzeDatasetAmount",
        "SilverDatasetAmount",
        "GoldDatasetAmount",
        "DatasetBuckets[].Amount",
        "DatasetPacks[].AmountMb",

        // The game merges every addition into an existing pack (AmountMb += , BatchCount += ): both sides adding to the
        // same pack must both count, or the batch count conflicts and the whole pack list keeps the host's values.
        "DatasetPacks[].BatchCount",
        "MiningCoinStates[].HeldAmount",

        // Minigame statistics: two players' rounds both count.
        "AppleGame.PlayCount",
        "AppleGame.DatasetSamples",
        "Merge2048.PlayCount",
        "Merge2048.DatasetSizeMb",
        "Minesweeper.PlayCount",
        "Minesweeper.AiClearCount",
        "Minesweeper.DatasetSizeMb",
    };

    /// <summary>
    /// Records that only ever grow (high scores, model versions): concurrent changes keep the larger value, so a
    /// lower score captured on one machine never overwrites a higher one set on the other.
    /// </summary>
    public static readonly string[] MaxPaths =
    {
        "AppleGame.HighScore",
        "AppleGame.AiLevel",
        "Merge2048.ManualHighScore",
        "Merge2048.AiHighScore",
        "Merge2048.AiHighestTile",
        "Merge2048.ModelVersion",
        "Minesweeper.ManualHighScore",
        "Minesweeper.AiHighScore",
        "Minesweeper.ModelVersion",
    };

    /// <summary>
    /// Arrays whose order carries meaning; other string arrays compare and merge as sets. Object lists named here
    /// (store slots: the game restores stock by slot index) diff and merge per index instead of as multisets.
    /// </summary>
    public static readonly string[] PositionalArrayPaths =
    {
        "AiLab.ParameterNames",
        "MegabyteHardwareStore.Stock",
    };

    /// <summary>Instance id field per keyed list. Lists not named here fall back to a detected *Id field or multiset merging.</summary>
    public static readonly Dictionary<string, string> ListKeys = new(StringComparer.Ordinal)
    {
        ["HardwareLayout.Racks"] = "RackId",
        ["HardwareLayout.Racks[].InstalledGpus"] = "StartSlotIndex",
        ["HardwareLayout.Racks[].InstalledUnits"] = "ModuleId",
        ["HardwareLayout.Shelves[].InstalledGpus"] = "StartSlotIndex",
        ["HardwareLayout.LooseRackUnits[].InstalledGpus"] = "StartSlotIndex",
        ["HardwareLayout.Shelves"] = "ShelfId",
        ["HardwareLayout.LooseRackUnits"] = "UnitId",
        ["HardwareLayout.Carriers"] = "PersistentId",
        ["Services"] = "serviceId",
        ["Services[].plans"] = "planType",
        ["Services[].featureSlots"] = "slotIndex",
        ["Services[].plans[].features"] = "slotIndex",
        ["BillboardAdvertisements"] = "CampaignId",
        ["Mails"] = "id",
        ["ActivityLogs"] = "Id",
        ["ComputeJobs"] = "Id",
        ["CustomerReviews"] = "ReviewId",
        ["PendingCustomerReviews"] = "UsbId",
        ["ResearchProgress"] = "ResearchId",
        ["DatasetPacks"] = DatasetPackIdentity,
        // One bucket per domain and tier (no id field): keyed so DatasetBuckets[].Amount merges as an accumulator.
        ["DatasetBuckets"] = "Domain+Tier",
        ["ModelRecords"] = "RunId",
        ["MiningCoinStates"] = "CoinId",
        ["MinigameRewardDeliveries.Trophies"] = "GameId",
        ["MinigameRewardDeliveries.Hardware"] = "GameId",
        ["MinigameDigitalRewards.ActiveWallpaperDownloads"] = "WallpaperId",
    };

    /// <summary>Key of <c>DatasetPacks</c>: the game's merge identity, not the random pack id (see JsonPatch.IdOf).</summary>
    public const string DatasetPackIdentity = "@datasetPack";

    /// <summary>
    /// Keyed lists whose elements two players may create at once and the game merges into one: the second addition
    /// adds its accumulator fields to the first instead of conflicting.
    /// </summary>
    public static readonly HashSet<string> AccumulatingLists = new(StringComparer.Ordinal) { "DatasetPacks", "DatasetBuckets" };

    /// <summary>
    /// Unkeyed lists of loose physical items. A guest moving an item the host also moved (the game
    /// re-lines-up waiting boxes on every delivery, including one a guest is carrying) wins like the
    /// host's own edits. Contents never do: taking a GPU out of a case the other player also took
    /// from merges as two removals (<see cref="Merge.ItemMerge"/>), and a removal the target no longer
    /// holds is a conflict, so nothing is duplicated.
    /// </summary>
    public static readonly HashSet<string> LastWriterWinsLists = new(StringComparer.Ordinal)
    {
        "HardwareLayout.ShippingBoxes",
    };

    /// <summary>Last path segments holding a Vector3 position; segments ending in "Rotation" hold a Quaternion.</summary>
    public static readonly HashSet<string> PositionFields = new(StringComparer.Ordinal)
    {
        "Position", "WorldPosition", "SceneAuthoredPosition", "PlayerPosition",
    };

    public static bool IsShared(string key) => !Local.Contains(key);
}
