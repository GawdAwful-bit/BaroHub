using System.Globalization;
using System.Xml.Linq;
using BaroHub.GameIntegration;
using Barotrauma;

namespace BaroHub.GameProbe;

public sealed partial class Probe
{
    private static void VerifyStationProgress(string masterState, string resultPath)
    {
        VerifyIndependentStationEdits();
        VerifySparseStationStock();
        VerifyTemporaryStationEffects();
        string output = Path.GetDirectoryName(resultPath)!;
        string checkpoints = Path.Combine(output, "native-checkpoints");
        string stations = Directory.CreateDirectory(Path.Combine(output, "station-publications")).FullName;
        string filename = $"{Guid.NewGuid():N}.save";
        string source = Path.Combine(stations, filename);
        File.Copy(Path.Combine(output, "claimed-station.save"), source);
        var sourceMap = SavedMap(source);
        int index = (int)sourceMap.Attribute("currentlocation")!;
        string cityId = index.ToString(CultureInfo.InvariantCulture);
        var sourceStation = StationData(sourceMap, index);
        var entities = sourceStation.Element("Outpost")
            ?? throw new InvalidOperationException("The station fixture has no saved layout.");
        var original = LocalWorkerLink.ReadWorld(masterState);
        var simulation = new NativeWorldSimulation(checkpoints, stations);
        string initial = simulation.GetCheckpointPath(original.NativeCheckpoint!);
        var before = SavedMap(initial);
        var clock = new ProbeClock();
        using var master = new Master(Path.Combine(output, "station-publication.json"), clock, simulation, () => new Campaign
        {
            Shift = original.Shift,
            NativeCheckpoint = original.NativeCheckpoint,
            Cities = { [cityId] = new City(cityId) }
        });
        Guid station = master.OpenCity(cityId).Id;
        master.AcceptWorkerPresence(station, 0, ["fixture-owner"]);
        master.RecordStationClaim(station, cityId, "fixture-owner");
        long claimRevision = master.Snapshot().WorldRevision;
        master.AcceptWorkerPresence(station, claimRevision, ["fixture-owner"]);
        master.PublishStationProgress(station, claimRevision, filename);
        var committed = master.Snapshot();
        var reloaded = SavedMap(simulation.GetCheckpointPath(committed.NativeCheckpoint!));
        if (committed.Shift != original.Shift || committed.WorldRevision != claimRevision + 1 ||
            committed.Cities[cityId].StationProgressCheckpoint != filename || committed.NativeCheckpoint == original.NativeCheckpoint ||
            !XNode.DeepEquals(StationData(reloaded, index).Element("Outpost"), entities) ||
            !XNode.DeepEquals(StationData(SavedMap(initial), index), StationData(before, index)))
        {
            throw new InvalidOperationException("The master did not durably publish the station layout at the current shift.");
        }
        foreach (var location in before.Elements("location").Where(location => (int?)location.Attribute("i") != index))
        {
            int other = (int)location.Attribute("i")!;
            if (!XNode.DeepEquals(StationData(before, other), StationData(reloaded, other)))
            {
                throw new InvalidOperationException("Station publication changed another outpost.");
            }
        }
        var replicaSession = GameMain.GameSession!;
        var replicaMap = replicaSession.Map!;
        int previousLocationIndex = replicaMap.CurrentLocationIndex;
        var otherOutposts = before.Elements("location").Select(location => (int)location.Attribute("i")!)
            .Where(other => other != index && replicaMap.Locations[other].HasOutpost()).Take(2).ToArray();
        replicaMap.SetLocation(otherOutposts[0]);
        LiveWorldReplica.Apply(replicaSession, initial, original.Shift);
        var persistentType = NativeStationCapture.RequireDlcType("PersistentOutpostData");
        var getOutpost = persistentType.GetMethod("GetPersistentOutpostData")!;
        var unchangedOutpost = getOutpost.Invoke(null, [replicaMap.Locations[otherOutposts[1]]]);
        var changedBefore = getOutpost.Invoke(null, [replicaMap.Locations[index]]);
        LiveWorldReplica.Apply(replicaSession, simulation.GetCheckpointPath(committed.NativeCheckpoint!), committed.Shift,
            previousSavePath: initial);
        var changedAfter = getOutpost.Invoke(null, [replicaMap.Locations[index]]);
        if (!ReferenceEquals(unchangedOutpost, getOutpost.Invoke(null, [replicaMap.Locations[otherOutposts[1]]])) ||
            ReferenceEquals(changedBefore, changedAfter) || persistentType.GetProperty("IsPlayerOwned")!.GetValue(changedAfter) is not true ||
            replicaMap.CurrentLocationIndex != otherOutposts[0])
        {
            throw new InvalidOperationException("The same-shift replica did not preserve unchanged remote outposts and load the changed station.");
        }
        replicaMap.SetLocation(previousLocationIndex);
        int shipAge = FindShipment(GameMain.GameSession!.Map!).WorldStepsSinceUnlocked;
        master.PublishStationProgress(station, claimRevision, filename);
        if (master.Snapshot().WorldRevision != committed.WorldRevision)
        {
            throw new InvalidOperationException("Replaying the publication changed the world revision.");
        }

        string capture = $"{Guid.NewGuid():N}.xml";
        File.Copy(Path.Combine(output, "live-station.xml"), Path.Combine(stations, capture));
        clock.Now += TimeSpan.FromMinutes(10);
        if (master.AdvanceDueShifts() != 1) { throw new InvalidOperationException("The racing master shift did not run."); }
        var advanced = master.Snapshot();
        master.PublishStationProgress(station, committed.WorldRevision, capture, cityId, previousStationProgress: filename);
        var renamed = master.Snapshot();
        var renamedMap = SavedMap(simulation.GetCheckpointPath(renamed.NativeCheckpoint!));
        var renamedLocation = StationProgressXml.Location(renamedMap, index);
        if ((string?)renamedLocation.Attribute("rawName") != "BaroHub Saved Station" ||
            XElement.Load(Path.Combine(stations, renamed.Cities[cityId].StationProgressCheckpoint!)).Element("location")?
                .Element(StationProgressXml.ModuleMoves) is null || renamed.Shift != advanced.Shift ||
            renamed.Cities[cityId].OwnerId != "fixture-owner")
        {
            throw new InvalidOperationException("The live station edits or the intervening work shift were lost.");
        }
        File.Copy(Path.Combine(output, "station-publication.json"), Path.Combine(output, "station-reload-world.json"));

        var oldLocation = StationProgressXml.Project(renamedLocation);
        var abandoned = new XElement(oldLocation);
        var abandonedType = LocationType.Prefabs.Single(type => type.Identifier == "abandoned".ToIdentifier());
        abandoned.SetAttributeValue("type", abandonedType.Identifier.Value);
        abandoned.SetAttributeValue("Faction", null);
        abandoned.SetAttributeValue("BasePopulation", 0);
        abandoned.Element(StationProgressXml.OutpostData)!.SetAttributeValue("IsPlayerOwned", false);
        abandoned.Element(StationProgressXml.ModuleMoves)?.Remove();
        new Location.KilledCharacter(142).Save(abandoned);
        string abandonedSave = $"{Guid.NewGuid():N}.xml";
        NativeStationCapture.Write(Path.Combine(stations, abandonedSave), (string)renamedMap.Attribute("seed")!, renamed.Shift,
            true, oldLocation, abandoned);
        master.PublishStationProgress(station, renamed.WorldRevision, abandonedSave, cityId,
            previousStationProgress: capture, ownershipLost: true);
        var lost = master.Snapshot();
        var lostLocation = GameMain.GameSession.Map!.Locations[index];
        if (lost.Cities[cityId] is not { OwnerId: null, Faction: null } lostCity ||
            lostCity.LocationType != abandonedType.Identifier.Value ||
            lostLocation.Type != abandonedType || !lostLocation.KilledCharacters.Any(character => character.Identifier == 142))
        {
            throw new InvalidOperationException("The native abandonment, casualties, or ownership change did not survive publication and reload.");
        }
        master.SetRunWhileEmpty(true);
        master.AcceptWorkerPresence(station, lost.WorldRevision, []);
        int previousAge = lostLocation.TimeSinceLastTypeChange;
        clock.Now += TimeSpan.FromMinutes(10);
        if (master.AdvanceDueShifts() != 1 || GameMain.GameSession.Map!.Locations[index].TimeSinceLastTypeChange <= previousAge)
        {
            throw new InvalidOperationException("The headless world did not progress the abandoned station at its anchor.");
        }
        var advancedAbandoned = master.Snapshot();
        var abandonedMap = SavedMap(simulation.GetCheckpointPath(advancedAbandoned.NativeCheckpoint!));
        var previousLocation = StationProgressXml.Project(StationProgressXml.Location(abandonedMap, index));
        var recovering = new XElement(previousLocation);
        var recoveringType = LocationType.Prefabs.Single(type => type.Identifier == "tormsdale_saved".ToIdentifier());
        int repopulation = Array.FindIndex(recoveringType.CanChangeTo.ToArray(), change => change.ChangeToType == "city".ToIdentifier());
        if (repopulation < 0) { throw new InvalidOperationException("The DLC fixture has no native repopulation rule."); }
        recovering.SetAttributeValue("type", recoveringType.Identifier.Value);
        recovering.SetAttributeValue("Faction", "separatists");
        recovering.Elements("pendinglocationtypechange").Remove();
        recovering.Add(new XElement("pendinglocationtypechange", new XAttribute("index", repopulation), new XAttribute("timer", 1)));
        string recoverySave = $"{Guid.NewGuid():N}.xml";
        NativeStationCapture.Write(Path.Combine(stations, recoverySave), (string)abandonedMap.Attribute("seed")!,
            advancedAbandoned.Shift, true, previousLocation, recovering);
        master.PublishStationProgress(station, advancedAbandoned.WorldRevision, recoverySave, cityId,
            previousStationProgress: abandonedSave);
        if (GameMain.GameSession.Map!.Locations[index].PendingLocationTypeChange is not { delay: 1 })
        {
            throw new InvalidOperationException("A pending native station transition did not survive checkpoint reload.");
        }
        clock.Now += TimeSpan.FromMinutes(10);
        if (master.AdvanceDueShifts() != 1 || !string.Equals(master.Snapshot().Cities[cityId].LocationType, "city",
            StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The headless authority failed to finish the native repopulation rule.");
        }
        var final = master.Snapshot();
        Write(resultPath, new { passed = true, city = index, final.WorldRevision, final.Shift, shipAge,
            retainedLayout = true, otherOutpostsUnchanged = true, sameShiftReplica = true, racingShift = true, savedModuleMove = true,
            stationAbandoned = true, casualtiesRetained = true, abandonedStationSimulated = true, nativeRepopulation = true });
    }

    private static void VerifyIndependentStationEdits()
    {
        var baseline = XElement.Parse("""
            <location i="92" type="Outpost"><PersistentOutpostData>
              <ResourceManager><VariableResource identifier="wealth" Amount="10" /></ResourceManager>
              <PendingOutpostModule GapId="17" TimeStepsRemainingToBuild="2" />
            </PersistentOutpostData></location>
            """);
        var master = new XElement(baseline);
        master.Descendants("VariableResource").Single().SetAttributeValue("Amount", 15);
        master.Descendants("PendingOutpostModule").Single().SetAttributeValue("TimeStepsRemainingToBuild", 1);
        var live = new XElement(baseline);
        live.Descendants("VariableResource").Single().SetAttributeValue("Amount", 8);
        live.SetAttributeValue("rawName", "Live rename");
        StationProgressXml.Merge(master, baseline, live, owned: false);
        if ((int?)master.Descendants("VariableResource").Single().Attribute("Amount") != 13 ||
            (int?)master.Descendants("PendingOutpostModule").Single().Attribute("TimeStepsRemainingToBuild") != 1 ||
            (string?)master.Attribute("rawName") != "Live rename")
        {
            throw new InvalidOperationException("The station merge discarded a live resource edit or master work shift.");
        }
    }

    private static void VerifyTemporaryStationEffects()
    {
        var baseline = XElement.Parse("""
            <location i="92" type="Outpost"><PersistentOutpostData><ResourceManager>
              <VariableResource identifier="happiness">
                <TemporaryEffect value="3" op="Subtract" duration="5" timer="4" />
                <TemporaryEffect value="3" op="Subtract" duration="5" timer="0" />
              </VariableResource>
            </ResourceManager></PersistentOutpostData></location>
            """);
        var master = new XElement(baseline);
        master.Descendants("TemporaryEffect").First().Remove();
        master.Descendants("TemporaryEffect").Single().SetAttributeValue("timer", 1);
        var live = new XElement(baseline);
        live.Descendants("VariableResource").Single().Add(
            new XElement(live.Descendants("TemporaryEffect").Last()), new XElement(live.Descendants("TemporaryEffect").Last()));
        StationProgressXml.Merge(master, baseline, live, owned: false);
        if (!master.Descendants("TemporaryEffect").Select(effect => (int)effect.Attribute("timer")!).SequenceEqual([1, 0, 0]))
        {
            throw new InvalidOperationException("The station merge lost new casualty effects or restored an expired effect.");
        }
    }

    private static void VerifySparseStationStock()
    {
        var baseline = Stock("""
            <AccumulatedItem identifier="fungus" amount="1" />
            <AccumulatedItem identifier="algae" amount="2" />
            """);
        var master = Stock("""
            <AccumulatedItem identifier="greens" amount="1" />
            <AccumulatedItem identifier="algae" amount="3" />
            """);
        var live = Stock("""
            <AccumulatedItem identifier="greens" amount="0" />
            <AccumulatedItem identifier="fungus" amount="2" />
            """);

        StationProgressXml.Merge(master, baseline, live, owned: false);
        var stock = master.Descendants("AccumulatedItem").ToDictionary(item => (string)item.Attribute("identifier")!,
            item => (int)item.Attribute("amount")!);
        if (stock.Count != 3 || stock.GetValueOrDefault("greens") != 1 || stock.GetValueOrDefault("fungus") != 1 ||
            stock.GetValueOrDefault("algae") != 1)
        {
            throw new InvalidOperationException("Sparse station stock lost a delivery or replayed a work shift's stock changes.");
        }

        static XElement Stock(string rows) => XElement.Parse($"""
            <location i="92"><PersistentOutpostData><ResourceManager><ItemResource identifier="rawplant">
              {rows}
            </ItemResource></ResourceManager></PersistentOutpostData></location>
            """);
    }

    private static XElement SavedMap(string path) => SaveUtil.DecompressSaveAndLoadGameSessionDoc(path)?
        .Root?.Element("MultiPlayerCampaign")?.Element("map")
        ?? throw new InvalidOperationException("Native checkpoint has no map.");

    private static XElement StationData(XElement map, int city) =>
        map.Elements("location").Single(location => (int?)location.Attribute("i") == city).Element("PersistentOutpostData")
        ?? throw new InvalidOperationException($"Native map location {city} has no Home & Harbor data.");

    private static void VerifyPublishedStationReload(string masterState, string saveRoot, string resultPath)
    {
        string root = Path.GetDirectoryName(masterState)!;
        var state = LocalWorkerLink.ReadWorld(masterState);
        var city = state.Cities.Values.Single();
        var staged = NativeWorkerBootstrap.StageWorld(state, Path.Combine(root, "native-checkpoints"), Path.Combine(saveRoot, "station.save"));
        SaveUtil.LoadGame(CampaignDataPath.CreateRegular(staged.SavePath));
        var session = GameMain.GameSession;
        int index = int.Parse(city.Id, CultureInfo.InvariantCulture);
        session.Map!.SetLocation(index);
        session.StartRound(session.Map.CurrentLocation.LevelData);
        var outpost = Level.Loaded?.StartOutpost ?? throw new InvalidOperationException("The published station did not load a round.");
        var journal = XElement.Load(Path.Combine(root, "station-publications", city.StationProgressCheckpoint!)).Element("location")!;
        NativeStationCapture.RestorePendingMoves(outpost, journal);
        var move = journal.Element(StationProgressXml.ModuleMoves)!.Elements("Module").Single();
        var module = outpost.OutpostModules.Single(module => module.Index == (int)move.Attribute("Index")!);
        if (session.Map.CurrentLocation.DisplayName.Value != "BaroHub Saved Station" || module.TemporaryMoveOffset.X != 64 ||
            session.Map.WorldStepCount != state.Shift)
        {
            throw new InvalidOperationException("The new station worker lost the published name, queued module move, or work shift.");
        }
        RequireMarker(outpost, "scrap", 37, true);
        Write(resultPath, new { passed = true, publishedName = session.Map.CurrentLocation.DisplayName.Value,
            moduleMove = module.TemporaryMoveOffset.X, storedItemCondition = 37, state.Shift });
    }
}
