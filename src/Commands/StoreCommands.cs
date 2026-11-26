using System;
using System.Collections.Generic;
using System.Linq;
using AissMultiplayer.Session;
using AIStartupSimulator.DataCenter.Commerce;
using AIStartupSimulator.DataCenter.Interaction;
using AIStartupSimulator.DataCenter.Research;
using AIStartupSimulator.DataCenter.Runtime.Computer;
using AIStartupSimulator.DataCenter.Runtime.Systems;
using AIStartupSimulator.DataCenter.Runtime.World;
using AIStartupSimulator.DataCenter.Shop;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace AissMultiplayer.Commands;

/// <summary>
/// Purchases of things that exist once (a store slot, a research node, a floor cell, an OEM order number,
/// a sign permit, a finish package, the extra reception dock) run on the host. Merged as state, two players
/// buying the same thing at once both paid while the item existed once (1 -> 0 merges cleanly twice). The
/// host checks its own stock and wallet and charges once; the guest's scene is not changed by the click,
/// the purchase arrives as a world update and a refusal as a message.
/// </summary>
[HarmonyPatch]
internal static class StoreCommands
{
    public const string SignPermitProduct = "service_storefront_sign_change";
    public const string DockProduct = "reception_four_bay_dock";
    private const float MaxCoordinate = 4096f;

    private static readonly string[] MoneyKeys = { "WalletBalance", "DailyHardwareExpenses", "FacilityCurrentXp", "FacilityLevel", "ActivityLogs" };
    private static readonly string[] MegabyteKeys = MoneyKeys.Concat(new[] { "MegabyteHardwareStore" }).ToArray();
    private static readonly string[] OemKeys = MoneyKeys.Concat(new[] { "OemRetail", "Mails" }).ToArray();
    private static readonly string[] ResearchKeys = MoneyKeys.Concat(new[] { "UnlockedResearchIds", "ResearchCompletedToday", "ResearchProgress", "Services", "IntelligencePoints" }).ToArray();
    private static readonly string[] GridKeys = MoneyKeys.Concat(new[] { "GridExpansionCount", "GridExpansionOwnedCells", "HasExplicitGridExpansionLayout" }).ToArray();
    private static readonly string[] CheckoutKeys = MoneyKeys.Concat(new[] { "HardwareLayout", "StorefrontSignEditPermits", "InstalledReceptionDriveDockCount" }).ToArray();
    private static readonly string[] PermitKeys = { "StorefrontSignEditPermits" };
    private static readonly string[] FinishKeys = { "OfficeInteriorFinishes" };

    /// <summary>Guest: sign permits the host already consumed for this player while its customizer was closed.</summary>
    private static int _grantedPermits;

    public static int CollectedBoxes { get; private set; }

    private static readonly string[] MegabyteDeps = { "MegabyteHardwareStore", "WalletBalance" };
    private static readonly string[] CollectDeps = { "MegabyteHardwareStore", "~HardwareLayout" };
    private static readonly string[] SignConfirmKeys = { "StorefrontSignDesign", "CompanyName" };

    /// <summary>The host never spawns a collected box further than this from the collecting player.</summary>
    private const float CollectReachMeters = 3f;

    /// <summary>Guest: how long it waits for the host's collected box to arrive before it only shows a notice.</summary>
    private const float ExpectBoxSeconds = 8f;
    private const float ExpectMatchMeters = 1.5f;

    /// <summary>Guest: a box the host spawned for this player's collect, picked up when it arrives here.</summary>
    private static (string ProductId, Vector3 Position, float Deadline, PlayerBoxCarryState? Carry)? _expectedBox;
    private static float _nextExpectCheck;

