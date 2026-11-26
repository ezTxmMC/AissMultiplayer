using System;
using System.Collections.Generic;
using AissMultiplayer.World;
using Newtonsoft.Json.Linq;

namespace AissMultiplayer.Merge;

/// <summary>
/// A guest's purchase is one patch: the wallet goes down and stock, boxes or hardware change with it.
/// It is accepted whole or not at all, so nobody pays without getting the goods, gets goods for free,
/// or drives the shared wallet below zero by buying at the same moment as the other player.
/// </summary>
internal static class PurchaseCheck
{
    /// <summary>Wallets are stored rounded to cents; anything below half a cent under zero is overdrawn.</summary>
    public const double WalletFloor = -0.005;

    /// <summary>Why a guest patch must be refused as a whole, or null to merge it normally.</summary>
    public static string? RejectReason(JObject patch, JToken? mergedWallet, ICollection<string> conflictedKeys, ICollection<string>? racedKeys = null)
    {
        var spends = WalletDelta(patch) < 0;
        if (spends && WorldCanon.IsNumber(mergedWallet) && (double)mergedWallet! < WalletFloor)
        {
            return "insufficient funds";
        }

        if (spends && conflictedKeys.Count > 0)
        {
            return $"the purchase conflicted in [{string.Join(",", conflictedKeys)}]";
        }

        // The same stock slot, cell or counter step already bought by another player: as state the two edits
        // agree (1 -> 0 twice), but both would pay. The earlier purchase stands, this one is refused whole.
        if (spends && racedKeys != null && racedKeys.Count > 0)
        {
            return $"another player just made the same purchase [{string.Join(",", racedKeys)}]";
        }

        return conflictedKeys.Contains(WorldKeys.Hardware) ? "the hardware was changed by another player meanwhile" : null;
    }

    /// <summary>Wallet change a patch carries: the additive delta, or the difference of a plain set.</summary>
    public static double WalletDelta(JObject patch)
    {
        if (patch[WorldKeys.Wallet] is not JObject op)
        {
            return 0d;
        }

        if (WorldCanon.IsNumber(op["n"]))
        {
            return (double)op["n"]!;
        }

        return WorldCanon.IsNumber(op["s"]) && WorldCanon.IsNumber(op["b"]) ? (double)op["s"]! - (double)op["b"]! : 0d;
    }

    /// <summary>
    /// The host may spend only what the shared world still has: its scene wallet plus the guests' changes
    /// committed but not yet restored into the scene (negative when a guest just bought something).
    /// </summary>
    public static bool CanSpend(double amount, double sceneWallet, double pendingRemote)
    {
        var rounded = Math.Round(amount * 100.0) / 100.0;
        return rounded <= sceneWallet + pendingRemote + 1e-9;
    }
}
