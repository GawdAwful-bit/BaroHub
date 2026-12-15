using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;
using BaroHub.GameIntegration;
using BaroHub.Networking;

namespace BaroHub.GameProbe;

public sealed partial class Probe
{
    private static void VerifyHandoffPackets()
    {
        var id = Guid.NewGuid().ToString("D");
        Verify(new HandoffReady(HandoffReady.CurrentVersion));
        Verify(new GatewayReady(GatewayReady.CurrentVersion));
        Verify(new GatewayReady(GatewayReady.DiscoveryVersion));
        Verify(new GatewayConfiguration(GatewayReady.DiscoveryVersion, "203.0.113.1",
                Enumerable.Range(0, ClientHandoff.MaximumWorkerPorts).Select(slot => 28200 + 2 * slot).ToArray()),
            (sent, received) => (sent with { WorkerPorts = received.WorkerPorts }) == received &&
                sent.WorkerPorts.SequenceEqual(received.WorkerPorts));
        Verify(new HandoffOffer(id, "127.0.0.1", 28200));
        Verify(new HandoffOffer(id, "127.0.0.1", 28200, StationRestart: true));
        Verify(new HandoffAttached(id));
        Verify(new PersonalResearchSnapshot(3, false, "<ResearchManager />", ["basic".ToIdentifier()],
                ManagedStation: true, CanManageStation: true),
            (sent, received) => (sent with { Tiers = received.Tiers }) == received && sent.Tiers.SequenceEqual(received.Tiers));
        Verify(new CrewDepartureRequest(92, 105, ["coalitionplayerimportfood1".ToIdentifier()]),
            (sent, received) => sent.Station == received.Station && sent.Destination == received.Destination &&
                sent.MissionIds.SequenceEqual(received.MissionIds));
        Verify(new ShipyardOpen(12));
        Verify(new ShipyardCatalog(12, "B-hull", First: true, Last: false, ["A-hull", "B-hull"], ["Dugong", "Orca"], [37, 12]),
            (sent, received) => sent.Station == received.Station && sent.DockedVesselId == received.DockedVesselId &&
                sent.First == received.First && sent.Last == received.Last &&
                sent.VesselIds.SequenceEqual(received.VesselIds) && sent.Names.SequenceEqual(received.Names) &&
                sent.Berths.SequenceEqual(received.Berths));
        Verify(new ShipyardCatalog(12, "", First: true, Last: true, [], [], []),
            (sent, received) => sent.Station == received.Station && received.DockedVesselId == "" &&
                received.First && received.Last &&
                received.VesselIds.Length == 0 && received.Names.Length == 0 && received.Berths.Length == 0);
        Verify(new SubSwapRequest(12, "B-hull"));
        Verify(new SubSwapApproval(id, "Crew B", "Orca"));
        Verify(new SubSwapDecision(id, true));
        Verify(new WreckedHull(4, 65532));
        Verify(new VoyageHullPart(4, 65310, 6700, 1200f, 4200f, true, 2, 4, new byte[1024]),
            (sent, received) => (sent with { Bytes = received.Bytes }) == received && sent.Bytes.SequenceEqual(received.Bytes));
        Verify(new VoyageHullReady(4, 65310));
        Verify(new RetireVoyageHull(4, 65310, 65309, 1200f, 4200f));
        Verify(new VoyageHullRetired(4, 65310));
        const long revision = (long)int.MaxValue + 5;
        Verify(new NpcTrafficRequest(4, 7, -1));
        Verify(new NpcTrafficClock(4, 7, revision, "BaroHubSmoke", 120, 2, 0.5f, 600f, Running: true));
        Verify(new NpcTrafficBatch(4, revision, 1, [new("barsupplyship", 37, 12, 2, 3, [37, 12, 21]),
            new("barpirate", 50, 40, 1, 3, [], HeldFraction: 0.25f)]), (sent, received) =>
            (sent with { Ships = received.Ships }) == received && sent.Ships.Length == received.Ships.Length &&
            sent.Ships.Zip(received.Ships).All(pair =>
                (pair.First with { Path = pair.Second.Path }) == pair.Second && pair.First.Path.SequenceEqual(pair.Second.Path)));
        var plan = new NpcEncounterPlan(Guid.NewGuid(), "BaroHubSmoke", 37, 12,
            [new("barsupplyship", 37, 12, 2, 3, [37, 12, 21], Guid.NewGuid(), 37)]);
        var start = new WriteOnlyMessage();
        start.WriteInt32(1234);
        start.WriteBoolean(true);
        NpcEncounterStart.Write(start, plan);
        var nativeReader = typeof(WriteOnlyMessage).Assembly.GetType("Barotrauma.Networking.ReadOnlyMessage", throwOnError: true)!;
        var message = (IReadMessage)Activator.CreateInstance(nativeReader, start.Buffer, false, 0, start.LengthBytes, null)!;
        var receivedPlan = NpcEncounterStart.Read(message);
        if (receivedPlan is null || JsonPlan(receivedPlan) != JsonPlan(plan) || message.ReadInt32() != 1234 || !message.ReadBoolean())
        {
            throw new InvalidOperationException("The NPC plan trailer changed the native start-of-round fields.");
        }

        static string JsonPlan(NpcEncounterPlan input) => System.Text.Json.JsonSerializer.Serialize(input);

        static void Verify<T>(T data, Func<T, T, bool>? equal = null) where T : struct, INetSerializableStruct
        {
            var outbound = new WriteOnlyMessage();
            ((INetSerializableStruct)data).Write(outbound);
            var readerType = typeof(WriteOnlyMessage).Assembly.GetType("Barotrauma.Networking.ReadOnlyMessage", throwOnError: true)!;
            var inbound = (IReadMessage)Activator.CreateInstance(readerType, outbound.Buffer, false, 0, outbound.LengthBytes, null)!;
            if (!(equal ?? EqualityComparer<T>.Default.Equals)(data, INetSerializableStruct.Read<T>(inbound)))
            {
                throw new InvalidOperationException($"Native serialization changed {typeof(T).Name}.");
            }
        }
    }