    /// <summary>Guest: whether the open sign editor applied an edit with the permit the host consumed for it.</summary>
    private static bool _signEdited;
    private static readonly string[] CheckoutDeps = { "WalletBalance", "StorefrontSignEditPermits", "InstalledReceptionDriveDockCount", "UnlockedResearchIds", "FacilityLevel" };
    private static readonly string[] PartnershipDeps = { "OemRetail", "WalletBalance", "Mails" };
    private static readonly string[] OemOrderDeps = { "OemRetail", "WalletBalance", "ModelRecords" };
    private static readonly string[] ResearchDeps = { "UnlockedResearchIds", "WalletBalance", "ModelRecords", "ResearchProgress", "IntelligencePoints" };
    private static readonly string[] GridDeps = { "GridExpansionCount", "GridExpansionOwnedCells", "WalletBalance", "FacilityLevel" };
    private static readonly string[] OemFlush = { "OemRetail" };

    public static IEnumerable<CommandSpec> Specs()
    {
        yield return new CommandSpec("megabyte.buy", MegabyteBuy, MegabyteDeps, spends: true);
        yield return new CommandSpec("megabyte.collect", MegabyteCollect, CollectDeps);
        yield return new CommandSpec("novamart.checkout", Checkout, CheckoutDeps, spends: true);
        yield return new CommandSpec("oem.partnership", Partnership, PartnershipDeps, spends: true);
        yield return new CommandSpec("oem.order", OemOrder, OemOrderDeps, spends: true);
        yield return new CommandSpec("research.buy", ResearchBuy, ResearchDeps, spends: true);
        yield return new CommandSpec("research.project", ResearchProject, ResearchDeps);
        yield return new CommandSpec("office.expand", OfficeExpand, GridDeps, spends: true);
        yield return new CommandSpec("sign.permit", ConsumePermit, PermitKeys);
        yield return new CommandSpec("sign.release", _ => new CommandOutcome(true, "sign permit given back") { ReleaseVerb = "sign.permit" }, PermitKeys);
        yield return new CommandSpec("finish.apply", ApplyFinish, FinishKeys);
    }

    // --- host handlers ------------------------------------------------------------------------------

    private static CommandOutcome MegabyteBuy(JObject args)
    {
        var store = MegabyteHardwareStoreService.ResolveOrCreate();
        var slot = CommandArgs.Integer(args, "slot", 0, 256);
        var product = CommandArgs.Text(args, "productId");
        var stock = store.GetStockAt(slot);
        if (stock == null || !string.Equals(stock.ProductId, product, StringComparison.OrdinalIgnoreCase))
        {
            return CommandOutcome.Fail("the store's shelf changed; that item is no longer there");
        }

        if (!store.TryPurchaseSlot(slot, out var message))
        {
            return CommandOutcome.Fail(message);
        }

        // Its box is collected soon and spawned here on the host: load the prefabs in the background now.
        Hardware.BoxPrefetch.Warm(product);
        return new CommandOutcome(true, message, MegabyteKeys);
    }

    /// <summary>
    /// The paid item leaves the shelf once, for the first player who asks, and the host spawns its box next to that
    /// player: the box exists in the shared world before the guest is answered, so a guest that leaves, crashes or
    /// disconnects in between cannot lose it. The box goes out as a patch built from the box alone (no layout capture).
    /// </summary>
    private static CommandOutcome MegabyteCollect(JObject args)
    {
        var store = MegabyteHardwareStoreService.ResolveOrCreate();
        var slot = CommandArgs.Integer(args, "slot", 0, 256);
        var stock = store.GetStockAt(slot);
        var product = store.GetPurchasedProductAt(slot);
        if (stock == null || product == null || !stock.AwaitingPickup || !string.Equals(stock.ProductId, CommandArgs.Text(args, "productId"), StringComparison.OrdinalIgnoreCase))
        {
            return CommandOutcome.Fail("that item was already collected");
        }

        var (position, rotation) = CollectPose(args);
        stock.AwaitingPickup = false;
        ShippingBoxController? box = null;
        bool created;
        using (World.GameWorld.RestoringScope())
        using (Hardware.PackedVisuals.Defer())
        {
            created = DeliveryService.ResolveOrCreate().TryCreatePurchaseBox(product, position, rotation, out box) && box != null;
        }

        if (!created || box == null || !box.TryCaptureSaveData(out var data) || data == null)
        {
            stock.AwaitingPickup = true;
            if (box != null)
            {
                UnityEngine.Object.Destroy(box.gameObject);
            }

            return CommandOutcome.Fail("the host could not spawn the box; the item stays at the store");
        }

        var entry = JObject.Parse(JsonUtility.ToJson(data));
        Hardware.BoxRestore.Pin(box, entry);
        // Spawned at the guest's hand height: it falls to rest here as it does on the guest, and the host's follow-up
        // capture commits the resting pose (a sleeping box would stay in mid-air on the host only).
        if (box.TryGetComponent<Rigidbody>(out var body) && !body.isKinematic)
        {
            body.WakeUp();
        }

        CollectedBoxes++;
        Events.Raise(store, nameof(MegabyteHardwareStoreService.Changed));
        SaveManager.Instance?.RequestAutosave();
        return new CommandOutcome(true, "item delivered next to you", "MegabyteHardwareStore") { Patch = BoxAddition(entry) };
    }

