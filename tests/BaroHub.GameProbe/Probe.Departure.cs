using Barotrauma;
using BaroHub.GameIntegration;
using Microsoft.Xna.Framework;

namespace BaroHub.GameProbe;

public sealed partial class Probe
{
    private static object VerifyRoundCheckpoints(GameSession session, string output)
    {
        var outbound = Submarine.MainSub ?? throw new InvalidOperationException("No submarine at the station berth.");
        var city = session.Map!.CurrentLocationIndex;
        var seed = Level.Loaded!.Seed;
        var map = session.Map;
        var origin = map.CurrentLocation;
        var existing = origin.AvailableMissions.ToArray();
        var (destination, selectedMission) = AddDepartureMission(map, outbound);
        int destinationIndex = map.Locations.IndexOf(destination);
        string? missionCheckpoint = NativeDepartureMissions.Capture(map, destination, [selectedMission]);
        origin.SetAvailableMissions(existing);
        string residentSeed = Path.Combine(output, "resident-seed.sub");
        NativeRoundCheckpoint.SaveVoyageHull(outbound, residentSeed);
        using var residentInfo = NativeLiveHull.ReadArchive(File.ReadAllBytes(residentSeed));
        var (residentId, residentOffset) = NativeLiveHull.Allocate(residentInfo);
        var resident = NativeLiveHull.Load(residentInfo, residentId, residentOffset, outbound.WorldPosition + new Vector2(5_000, 0), false);
        AddStoredMarker(resident, "screwdriver", 43);
        string residentArchive = Path.Combine(output, "resident-station.sub");
        NativeRoundCheckpoint.SaveVoyageHull(resident, residentArchive);
        AddStoredMarker(outbound, "crowbar", 49);
        string vessel = Path.Combine(output, "departing.sub");
        string station = Path.Combine(output, "vacated-station.save");
        var originalHull = outbound.Info;
        NativeRoundCheckpoint.SaveVoyageHull(outbound, vessel);
        NativeRoundCheckpoint.SaveVacatedStation(session, station);
        string retainedStation = Path.Combine(output, "retained-hull-station.save");
        NativeRoundCheckpoint.SaveStationWithHull(session, retainedStation, residentArchive);
        if (!session.IsRunning || Submarine.MainSub != outbound || outbound.Info != originalHull ||
            session.SubmarineInfo.Name == NativeRoundCheckpoint.EmptyBerthName)
        {
            throw new InvalidOperationException("Checkpointing changed the live station before the restart.");
        }

        SaveUtil.LoadGame(CampaignDataPath.CreateRegular(station));
        var reopened = GameMain.GameSession ?? throw new InvalidOperationException("Could not reopen the station.");
        reopened.StartRound(reopened.Map!.CurrentLocation.LevelData);
        if (Level.Loaded?.StartOutpost is null || Level.Loaded.Seed != seed || reopened.Map.CurrentLocationIndex != city ||
            Submarine.MainSub is not { } berth || berth.Info.Name != NativeRoundCheckpoint.EmptyBerthName || berth.Info.IsPlayer)
        {
            throw new InvalidOperationException("The restarted station did not load an empty berth at the same outpost.");
        }
        RequireMarker(berth, "crowbar", 49, false);

