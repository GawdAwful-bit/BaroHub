using Barotrauma;
using Barotrauma.Items.Components;
using BaroHub.GameIntegration;
using Microsoft.Xna.Framework;
using System.Reflection;

namespace BaroHub.GameProbe;

public sealed partial class Probe
{
    private static object VerifyStationSwapRestart(string output)
    {
        var directory = Directory.CreateDirectory(Path.Combine(output, "station-swap"));
        var session = GameMain.GameSession!;
        var server = GameMain.Server;
        int stationIndex = session.Map!.CurrentLocationIndex;
        var original = Submarine.MainSub!;
        var other = Submarine.Load(new SubmarineInfo(SubFile), unloadPrevious: false);
        AddStoredMarker(original, "wrench", 33);
        AddStoredMarker(other, "screwdriver", 63);
        string originalFile = Path.Combine(directory.FullName, "original.sub");
        string replacementFile = Path.Combine(directory.FullName, "replacement.sub");
        NativeRoundCheckpoint.SaveVoyageHull(original, originalFile);
        NativeRoundCheckpoint.SaveVoyageHull(other, replacementFile);
        StationHullSwitcher.RemoveUnoccupiedHull(other);

        var incoming = RestartWith(replacementFile, "swap.save");
        RequireMarker(incoming, "screwdriver", 63, true);
        RequireMarker(incoming, "wrench", 33, false);
        var returned = RestartWith(originalFile, "swap-back.save");
        RequireMarker(returned, "wrench", 33, true);
        RequireMarker(returned, "screwdriver", 63, false);
        return new { stationIndex, sameServer = true, replacementDocked = true, originalDockedAgain = true, cargoStayedWithHull = true };

        Submarine RestartWith(string hullFile, string saveName)
        {
            string path = Path.Combine(directory.FullName, saveName);
            var hull = NativeRoundCheckpoint.ReadPlayerHull(hullFile);
            session.SwitchSubmarine(hull, transferItems: false);
            session.EndRound("", CampaignMode.TransitionType.SaveAndReturnToSameLocation, endMissions: false);
            session.SubmarineInfo = new SubmarineInfo(session.Submarine);
            var save = CampaignDataPath.CreateRegular(path);
            SaveUtil.SaveGame(save);
            if (session.SubmarineInfo.Name != hull.Name || session.Campaign!.PendingSubmarineSwitch is not null ||
                session.Campaign.TransferItemsOnSubSwitch)
            {
                throw new InvalidOperationException("The native save did not apply the switch with item transfer disabled.");
            }
            Submarine.Unload();
            var map = session.Map!;
            session.StartRound(map.CurrentLocation.LevelData);
            if (GameMain.Server != server || GameMain.GameSession != session || map.CurrentLocationIndex != stationIndex ||
                Level.Loaded?.StartOutpost is not { } station || Submarine.MainSub is not { } replacement ||
                replacement.Info.Name != hull.Name || !replacement.DockedTo.Contains(station))
            {
                throw new InvalidOperationException("The replacement hull did not dock when the station reopened.");
            }
            return replacement;
        }
    }

    private static object VerifyStationSwap(GameSession session, Submarine first, Submarine second, string output)
    {
        var level = Level.Loaded ?? throw new InvalidOperationException("The swap requires a live level.");
        var station = level.StartOutpost ?? throw new InvalidOperationException("The level has no station.");
        var outgoingPort = DockingPort.List.Single(port =>
            port.Item.Submarine == first && port.DockingTarget?.Item.Submarine == station);
        var stationPort = outgoingPort.DockingTarget;
        int stationId = station.ID;
        int stationItems = station.GetItems(alsoFromConnectedSubs: false).Count;
        int characters = Character.CharacterList.Count;
        AddStoredMarker(first, "wrench", 31);
        AddStoredMarker(second, "screwdriver", 73);

