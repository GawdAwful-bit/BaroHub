using System.Runtime.CompilerServices;
using Barotrauma;
using HarmonyLib;

namespace BaroHub.GameIntegration;

public sealed class NativeInventoryReplication : IDisposable
{
    private sealed record RestoredSlot(ushort OwnerId, int Index);

    private static readonly ConditionalWeakTable<Item, RestoredSlot> slots = new();
    private readonly Harmony patches = new("barohub.inventory.replication");

    public NativeInventoryReplication()
    {
        patches.Patch(AccessTools.Method(typeof(Character), nameof(Character.SpawnInventoryItems)),
            postfix: new HarmonyMethod(typeof(NativeInventoryReplication), nameof(RememberRestoredSlots)));
        patches.Patch(AccessTools.Method(typeof(Item), nameof(Item.WriteSpawnData)),
            prefix: new HarmonyMethod(typeof(NativeInventoryReplication), nameof(WriteRestoredSlot)));
    }

    public void Dispose() => patches.UnpatchSelf();

    private static void RememberRestoredSlots(Inventory inventory, bool createNetworkEvent)
    {
        if (!createNetworkEvent || inventory is not CharacterInventory characterInventory) { return; }
        foreach (var item in characterInventory.AllItems.Distinct())
        {
            int index = characterInventory.FindIndex(item);
            if (index >= 0) { slots.AddOrUpdate(item, new RestoredSlot(characterInventory.Owner.ID, index)); }
        }
    }

    private static void WriteRestoredSlot(Item __instance, ushort originalInventoryID, ref int originalSlotIndex)
    {
        // Vanilla queues the spawn event before inserting the item, so that event
        // initially has an inventory owner but no slot. Use the slot after loading.
        if (originalSlotIndex < 0 && slots.TryGetValue(__instance, out var restored) && restored.OwnerId == originalInventoryID &&
            __instance.ParentInventory is CharacterInventory inventory && inventory.Owner.ID == restored.OwnerId)
        {
            originalSlotIndex = restored.Index;
        }
    }
}