    /// <summary>Where the guest asked for the box, unless that is out of the player's reach on the host (then at the player).</summary>
    private static (Vector3 Position, Quaternion Rotation) CollectPose(JObject args)
    {
        var asked = new Vector3(CommandArgs.Number(args, "x", -MaxCoordinate, MaxCoordinate), CommandArgs.Number(args, "y", -MaxCoordinate, MaxCoordinate), CommandArgs.Number(args, "z", -MaxCoordinate, MaxCoordinate));
        var rotation = new Quaternion(CommandArgs.Number(args, "qx", -1f, 1f), CommandArgs.Number(args, "qy", -1f, 1f), CommandArgs.Number(args, "qz", -1f, 1f), CommandArgs.Number(args, "qw", -1f, 1f));
        rotation = rotation.x * rotation.x + rotation.y * rotation.y + rotation.z * rotation.z + rotation.w * rotation.w < 1e-4f ? Quaternion.identity : rotation.normalized;
        var player = CommandRouter.PlayerPosition(CommandRouter.CurrentPlayerId);
        if (player != null && Vector3.Distance(asked, player.Value) > CollectReachMeters)
        {
            asked = player.Value + Vector3.up * 0.5f;
        }

        return (asked, rotation);
    }

    /// <summary>The hardware patch adding one box: a diff of the box list alone against what the host's replica shows.</summary>
    private static JObject? BoxAddition(JObject entry)
    {
        var layout = MpSession.Instance?.Replica.Shown?[World.WorldKeys.Hardware] as JObject;
        if (layout == null)
        {
            return null;
        }

        var before = layout["ShippingBoxes"] as JArray ?? new JArray();
        var after = (JArray)before.DeepClone();
        after.Add(entry);
        var sub = World.JsonPatch.Diff(before, after, World.WorldKeys.Hardware + ".ShippingBoxes", World.WorldRules.Host);
        return sub == null ? null : new JObject { [World.WorldKeys.Hardware] = new JObject { ["o"] = new JObject { ["ShippingBoxes"] = sub } } };
    }

    /// <summary>A guest's NovaMart order holding a sign permit or the reception dock: those are counters, so the host checks out the whole cart.</summary>
    private static CommandOutcome Checkout(JObject args)
    {
        if (args["products"] is not JArray ids || ids.Count == 0 || ids.Count > 64)
        {
            return CommandOutcome.Fail("empty or oversized cart");
        }

        var session = new NovaMartStoreSession(null);
        foreach (var id in ids)
        {
            var product = session.FindProduct(id.Type == JTokenType.String ? (string)id! : string.Empty);
            if (product == null)
            {
                return CommandOutcome.Fail($"unknown product {id}");
            }

            session.cart.Add(product);
        }

        var result = session.Checkout();
        return result.Succeeded ? new CommandOutcome(true, result.Message, CheckoutKeys) : CommandOutcome.Fail(result.Message);
    }