        // Park the test crew's second hull while the first remains docked.
        var parked = new SubmarineInfo(second);
        StationHullSwitcher.RemoveUnoccupiedHull(second);
        using var master = new Master(Path.Combine(output, "station.json"), new ProbeClock(),
            new NativeWorldSimulation(Path.Combine(output, "native-checkpoints")), () => new Campaign
            {
                Cities = { ["harbor"] = new("harbor"), ["origin"] = new("origin") },
                Routes = { ["inbound"] = new("inbound", "origin", "harbor") }
            });
        var city = master.OpenCity("harbor").Id;
        var voyage = master.OpenVoyage(Guid.NewGuid(), "inbound").Id;
        master.AcknowledgeWorld(city, 0);
        master.AcknowledgeWorld(voyage, 0);
        master.RegisterPlayer("A", city, "personal-a");
        master.SetPlayerLoaded("A", city, true);
        master.LaunchVessel("A-hull", "A", "a-original");
        master.SetVesselDocked("A-hull", city, true);
        master.RegisterPlayer("B", voyage, "personal-b");
        master.LaunchVessel("B-hull", "B", "b-original");
        master.SetAboard("B", voyage, "B-hull");
        var arrival = Guid.NewGuid();
        master.PrepareTransfer(arrival, voyage, city, "B-hull", "b-parked",
            new Dictionary<string, string> { ["B"] = "personal-b" });
        master.CommitTransfer(arrival, city, ["B"]);

        Guid declined = Guid.NewGuid();
        master.RequestSubmarineSwap(declined, city, "B", "A-hull", "B-hull");
        var denied = master.RespondToSubmarineSwap(declined, "A", approve: false);
        if (denied.Status != SubmarineSwapStatus.Denied || stationPort.DockingTarget?.Item.Submarine != first)
        {
            throw new InvalidOperationException("A denied swap altered the active berth.");
        }

        var incoming = SwapApprovedHull(master, city, "B", "A", "A-hull", "B-hull", session, first, parked, stationPort);
        RequireMarker(incoming.Incoming, "screwdriver", 73, true);
        RequireMarker(incoming.Incoming, "wrench", 31, false);
        var returned = SwapApprovedHull(master, city, "A", "B", "B-hull", "A-hull", session,
            incoming.Incoming, incoming.OutgoingCheckpoint, stationPort);
        RequireMarker(returned.Incoming, "wrench", 31, true);
        RequireMarker(returned.Incoming, "screwdriver", 73, false);
        var incomingAgain = SwapApprovedHull(master, city, "B", "A", "A-hull", "B-hull", session,
            returned.Incoming, returned.OutgoingCheckpoint, stationPort);
        RequireMarker(incomingAgain.Incoming, "screwdriver", 73, true);
        RequireMarker(incomingAgain.Incoming, "wrench", 31, false);
        if (Level.Loaded != level || GameMain.GameSession != session || station.ID != stationId ||
            station.GetItems(alsoFromConnectedSubs: false).Count != stationItems ||
            Character.CharacterList.Count != characters || stationPort.DockingTarget?.Item.Submarine != incomingAgain.Incoming)
        {
            throw new InvalidOperationException("The swap restarted the station or altered its entities.");
        }

        VerifyNativeStationClaim(master, city, level.StartLocation, output);
        var state = master.Snapshot();
        return new
        {
            stationId,
            stationItems,
            stationCharacters = characters,
            ownerDecision = true,
            distinctStoredInventories = true,
            stationOwner = state.Cities["harbor"].OwnerId,
            outgoingHullOwner = state.Vessels["A-hull"].OwnerId,
            dockedHullOwner = state.Vessels["B-hull"].OwnerId
        };
    }