        var newMap = reopened.Map;
        newMap.SelectLocation(destinationIndex);
        if (newMap.CurrentLocation.AvailableMissions.Any(mission => mission.Prefab.Identifier.Value == selectedMission &&
            mission.Locations[1] == newMap.SelectedLocation))
        {
            throw new InvalidOperationException("The test mission leaked into the reopened station.");
        }
        NativeDepartureMissions.Select(newMap, newMap.SelectedLocation!, [selectedMission], missionCheckpoint);
        NativeRoundCheckpoint.SelectVoyageHull(reopened, vessel);
        var connection = newMap.SelectedConnection ?? throw new InvalidOperationException("The voyage lost its route.");
        reopened.StartRound(connection.LevelData, mirrorLevel: connection.Locations[0] != newMap.CurrentLocation);
        var voyage = Submarine.MainSub ?? throw new InvalidOperationException("The voyage did not load its saved hull.");
        RequireMarker(voyage, "crowbar", 49, true);
        if (!voyage.Info.IsPlayer || Level.Loaded?.Type != LevelData.LevelType.LocationConnection)
        {
            throw new InvalidOperationException("The departing submarine did not enter a voyage level.");
        }
        if (!reopened.Missions.Any(mission => mission.Prefab.Identifier.Value == selectedMission))
        {
            throw new InvalidOperationException("The selected mission was not running in the voyage.");
        }
        NativeRoundCheckpoint.SelectEmptyBerth(reopened, Path.Combine(output, "destination.save"));
        if (!File.Exists(reopened.SubmarineInfo.FilePath) || reopened.SubmarineInfo.MD5Hash is null)
        {
            throw new InvalidOperationException("A newly opened station cannot send its empty berth hash to players.");
        }
        SaveUtil.LoadGame(CampaignDataPath.CreateRegular(retainedStation));
        var retained = GameMain.GameSession;
        retained.StartRound(retained.Map!.CurrentLocation.LevelData);
        var retainedHull = Submarine.MainSub ?? throw new InvalidOperationException("The resident hull did not reload.");
        RequireMarker(retainedHull, "screwdriver", 43, true);
        RequireMarker(retainedHull, "crowbar", 49, false);
        if (Level.Loaded?.StartOutpost is not { } dock || !retainedHull.DockedTo.Contains(dock) ||
            retained.Map.CurrentLocationIndex != city)
        {
            throw new InvalidOperationException("The split station did not retain and dock the other submarine.");
        }
        return new { restartedCity = city, emptyBerth = true, advertisedBerth = true, retainedCargoCondition = 49, selectedMission, missionCheckpoint,
            route = $"{city}>{destinationIndex}", retainedOtherHull = true };
    }

    private static void SaveCrewPlaytestFixture(Map map, string output)
    {
        var origin = map.CurrentLocation;
        if (Level.Loaded is not null || origin.Type.Identifier.Value == "playeroutpost")
        {
            throw new InvalidOperationException("The playtest fixture requires an unclaimed starting outpost and no loaded round.");
        }
        var existing = origin.AvailableMissions.ToArray();
        AddDepartureMission(map, sub: null);
        var path = CampaignDataPath.CreateRegular(Path.Combine(output, "crew-playtest.save"));
        SaveUtil.SaveGame(path);
        origin.SetAvailableMissions(existing);
        var saved = SaveUtil.DecompressSaveAndLoadGameSessionDoc(path.SavePath);
        if (saved is null || saved.Descendants("PersistentOutpostData").SelectMany(element => element.Attributes())
            .Any(attribute => attribute.Name.LocalName.Equals("IsPlayerOwned", StringComparison.OrdinalIgnoreCase) &&
                bool.TryParse(attribute.Value, out bool owned) && owned))
        {
            throw new InvalidOperationException("The saved playtest fixture has an invalid or player-owned outpost.");
        }
    }

    private static (Location Destination, string Mission) AddDepartureMission(Map map, Submarine? sub)
    {
        var origin = map.CurrentLocation;
        var route = origin.Connections.Where(connection => !connection.Locked && connection.OtherLocation(origin).HasOutpost())
            .OrderBy(connection => map.Locations.IndexOf(connection.OtherLocation(origin)).ToString(System.Globalization.CultureInfo.InvariantCulture),
                StringComparer.Ordinal).First();
        var destination = route.OtherLocation(origin);
        var prefab = new[] { "killhammerhead", "killmoloch" }.Select(id =>
            MissionPrefab.Prefabs.Single(candidate => candidate.Identifier.Value == id))
            .First(candidate => !origin.AvailableMissions.Any(mission => mission.Prefab == candidate && mission.Locations[1] == destination));
        origin.AddMission(prefab.Instantiate([origin, destination], sub));
        return (destination, prefab.Identifier.Value);
    }
}