    private static CommandOutcome Partnership(JObject args)
    {
        var service = OemRetailService.Instance ?? throw new InvalidOperationException("the host has no OEM service");
        var ok = CommandArgs.Flag(args, "accept") ? service.TryAcceptPartnership(out var message) : service.TryDeclinePartnership(out message);
        return ok ? new CommandOutcome(true, message, OemKeys) : CommandOutcome.Fail(message);
    }

    private static CommandOutcome OemOrder(JObject args)
    {
        var service = OemRetailService.Instance ?? throw new InvalidOperationException("the host has no OEM service");
        var chassis = CommandArgs.Enum<OemChassisKind>(args, "chassis");
        return service.TryPlaceProductionOrder(chassis, out var message) ? new CommandOutcome(true, string.IsNullOrEmpty(message) ? "production order placed" : message, OemKeys) : CommandOutcome.Fail(message);
    }

    private static CommandOutcome ResearchBuy(JObject args)
    {
        var id = CommandArgs.Text(args, "id");
        var item = ResearchDatabase.GetItemById(id);
        if (item == null)
        {
            return CommandOutcome.Fail($"unknown research {id}");
        }

        if (HostResearch().Purchase(item))
        {
            return new CommandOutcome(true, $"research '{item.title}' unlocked", ResearchKeys);
        }

        return CommandOutcome.Fail($"research '{item.title}' cannot be bought now on the host (already owned, locked or not enough money)");
    }

    private static CommandOutcome ResearchProject(JObject args)
    {
        var project = ResearchProjectDatabase.GetProjectById(CommandArgs.Text(args, "id"));
        if (project == null)
        {
            return CommandOutcome.Fail("unknown research project");
        }

        return HostResearch().CompleteProject(project) ? new CommandOutcome(true, "research project completed", ResearchKeys) : CommandOutcome.Fail("the research project cannot be completed on the host yet");
    }

    private static CommandOutcome OfficeExpand(JObject args)
    {
        var mining = MiningOperationController.Instance ?? throw new InvalidOperationException("the host has no economy");
        var cell = new Vector2Int(CommandArgs.Integer(args, "x", -(int)MaxCoordinate, (int)MaxCoordinate), CommandArgs.Integer(args, "y", -(int)MaxCoordinate, (int)MaxCoordinate));
        if (mining.GridExpansionOwnedCells != null && mining.GridExpansionOwnedCells.Contains(cell))
        {
            return CommandOutcome.Fail("that floor section was already bought");
        }

        return mining.TryBuyGridExpansion(cell) ? new CommandOutcome(true, "office floor expanded", GridKeys) : CommandOutcome.Fail("the floor section cannot be bought now (money, level or not adjacent)");
    }

    /// <summary>
    /// Consumed now (two guests cannot both use the last one) but only provisionally: the permit is refunded unless the
    /// guest's sign design or company name arrives, so a guest that leaves or closes the editor unused loses nothing.
    /// </summary>
    private static CommandOutcome ConsumePermit(JObject args)
    {
        if (!StorefrontSignEditPermitService.ResolveOrCreate().TryConsume())
        {
            return CommandOutcome.Fail("no sign-change permit left; buy one at NovaMart");
        }

        return new CommandOutcome(true, "sign permit used", PermitKeys)
        {
            Lease = new CommandLease { ConfirmKeys = SignConfirmKeys, Refund = () => StorefrontSignEditPermitService.ResolveOrCreate().Grant(1, openCustomizer: false) },
        };
    }

