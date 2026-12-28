using System;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace Orion.Services.Game;

/// <summary>Buying from an NPC's gil shop.</summary>
public interface IGilShop
{
    int Gil { get; }

    bool IsOpen(uint shopId);

    /// <summary>Interact with the vendor and pick that shop. May take more than one ask.</summary>
    void Open(uint vendorId, uint shopId);

    /// <summary>Buy from the open shop.</summary>
    void Buy(uint shopId, uint itemId, int count);

    /// <summary>A purchase is still going through.</summary>
    bool IsBuying(uint shopId);

    void Close();
}

/// <summary>The shop through its event handler, as Odysseus buys (<c>GameDeliveryWorld</c>, copied).</summary>
public sealed unsafe class GilShop(Action<string> log) : IGilShop
{
    public int Gil => Try("Reading gil", () => InventoryManager.Instance()->GetInventoryItemCount(1));

    public bool IsOpen(uint shopId) => Try("Reading the shop", () =>
    {
        var agent = AgentShop.Instance();
        if (agent == null || !agent->IsAgentActive() || agent->EventReceiver == null || !agent->IsAddonReady())
            return false;
        var proxy = (ShopEventHandler.AgentProxy*)agent->EventReceiver;
        return proxy->Handler != null && proxy->Handler == Handler(shopId);
    });

    public void Open(uint vendorId, uint shopId) => Try("Opening the shop", () =>
    {
        GameObject* vendor = null;
        foreach (var obj in GameObjectManager.Instance()->Objects.IndexSorted)
        {
            if (obj.Value != null && obj.Value->BaseId == vendorId)
            {
                vendor = obj.Value;
                break;
            }
        }
        if (vendor == null)
            return false;
        TargetSystem.Instance()->InteractWithObject(vendor);

        // A vendor with one purpose opens straight away; one with several asks which.
        var selector = EventHandlerSelector.Instance();
        if (selector->Target != vendor)
            return false;
        for (var i = 0; i < selector->OptionsCount; i++)
        {
            var handler = selector->Options[i].Handler;
            if (handler == null || handler->Info.EventId.Id != shopId)
                continue;
            EventFramework.Instance()->InteractWithHandlerFromSelector(i);
            return true;
        }
        return false;
    });

    public void Buy(uint shopId, uint itemId, int count) => Try("Buying", () =>
    {
        var shop = Handler(shopId);
        if (shop == null)
            return false;
        for (var i = 0; i < shop->VisibleItemsCount; i++)
        {
            var index = shop->VisibleItems[i];
            if (shop->Items[index].ItemId != itemId)
                continue;
            shop->BuyItemIndex = index;
            shop->ExecuteBuy(count);
            return true;
        }
        return false;
    });

    public bool IsBuying(uint shopId) => Try("Reading the purchase", () =>
    {
        var shop = Handler(shopId);
        return shop != null && shop->WaitingForTransactionToFinish;
    });

    public void Close() => Try("Closing the shop", () =>
    {
        var agent = AgentShop.Instance();
        if (agent == null || !agent->IsAgentActive() || agent->EventReceiver == null)
            return false;
        var proxy = (ShopEventHandler.AgentProxy*)agent->EventReceiver;
        proxy->Handler->CancelInteraction();
        var result = default(AtkValue);
        var arg = default(AtkValue);
        arg.SetInt(-1);
        agent->ReceiveEvent(&result, &arg, 1, 0);
        return true;
    });

    private static ShopEventHandler* Handler(uint shopId)
    {
        var map = EventFramework.Instance()->EventHandlerModule.EventHandlerMap;
        if (!map.TryGetValuePointer(shopId, out var entry) || entry == null || entry->Value == null)
            return null;
        return entry->Value->Info.EventId.ContentId == EventHandlerContent.Shop ? (ShopEventHandler*)entry->Value : null;
    }

    private T Try<T>(string what, Func<T> read) where T : struct
    {
        try
        {
            return read();
        }
        catch (Exception ex)
        {
            log($"{what} failed: {ex.GetType().Name}: {ex.Message}");
            return default;
        }
    }
}