    private static object VerifyNativeCharacterTransfer()
    {
        using var inventoryReplication = new NativeInventoryReplication();
        var outpost = Level.Loaded?.StartOutpost ?? throw new InvalidOperationException("The character probe needs a station.");
        var position = outpost.GetHulls(alsoFromConnectedSubs: false).First().WorldPosition;
        var job = JobPrefab.Prefabs.First(prefab => prefab.Identifier.Value == "mechanic");
        var info = new CharacterInfo(CharacterPrefab.HumanSpeciesName, "BaroHub Transfer Fixture", jobOrJobPrefab: job);
        var original = Character.Create(info, position, "transfer-source", hasAi: false, spawnInitialItems: false);
        var wrench = new Item(ItemPrefab.Prefabs.First(prefab => prefab.Identifier.Value == "wrench"),
            position, outpost) { Condition = 61 };
        if (!original.Inventory.TryPutItem(wrench, user: original, allowedSlots: wrench.AllowedSlots,
            createNetworkEvent: false))
        {
            throw new InvalidOperationException("The character probe could not equip its test item.");
        }
        var loadedRevolver = new Item(ItemPrefab.Prefabs.Single(prefab => prefab.Identifier.Value == "revolver"), position, outpost);
        if (!original.Inventory.TryPutItem(loadedRevolver, user: original, allowedSlots: loadedRevolver.AllowedSlots,
                createNetworkEvent: false))
        {
            throw new InvalidOperationException("The character probe could not equip its revolver.");
        }
        var ammunitionPrefab = ItemPrefab.Prefabs.Single(prefab => prefab.Identifier.Value == "revolverround");
        var magazine = loadedRevolver.GetComponent<ItemContainer>().Inventory;
        var ammunition = new List<Item>();
        for (int i = 0; i < 6; i++)
        {
            var round = new Item(ammunitionPrefab, position, outpost);
            if (!magazine.TryPutItem(round, 0, allowSwapping: false, allowCombine: false, user: original, createNetworkEvent: false))
            {
                throw new InvalidOperationException("The character probe could not load its revolver.");
            }
            ammunition.Add(round);
        }
        var equipment = new[] { ("idcard", InvSlotType.Card), ("headset", InvSlotType.Headset), ("assistantclothes", InvSlotType.InnerClothes) };
        foreach (var (identifier, slotType) in equipment)
        {
            var item = new Item(ItemPrefab.Prefabs.Single(prefab => prefab.Identifier.Value == identifier), position, outpost);
            if (!original.Inventory.TryPutItem(item, user: null, allowedSlots: [slotType], createNetworkEvent: false))
            {
                throw new InvalidOperationException($"Could not equip the {identifier} for the restore probe.");
            }
        }
        original.Wallet.Give(137);
        int wallet = original.Wallet.Balance;
        const string account = "STEAM_1:0:424242";
        var source = new XElement("CharacterCampaignData", new XAttribute("name", info.Name),
            new XAttribute("accountid", account), new XAttribute("address", "127.0.0.1"));
        info.Save(source);
        var data = new CharacterCampaignData(source);
        data.Refresh(original, refreshHealthData: true);
        string snapshot = data.Save().ToString(SaveOptions.DisableFormatting);
        try
        {
            NativeCharacterTransfer.Restore(snapshot, "STEAM_1:1:424242", position);
            throw new InvalidOperationException("A different account restored the transfer checkpoint.");
        }
        catch (InvalidDataException) { }