    /// <summary>The host finds the same package (closest of that product to where the guest picked it up), applies it and removes it, as one step.</summary>
    private static CommandOutcome ApplyFinish(JObject args)
    {
        var service = OfficeInteriorFinishService.ResolveOrCreate();
        var surfaceId = CommandArgs.Text(args, "surfaceId");
        if (!service.surfaces.TryGetValue(surfaceId, out var surface) || surface == null)
        {
            return CommandOutcome.Fail("that surface does not exist on the host");
        }

        var productId = CommandArgs.Text(args, "productId");
        var near = new Vector3(CommandArgs.Number(args, "x", -MaxCoordinate, MaxCoordinate), CommandArgs.Number(args, "y", -MaxCoordinate, MaxCoordinate), CommandArgs.Number(args, "z", -MaxCoordinate, MaxCoordinate));
        var package = UnityEngine.Object.FindObjectsByType<InteriorFinishPackageWorldItem>(FindObjectsInactive.Exclude)
            .Where(p => p != null && p.ProductId == productId && Vector3.Distance(p.transform.position, near) < 2f)
            .OrderBy(p => Vector3.Distance(p.transform.position, near))
            .FirstOrDefault();
        if (package == null)
        {
            return CommandOutcome.Fail("that finish package was already used");
        }

        if (!service.TryApply(surface, package))
        {
            return CommandOutcome.Fail("the finish does not fit that surface (or is already applied)");
        }

        package.gameObject.SetActive(false);
        UnityEngine.Object.Destroy(package.gameObject);
        return new CommandOutcome(true, "finish applied", FinishKeys);
    }

    private static ResearchLibrarySession HostResearch()
    {
        var hub = UnityEngine.Object.FindAnyObjectByType<DesktopAppServiceHub>(FindObjectsInactive.Include);
        return hub != null ? hub.GetResearchLibrarySession() : new ResearchLibrarySession(null);
    }

    // --- guest prefixes -----------------------------------------------------------------------------

    [HarmonyPatch(typeof(MegabyteHardwareStoreService), nameof(MegabyteHardwareStoreService.TryPurchaseSlot))]
    [HarmonyPrefix]
    private static bool GuestMegabyteBuy(MegabyteHardwareStoreService __instance, int slotIndex, ref string message, ref bool __result)
    {
        if (!GuestCommands.ShouldForward)
        {
            return true;
        }

        // Nothing runs locally (the original would also roll the guest's daily stock).
        var stock = __instance.GetStockAt(slotIndex);
        if (stock == null || stock.Quantity <= 0)
        {
            message = "sold out";
            __result = false;
            return false;
        }

        __result = GuestCommands.TryForward("megabyte.buy", new JObject { ["slot"] = slotIndex, ["productId"] = stock.ProductId ?? string.Empty }, notice: "purchase sent to the host");
        message = "purchase sent to the host";
        return false;
    }

    [HarmonyPatch(typeof(MegabyteHardwareStoreService), nameof(MegabyteHardwareStoreService.TryCollectPurchasedSlot))]
    [HarmonyPrefix]
    private static bool GuestMegabyteCollect(MegabyteHardwareStoreService __instance, int slotIndex, PlayerBoxCarryState carry, Vector3 position, Quaternion rotation, ref string message, ref bool __result)
    {
        if (!GuestCommands.ShouldForward)
        {
            return true;
        }

        var product = __instance.GetPurchasedProductAt(slotIndex);
        message = string.Empty;
        __result = false;
        if (product == null || carry == null || carry.IsCarryingBox)
        {
            return false;
        }

        var args = new JObject
        {
            ["slot"] = slotIndex, ["productId"] = product.id, ["x"] = position.x, ["y"] = position.y, ["z"] = position.z,
            ["qx"] = rotation.x, ["qy"] = rotation.y, ["qz"] = rotation.z, ["qw"] = rotation.w,
        };
        GuestCommands.TryForward("megabyte.collect", args, (ok, _) => OnCollected(ok, product, carry, position), "asking the host to hand the item over");
        message = "asking the host to hand the item over";
        return false;
    }

    /// <summary>The host spawned the box next to this player; it is picked up here once it arrives (if the hands are free).</summary>
    private static void OnCollected(bool ok, ProductItem product, PlayerBoxCarryState carry, Vector3 position)
    {
        if (ok)
        {
            _expectedBox = (product.id, position, Time.realtimeSinceStartup + ExpectBoxSeconds, carry);
        }
    }

