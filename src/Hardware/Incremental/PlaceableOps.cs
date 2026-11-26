using System;
using AIStartupSimulator.DataCenter.Interaction;
using AIStartupSimulator.DataCenter.Runtime.Systems;
using AIStartupSimulator.DataCenter.Shop;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace AissMultiplayer.Hardware.Incremental;

/// <summary>
/// Racks, shelves, coolers and other placed furniture: spawned, moved or removed one at a time. Spawning
/// follows the per-entry branch of the game's placeable restore; an unknown product kind is a failure
/// (the full restore then handles it).
/// </summary>
internal static class PlaceableOps
{
    private const string TrophyTemplate = "minigame_trophy_cabinet";
    private const string OemTemplate = "oem_retail_product";
    private const string UsbShelfTemplate = "usb_pickup_shelf";
    private const string RackTemplate = "server_rack";

    public static string? Remove(SceneIndex index, JObject entry)
    {
        var placeable = index.TakePlaceable(entry);
        if (placeable == null)
        {
            // Already gone: the target state holds (the settle check still compares the whole layout).
            return null;
        }

        if (placeable.PreserveOnHardwareLoad)
        {
            return $"placeable {Describe(entry)} is part of the scene";
        }

        Poses.Discard(placeable.gameObject);
        return null;
    }

    public static string? Move(SceneIndex index, JObject before, JObject after)
    {
        var placeable = index.TakePlaceable(before);
        if (placeable == null)
        {
            return $"placeable {Describe(before)} is not in the scene";
        }

        placeable.ApplyPlacement(Poses.Position(after), Poses.Rotation(after));
        placeable.RefreshNavMeshObstacle();
        return null;
    }

    public static string? Spawn(SceneIndex index, JObject entry)
    {
        var product = HardwareIdentity.Text(entry, "ProductId");
        if (NovaMartDatabase.IsRetiredProductId(product))
        {
            return $"retired product {product}";
        }

        var item = Resolve(product);
        if (item == null)
        {
            return $"unknown product {product}";
        }

        var created = Create(item, entry, out var failure);
        if (created == null)
        {
            return failure;
        }

        return Configure(index, created, entry);
    }

    private static ProductItem? Resolve(string product)
    {
        var item = NovaMartDatabase.GetDefaultProducts().Find(p => p != null && p.id == product);
        if (item == null)
        {
            OemRetailService.TryResolveProductItem(product, out item);
        }

        return item;
    }

    private static GameObject? Create(ProductItem item, JObject entry, out string failure)
    {
        failure = $"placeable {item.id} could not be created";
        var position = Poses.Position(entry);
        var rotation = Poses.Rotation(entry);
        if (item.category == ProductCategory.Cooling)
        {
            return CreateCooling(item, position, rotation);
        }

        if (item.deliveryMode != DeliveryMode.OversizedPlaceable)
        {
            failure = $"product {item.id} is not a placeable";
            return null;
        }

        var made = item.deliveryTemplateId switch
        {
            TrophyTemplate => MinigameTrophyDisplayCabinetFactory.TryCreate(item, out var trophy) ? trophy : null,
            OemTemplate => OemRetailService.TryCreateWorldProduct(item, out var oem) ? oem : null,
            UsbShelfTemplate => UsbPickupShelfDeliveryFactory.TryCreate(item, out var usb) ? usb : null,
            RackTemplate or null or "" => ServerRackDeliveryFactory.TryCreate(item, out var rack) ? rack : null,
            _ => ServerRackDeliveryFactory.TryCreate(item, out var other) ? other : null,
        };
        if (made != null)
        {
            made.transform.SetPositionAndRotation(position, rotation);
        }

        return made;
    }

    private static GameObject? CreateCooling(ProductItem item, Vector3 position, Quaternion rotation)
    {
        if (!DeliveryService.ResolveOrCreate().TryCreateDirectPurchase(item, position, rotation, out var created) || created == null)
        {
            return null;
        }

        var body = created.GetComponent<Rigidbody>();
        if (body != null)
        {
            body.isKinematic = true;
            body.useGravity = false;
        }

        return created;
    }

    /// <summary>Mounts, empty carrier slots, ids and markers as the game's restore sets them.</summary>
    private static string? Configure(SceneIndex index, GameObject created, JObject entry)
    {
        var data = Poses.Record<PlaceableSaveData>(entry);
        var placeable = created.GetComponent<PlaceableObjectInteractable>();
        HardwarePersistenceManager.RestoreWorkbenchMount(placeable, data.WorkbenchMountPath);
        HardwarePersistenceManager.RestoreEmptyCarrierSlots(created.transform, data.EmptyCarrierSlotIds);
        created.GetComponent<OemRetailDisplayFixtureRuntime>()?.MarkPlaced();
        created.GetComponent<OemRetailProductWorldItem>()?.MarkDisplayed();
        if (placeable != null)
        {
            placeable.RefreshNavMeshObstacle();
        }

        var rack = created.GetComponent<ServerRackUnit>();
        if (rack != null)
        {
            rack.SetPersistentRackId(data.RackId);
            index.Register(rack);
            return null;
        }

        if (created.GetComponent<UsbPickupShelfRuntime>() != null || created.GetComponent<OemRetailProductWorldItem>() != null || created.GetComponent<OemRetailDisplayFixtureRuntime>() != null)
        {
            return null;
        }

        var shelf = created.GetComponentInChildren<RustyShelfUnit>(includeInactive: true);
        if (shelf == null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(data.RackId))
        {
            Poses.Discard(created);
            return "a shelf without its stable id needs the game's legacy migration";
        }

        shelf.SetPersistentShelfId(data.RackId);
        index.Register(shelf);
        return null;
    }

    private static string Describe(JObject entry)
    {
        var id = HardwareIdentity.PlaceableKey(entry);
        return id.Length > 0 ? id : HardwareIdentity.Text(entry, "ProductId");
    }
}