        NativeCharacterTransfer.Retire(original);
        Entity.Spawner.Update(createNetworkEvents: false);
        if (!original.Removed || !wrench.Removed || !loadedRevolver.Removed || ammunition.Any(round => !round.Removed))
        {
            throw new InvalidOperationException("Retiring the source left a character or carried item behind.");
        }
        var restored = NativeCharacterTransfer.Restore(snapshot, account, position);
        Entity.Spawner.Update(createNetworkEvents: false);
        restored.CharacterHealth.Update((float)Timing.Step);
        if (restored.IsDead || restored.CharacterHealth.MaxVitality <= 0)
        {
            throw new InvalidOperationException("The restored character could not survive a native health update.");
        }
        var cargo = restored.Inventory.AllItems.Single(item =>
            item.Prefab.Identifier.Value == "wrench" && Math.Abs(item.Condition - 61) < 0.1f);
        var revolver = restored.Inventory.AllItems.Single(item => item.Prefab.Identifier.Value == "revolver");
        var restoredRounds = revolver.GetComponent<ItemContainer>().Inventory.AllItems.ToArray();
        if (restoredRounds.Length != ammunition.Count || restoredRounds.Any(round => round.Prefab != ammunitionPrefab))
        {
            throw new InvalidOperationException("Restoring a loaded revolver changed its ammunition.");
        }
        if (restored.Info.Name != info.Name || restored.Wallet.Balance != wallet || cargo == wrench)
        {
            throw new InvalidOperationException("Restoring the character lost or duplicated personal state.");
        }
        string death = NativeCharacterTransfer.CaptureDeath(new CharacterCampaignData(XElement.Parse(snapshot)).CharacterInfo, account);
        _ = NativeCharacterTransfer.ReadDeath(death, account);
        try
        {
            NativeCharacterTransfer.Restore(death, account, position);
            throw new InvalidOperationException("The transfer restored a permanently dead character.");
        }
        catch (InvalidDataException) { }
        foreach (var (identifier, slotType) in equipment)
        {
            int slot = Array.IndexOf(restored.Inventory.SlotTypes, slotType);
            var item = restored.Inventory.GetItemAt(slot);
            if (item?.Prefab.Identifier.Value != identifier)
            {
                throw new InvalidOperationException($"The saved {identifier} did not return to {slotType}.");
            }
            // Simulate the stock spawn event created before the restored item was placed.
            var outbound = new WriteOnlyMessage();
            item.WriteSpawnData(outbound, item.ID, restored.ID, 0, -1);
            var readerType = typeof(WriteOnlyMessage).Assembly.GetType("Barotrauma.Networking.ReadOnlyMessage", throwOnError: true)!;
            var inbound = (IReadMessage)Activator.CreateInstance(readerType, outbound.Buffer, false, 0, outbound.LengthBytes, null)!;
            inbound.ReadString();
            inbound.ReadIdentifier();
            if (inbound.ReadBoolean()) { inbound.ReadString(); }
            if (inbound.ReadUInt16() != item.ID || inbound.ReadUInt16() != restored.ID || inbound.ReadByte() != 0 || inbound.ReadByte() != slot)
            {
                throw new InvalidOperationException($"The spawn packet did not send the restored {slotType} slot.");
            }
        }
        NativeCharacterTransfer.Retire(restored);
        Entity.Spawner.Update(createNetworkEvents: false);
        return new { validAccount = true, sourceRetired = true, storedItemCondition = 61, equippedSlotsReplicated = true,
            loadedRevolvers = 1, loadedRounds = restoredRounds.Length, wallet };
    }
}