    /// <summary>Guest, every frame while playing: picks up the collected box when the host's update has spawned it here.</summary>
    public static void TickGuest()
    {
        if (_expectedBox == null || Time.realtimeSinceStartup < _nextExpectCheck)
        {
            return;
        }

        _nextExpectCheck = Time.realtimeSinceStartup + 0.25f;
        var (productId, position, deadline, carry) = _expectedBox.Value;
        var box = UnityEngine.Object.FindObjectsByType<ShippingBoxController>(FindObjectsInactive.Exclude)
            .Where(b => b != null && Vector3.Distance(b.transform.position, position) < ExpectMatchMeters && b.TryCaptureSaveData(out var d) && d?.ProductIds != null && d.ProductIds.Contains(productId))
            .OrderBy(b => Vector3.Distance(b.transform.position, position))
            .FirstOrDefault();
        if (box != null && carry != null && !carry.IsCarryingBox && !Hardware.InFlightGate.Active)
        {
            _expectedBox = null;
            CollectedBoxes++;
            carry.TryPickUp(box);
            return;
        }

        if (Time.realtimeSinceStartup >= deadline)
        {
            _expectedBox = null;
            GuestNotice.Show("megabyte", "your item is waiting where you collected it");
        }
    }

    /// <summary>A forgotten expectation must not pick up a box in a later session.</summary>
    public static void ResetGuest()
    {
        _expectedBox = null;
        _signEdited = false;
        _grantedPermits = 0;
    }

    [HarmonyPatch(typeof(NovaMartStoreSession), nameof(NovaMartStoreSession.Checkout))]
    [HarmonyPrefix]
    private static bool GuestCheckout(NovaMartStoreSession __instance, ref NovaMartOrderResult __result)
    {
        if (!GuestCommands.ShouldForward || !__instance.cart.Any(p => p != null && (string.Equals(p.id, SignPermitProduct, StringComparison.OrdinalIgnoreCase) || string.Equals(p.id, DockProduct, StringComparison.OrdinalIgnoreCase))))
        {
            return true;
        }

        var total = __instance.CartTotal;
        var ids = new JArray(__instance.cart.Where(p => p != null).Select(p => p.id));
        if (!GuestCommands.TryForward("novamart.checkout", new JObject { ["products"] = ids }, notice: "order sent to the host"))
        {
            return true;
        }

        __instance.cart.Clear();
        Events.Raise(__instance, nameof(NovaMartStoreSession.Changed));
        __result = new NovaMartOrderResult(true, NovaMartStoreError.None, "Order sent to the host; it is charged and delivered there.", total, 0, false);
        return false;
    }

    /// <summary>The host checking out a guest's permit must not open the sign customizer on the host's screen.</summary>
    [HarmonyPatch(typeof(StorefrontSignEditPermitService), nameof(StorefrontSignEditPermitService.Grant))]
    [HarmonyPrefix]
    private static void HostGrantQuietly(ref bool openCustomizer) => openCustomizer &= !CommandRouter.Executing;

    [HarmonyPatch(typeof(OemRetailService), nameof(OemRetailService.TryAcceptPartnership))]
    [HarmonyPrefix]
    private static bool GuestAcceptPartnership(ref string message, ref bool __result) => !Sent("oem.partnership", new JObject { ["accept"] = true }, ref message, ref __result);

    [HarmonyPatch(typeof(OemRetailService), nameof(OemRetailService.TryDeclinePartnership))]
    [HarmonyPrefix]
    private static bool GuestDeclinePartnership(ref string message, ref bool __result) => !Sent("oem.partnership", new JObject { ["accept"] = false }, ref message, ref __result);

    /// <summary>The order uses the draft (model, name, price, quantity), which is ordinary state: it is flushed to the host first.</summary>
    [HarmonyPatch(typeof(OemRetailService), nameof(OemRetailService.TryPlaceProductionOrder))]
    [HarmonyPrefix]
    private static bool GuestOemOrder(OemChassisKind chassis, ref string message, ref bool __result) =>
        !Sent("oem.order", new JObject { ["chassis"] = (int)chassis }, ref message, ref __result, OemFlush);