    private static void VerifyNativeStationClaim(Master master, Guid city, Location location, string output)
    {
        // Exercise the pinned DLC's real claim/save path with a probe identity. The live
        // claim event must supply the authenticated player to the master integration.
        var dlc = AppDomain.CurrentDomain.GetAssemblies().Single(assembly =>
            assembly.GetName().Name == "HomeAndHarborServer");
        var type = dlc.GetType("HomeAndHarbor.PersistentOutpostData", throwOnError: true)!;
        var outpost = type.GetMethod("GetPersistentOutpostData", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [location]);
        type.GetMethod("SetPlayerOwned", [typeof(bool), typeof(bool), typeof(bool), typeof(bool)])!
            .Invoke(outpost, [true, true, false, false]);
        if (type.GetProperty("IsPlayerOwned")!.GetValue(outpost) is not true)
        {
            throw new InvalidOperationException("The native DLC did not mark the station as player-owned.");
        }
        master.RecordStationClaim(city, "harbor", "B");
        if (!master.CanManageStation("B", "harbor") || master.CanManageStation("A", "harbor") ||
            master.Snapshot().Vessels["A-hull"].OwnerId != "A")
        {
            throw new InvalidOperationException("A station claim changed another player's rights or vessel ownership.");
        }

        var path = CampaignDataPath.CreateRegular(Path.Combine(output, "claimed-station.save"));
        AddStoredMarker(Level.Loaded!.StartOutpost, "scrap", 37);
        NativeStationCapture.SyncResources(location, Level.Loaded.StartOutpost);
        SaveUtil.SaveGame(path);
        var saved = SaveUtil.DecompressSaveAndLoadGameSessionDoc(path.SavePath);
        if (saved?.Descendants("PersistentOutpostData").SelectMany(element => element.Attributes())
            .Any(attribute => attribute.Name.LocalName.Equals("IsPlayerOwned", StringComparison.OrdinalIgnoreCase) &&
                bool.TryParse(attribute.Value, out var owned) && owned) != true)
        {
            throw new InvalidOperationException("The native save lost the station's DLC ownership flag.");
        }

        var map = GameMain.GameSession!.Map!;
        var savedMap = LiveWorldReplica.ReadMap(path.SavePath);
        var baseline = StationProgressXml.Project(StationProgressXml.Location(savedMap, map.CurrentLocationIndex));
        var currentOutpost = Level.Loaded!.StartOutpost;
        var module = currentOutpost.OutpostModules.Last();
        var geometry = module.PositionRelativeToSub;
        int hallways = module.HallwayEntities.Count;
        module.TemporaryMoveOffset = new Vector2(64, 0);
        if (!location.TryForceRawName("BaroHub Saved Station")) { throw new InvalidOperationException("Could not rename the probe station."); }
        using var capture = new NativeStationCapture();
        var live = capture.Capture(map, currentOutpost);
        var session = GameMain.GameSession!;
        var campaign = (MultiPlayerCampaign)session.Campaign!;
        var previousPath = session.DataPath;
        var saveId = campaign.LastSaveID;
        string recoveryPath = Path.Combine(output, "isolated-hosted-checkpoint.save");
        NativeRoundCheckpoint.SaveVacatedStation(session, recoveryPath, live);
        if (campaign.LastSaveID != saveId || session.DataPath.SavePath != previousPath.SavePath ||
            session.DataPath.LoadPath != previousPath.LoadPath || !File.Exists(recoveryPath))
        {
            throw new InvalidOperationException("Writing an isolated station checkpoint changed the live download save.");
        }
        if (module.TemporaryMoveOffset != new Vector2(64, 0) || module.PositionRelativeToSub != geometry ||
            module.HallwayEntities.Count != hallways || live.Element(StationProgressXml.ModuleMoves) is null)
        {
            throw new InvalidOperationException("Saving pending moves changed the live station geometry.");
        }
        NativeStationCapture.Write(Path.Combine(output, "live-station.xml"), map.Seed, map.WorldStepCount, true, baseline, live);
        module.TemporaryMoveOffset = Vector2.Zero;
        NativeStationCapture.RestorePendingMoves(currentOutpost, live);
        if (module.TemporaryMoveOffset != new Vector2(64, 0)) { throw new InvalidOperationException("The saved move was not restored."); }
        module.TemporaryMoveOffset = Vector2.Zero;
    }

    private static StationHullSwap SwapApprovedHull(Master master, Guid city, string requester, string owner,
        string outgoingId, string incomingId, GameSession session, Submarine outgoing, SubmarineInfo parked,
        DockingPort berth)
    {
        Guid id = Guid.NewGuid();
        master.RequestSubmarineSwap(id, city, requester, outgoingId, incomingId);
        master.RespondToSubmarineSwap(id, owner, approve: true);
        var result = StationHullSwitcher.Swap(session, outgoing, parked, berth);
        master.ApplySubmarineSwap(id, city, $"{outgoingId}-{id:N}");
        return result;
    }

    private static void AddStoredMarker(Submarine sub, string identifier, float condition)
    {
        var prefab = ItemPrefab.Prefabs.Single(prefab => prefab.Identifier.Value == identifier);
        var containers = sub.GetItems(alsoFromConnectedSubs: false)
            .Select(item => item.GetComponent<ItemContainer>()).OfType<ItemContainer>().ToArray();
        var marker = new Item(prefab, Vector2.Zero, sub) { Condition = condition };
        if (!containers.Any(container => container.Inventory.TryPutItem(marker, user: null, createNetworkEvent: false)))
        {
            throw new InvalidOperationException($"The test hull cannot store {identifier}.");
        }
    }

    private static void RequireMarker(Submarine sub, string identifier, float condition, bool expected)
    {
        bool found = sub.GetItems(alsoFromConnectedSubs: false).Any(item =>
            item.ParentInventory is not null && item.Prefab.Identifier.Value == identifier &&
            Math.Abs(item.Condition - condition) < 0.1f);
        if (found != expected)
        {
            throw new InvalidOperationException($"Stored item {identifier} did not remain with its own hull.");
        }
    }
}