    private static bool Sent(string verb, JObject args, ref string message, ref bool result, string[]? flush = null)
    {
        if (!GuestCommands.TryForward(verb, args, notice: "sent to the host", flushKeys: flush))
        {
            return false;
        }

        message = "Sent to the host.";
        result = true;
        return true;
    }

    [HarmonyPatch(typeof(ResearchLibrarySession), nameof(ResearchLibrarySession.Purchase))]
    [HarmonyPrefix]
    private static bool GuestResearch(ResearchItem item, ref bool __result)
    {
        if (item == null || !GuestCommands.TryForward("research.buy", new JObject { ["id"] = item.id }, notice: "research purchase sent to the host"))
        {
            return true;
        }

        __result = true;
        return false;
    }

    [HarmonyPatch(typeof(ResearchLibrarySession), nameof(ResearchLibrarySession.ReadPublication))]
    [HarmonyPrefix]
    private static bool GuestPublication(ResearchItem item, ref bool __result) => GuestResearch(item, ref __result);

    /// <summary>The legacy ModernOS research list ignores SpendMoney's result; on a guest it goes through the same host command.</summary>
    [HarmonyPatch(typeof(ResearchAppController), nameof(ResearchAppController.PurchaseItem))]
    [HarmonyPrefix]
    private static bool GuestLegacyResearch(ResearchItem item) =>
        item == null || !GuestCommands.TryForward("research.buy", new JObject { ["id"] = item.id }, notice: "research purchase sent to the host");

    [HarmonyPatch(typeof(ResearchLibrarySession), nameof(ResearchLibrarySession.CompleteProject))]
    [HarmonyPrefix]
    private static bool GuestResearchProject(ResearchProjectDefinition project, ref bool __result)
    {
        if (project == null || !GuestCommands.TryForward("research.project", new JObject { ["id"] = project.id }, notice: "sent to the host"))
        {
            return true;
        }

        __result = true;
        return false;
    }

    [HarmonyPatch(typeof(MiningOperationController), nameof(MiningOperationController.TryBuyGridExpansion), typeof(Vector2Int))]
    [HarmonyPrefix]
    private static bool GuestExpand(Vector2Int coordinate, ref bool __result)
    {
        if (!GuestCommands.TryForward("office.expand", new JObject { ["x"] = coordinate.x, ["y"] = coordinate.y }, notice: "floor purchase sent to the host"))
        {
            return true;
        }

        __result = true;
        return false;
    }

    /// <summary>
    /// A permit is a counter: the host consumes it. The guest's customizer gets "yes" only from a permit the
    /// host already consumed for it; the first attempt asks the host and the customizer unlocks when it answers.
    /// </summary>
    [HarmonyPatch(typeof(StorefrontSignEditPermitService), nameof(StorefrontSignEditPermitService.TryConsume))]
    [HarmonyPrefix]
    private static bool GuestConsumePermit(StorefrontSignEditPermitService __instance, ref bool __result)
    {
        if (!GuestCommands.ShouldForward)
        {
            return true;
        }

        if (_grantedPermits > 0)
        {
            _grantedPermits--;
            __result = true;
            return false;
        }

        __result = false;
        if (__instance.PermitCount > 0)
        {
            GuestCommands.TryForward("sign.permit", new JObject(), OnPermit, "asking the host for a sign-change permit");
        }

        return false;
    }

    private static void OnPermit(bool ok, string message)
    {
        if (!ok)
        {
            return;
        }

        var customizer = UnityEngine.Object.FindAnyObjectByType<StorefrontSignCustomizerController>(FindObjectsInactive.Include);
        if (customizer != null && customizer.isOpen && !customizer.sessionPermitConsumed)
        {
            customizer.sessionPermitConsumed = true;
            customizer.SetStatus("Sign permit used (host). Your edits now apply.", error: false);

            // The edit that asked for the permit was refused locally while it was pending: applied now.
            customizer.ApplyDraft();
            return;
        }

        _grantedPermits++;
        GuestNotice.Show("sign", "sign permit reserved on the host; your next sign edit uses it");
    }

    /// <summary>Guest: an edit applied with the host's permit (it confirms the permit on the host once it arrives).</summary>
    [HarmonyPatch(typeof(StorefrontSignCustomizerController), nameof(StorefrontSignCustomizerController.ApplyDraft))]
    [HarmonyPostfix]
    private static void NoteSignEdit(StorefrontSignCustomizerController __instance) => _signEdited |= GuestCommands.ShouldForward && __instance.sessionPermitConsumed;

    /// <summary>Guest: closing the editor with the host's permit unused gives it back (the host refunds it).</summary>
    [HarmonyPatch(typeof(StorefrontSignCustomizerController), nameof(StorefrontSignCustomizerController.SetOpen))]
    [HarmonyPrefix]
    private static void ReleaseUnusedPermit(StorefrontSignCustomizerController __instance, bool value)
    {
        if (!GuestCommands.ShouldForward)
        {
            return;
        }

        if (value && !__instance.isOpen)
        {
            _signEdited = false;
            return;
        }

        if (!value && __instance.isOpen && __instance.sessionPermitConsumed && !_signEdited)
        {
            GuestCommands.TryForward("sign.release", new JObject(), notice: "unused sign permit given back to the host");
        }
    }

    [HarmonyPatch(typeof(OfficeInteriorFinishSurface), nameof(OfficeInteriorFinishSurface.Interact))]
    [HarmonyPrefix]
    private static bool GuestApplyFinish(OfficeInteriorFinishSurface __instance, InteractionContext context)
    {
        var carry = context.Interactor?.BoxCarryState;
        var package = carry?.CarriedFinishPackage;
        if (!GuestCommands.ShouldForward || package == null)
        {
            return true;
        }

        var origin = PickupPose(package);
        if (origin == null)
        {
            GuestNotice.Show("finish", "the host does not know this finish package yet; put it down and pick it up again");
            return false;
        }

        var args = new JObject
        {
            ["surfaceId"] = __instance.SurfaceId, ["finishId"] = package.FinishId, ["productId"] = package.ProductId,
            ["x"] = origin.Value.x, ["y"] = origin.Value.y, ["z"] = origin.Value.z,
        };
        GuestCommands.TryForward("finish.apply", args, (ok, _) =>
        {
            if (ok && carry != null && carry.CarriedFinishPackage == package)
            {
                carry.TryConsumeCarriedFinishPackage(package);
            }
        }, "applying the finish on the host");
        return false;
    }

    /// <summary>
    /// Where the carried package lies in the host's world: the synced package of that product that has no
    /// counterpart left in this scene (the one now in the player's hands), closest to the player.
    /// </summary>
    private static Vector3? PickupPose(InteriorFinishPackageWorldItem carried)
    {
        var synced = MpSession.Instance?.Client?.SyncedValue("OfficeInteriorFinishes")?["Packages"] as JArray;
        if (synced == null)
        {
            return null;
        }

        var scene = UnityEngine.Object.FindObjectsByType<InteriorFinishPackageWorldItem>(FindObjectsInactive.Exclude).Where(p => p != null && p != carried).ToList();
        var player = carried.transform.position;
        Vector3? best = null;
        foreach (var entry in synced.OfType<JObject>().Where(e => (string?)e["ProductId"] == carried.ProductId))
        {
            var position = entry["Position"] is JObject p ? new Vector3((float)(p["x"] ?? 0f), (float)(p["y"] ?? 0f), (float)(p["z"] ?? 0f)) : Vector3.zero;
            if (scene.Any(s => s.ProductId == carried.ProductId && Vector3.Distance(s.transform.position, position) < 0.3f))
            {
                continue;
            }

            if (best == null || Vector3.Distance(position, player) < Vector3.Distance(best.Value, player))
            {
                best = position;
            }
        }

        return best;
    }
}

/// <summary>Raises a game event from outside its class (field-like events keep their delegate in a same-named field).</summary>
internal static class Events
{
    public static void Raise(object target, string name)
    {
        if (AccessTools.Field(target.GetType(), name)?.GetValue(target) is Action action)
        {
            action();
        }
    }
}
