using Barotrauma;
using System.Globalization;
using System.Xml.Linq;
using HarmonyLib;

namespace BaroHub.GameIntegration;

// The authority calls this on Barotrauma's game thread with no playable level.
public sealed class NativeWorldSimulation(string checkpointDirectory, string? stationDirectory = null)
    : IStationProgressSimulation, INpcEncounterSimulation
{
    private readonly string directory = Directory.CreateDirectory(checkpointDirectory).FullName;
    private readonly int gameThread = Environment.CurrentManagedThreadId;
    private static bool locationProgressPatched;
    private static HashSet<Location>? occupiedStations;
    private static NativePlayerResearch? research;
    private static bool researchInstalled;
    private NativeGeneratorIds? generatorIds;

    public void InitializeHomeAndHarbor(Campaign draft, string worldDirectory)
    {
        if (!AppDomain.CurrentDomain.GetAssemblies().Any(assembly => assembly.GetName().Name == "HomeAndHarborServer")) { return; }
        var campaign = CampaignElement(SaveUtil.DecompressSaveAndLoadGameSessionDoc(GetCheckpointPath(draft.NativeCheckpoint!)));
        var harmony = new Harmony("barohub.world.homeandharbor");
        generatorIds = NativeGeneratorIds.Install(worldDirectory, harmony);
        generatorIds.PublishCheckpointFloor(campaign);
        if (!researchInstalled)
        {
            research = new NativePlayerResearch(harmony);
            researchInstalled = true;
        }
    }

    public void Advance(Campaign draft)
    {
        RequireHeadlessThread();
        if (draft.NativeCheckpoint is not { } checkpoint)
        {
            throw new InvalidOperationException("The world needs an initial native checkpoint.");
        }

        // Always start from the persisted predecessor. A failed master commit may have left
        // a later map in memory, which must never cause the same shift to be applied twice.
        SaveUtil.LoadGame(CampaignDataPath.CreateRegular(GetCheckpointPath(checkpoint)));
        var session = GameMain.GameSession;
        var map = session?.Map;
        if (map is null || session?.Campaign is not { } campaign || map.WorldStepCount != draft.Shift - 1)
        {
            throw new InvalidOperationException("The native checkpoint does not match the preceding master shift.");
        }
        NativeCampaignSettings.RestoreLegacyDefaults(campaign);
        // A headless authority has no crew occupying its save's anchor. The stock map skips
        // location type changes at the current and selected locations.
        int anchor = map.CurrentLocationIndex;
        if (!locationProgressPatched)
        {
            new Harmony("barohub.world.locationprogress").Patch(AccessTools.DeclaredMethod(typeof(Map), "ProgressLocationTypeChanges"),
                prefix: new HarmonyMethod(typeof(NativeWorldSimulation), nameof(AllowLocationTypeChange)));
            locationProgressPatched = true;
        }
        occupiedStations = draft.Players.Values.Where(player => player.IsLoaded)
            .Select(player => draft.Workers[player.WorkerId].CityId).OfType<string>()
            .Select(city => map.Locations[int.Parse(city, CultureInfo.InvariantCulture)]).ToHashSet();
        map.SelectLocation(-1);
        map.SetLocation(-1);
        var identities = NativeNpcTraffic.Bind(map, draft.NpcTraffic);
        try
        {
            if (generatorIds is not null) { research!.BeginAuthority(draft); }
            NativeNpcTraffic.TrackAdvance(identities, draft.NpcEncounterClaims,
                () => map.ProgressWorld(campaign, CampaignMode.TransitionType.None, steps: 1));
            if (generatorIds is not null) { research!.CommitAuthority(); }
        }
        finally
        {
            if (generatorIds is not null) { research!.EndAuthority(); }
            occupiedStations = null;
            map.SetLocation(anchor);
        }
        if (map.WorldStepCount != draft.Shift)
        {
            throw new InvalidOperationException("The native map did not advance one shift.");
        }
        draft.NativeCheckpoint = Capture();
        draft.NpcTraffic = NativeNpcTraffic.Capture(map, identities);
        RefreshStationStatuses(draft, LiveWorldReplica.ReadMap(GetCheckpointPath(draft.NativeCheckpoint)));
    }

    private static bool AllowLocationTypeChange(Location location) => occupiedStations?.Contains(location) != true;

    public string Capture()
    {
        RequireHeadlessThread();
        if (GameMain.GameSession?.Map is null) { throw new InvalidOperationException("No campaign map to checkpoint."); }
        var name = $"world-{Guid.NewGuid():N}.save";
        var path = GetCheckpointPath(name);
        SaveUtil.SaveGame(CampaignDataPath.CreateRegular(path));
        FlushCheckpoint(path);
        return name;
    }

    public void MergeStationProgress(Campaign draft, string cityId, string stationCheckpoint)
    {
        RequireHeadlessThread();
        string prior = GetCheckpointPath(draft.NativeCheckpoint ?? throw new InvalidOperationException("The world has no native checkpoint."));
        int city = int.Parse(cityId, CultureInfo.InvariantCulture);
        string stationRoot = stationDirectory ?? throw new InvalidOperationException("The world has no station checkpoint directory.");
        bool liveSnapshot = stationCheckpoint.EndsWith(".xml", StringComparison.Ordinal);
        string source = NativeRoundCheckpoint.Resolve(stationRoot, stationCheckpoint, liveSnapshot ? ".xml" : ".save");
        var temporary = Directory.CreateTempSubdirectory("barohub-station-");
        try
        {
            SaveUtil.DecompressToDirectory(prior, temporary.FullName);
            string campaignPath = Path.Combine(temporary.FullName, "gamesession.xml");
            var document = XDocument.Load(campaignPath);
            var campaign = CampaignElement(document);
            var map = campaign.Element("map")!;
            bool owned = draft.Cities[cityId].OwnerId is not null;
            if (liveSnapshot)
            {
                var update = XElement.Load(source);
                var baseline = update.Element("baseline")?.Element("location");
                var proposed = update.Element("location");
                if ((string?)update.Attribute("seed") != (string?)map.Attribute("seed") ||
                    (int?)baseline?.Attribute("i") != city || (int?)proposed?.Attribute("i") != city ||
                    (long?)update.Attribute("shift") is not long workerShift || workerShift > draft.Shift)
                {
                    throw new InvalidDataException("The live station snapshot belongs to another campaign, area, or shift.");
                }
                StationProgressXml.Merge(StationProgressXml.Location(map, city), baseline!, proposed!, owned);
                if (update.Element("playerResearch") is { } researchUpdate)
                {
                    string owner = (string?)researchUpdate.Attribute("owner") ?? "";
                    long? selectedAt = (long?)researchUpdate.Attribute("selectedAtRevision");
                    bool selectedBeforeGift = selectedAt is >= 0 && draft.AssetGifts.Values.Any(gift => gift.Kind == AssetKind.Station &&
                        gift.AssetId == cityId && gift.Owner == owner && gift.Status == GiftStatus.Accepted && gift.StationRevision > selectedAt);
                    if (!draft.Players.ContainsKey(owner) || owner != draft.Cities[cityId].OwnerId && !selectedBeforeGift)
                    {
                        throw new InvalidDataException("Research changes require the authenticated station owner.");
                    }
                    var previous = researchUpdate.Element("baseline")?.Element("ResearchManager");
                    var proposal = researchUpdate.Element("ResearchManager");
                    if (previous is null || proposal is null) { throw new InvalidDataException("Research snapshot is incomplete."); }
                    var committed = draft.PlayerResearch.TryGetValue(owner, out string? xml) ? XElement.Parse(xml) : new XElement(previous);
                    draft.PlayerResearch[owner] = ResearchProgressXml.Merge(committed, previous, proposal).ToString(SaveOptions.DisableFormatting);
                }
                if ((bool?)update.Attribute("discovered") == true && map.Element("discovered") is { } discovery)
                {
                    var existing = ((string?)discovery.Attribute("indices") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries);
                    if (!existing.Contains(cityId, StringComparer.Ordinal))
                    {
                        discovery.SetAttributeValue("indices", string.Join(',', existing.Append(cityId)));
                    }
                }
            }
            else
            {
                var proposed = CampaignElement(SaveUtil.DecompressSaveAndLoadGameSessionDoc(source)).Element("map")!;
                MergeOutpost(map, proposed, city, draft.Shift, owned);
            }
            generatorIds?.PublishCheckpointFloor(campaign);
            document.Save(campaignPath);
            RefreshStationStatuses(draft, map, cityId);
            string name = $"world-{Guid.NewGuid():N}.save";
            string merged = GetCheckpointPath(name);
            SaveUtil.CompressDirectory(temporary.FullName, merged);
            FlushCheckpoint(merged);
            SaveUtil.LoadGame(CampaignDataPath.CreateRegular(merged));
            if (GameMain.GameSession?.Map is not { } reloaded || reloaded.WorldStepCount != draft.Shift)
            {
                throw new InvalidOperationException("The authority could not reload the merged station checkpoint.");
            }
            draft.NativeCheckpoint = name;
            draft.NpcTraffic = NativeNpcTraffic.Capture(reloaded, NativeNpcTraffic.Bind(reloaded, draft.NpcTraffic));
        }
        finally { temporary.Delete(recursive: true); }
    }

    public NpcTrafficMap ReadNpcTraffic(Campaign draft)
    {
        RequireHeadlessThread();
        string checkpoint = draft.NativeCheckpoint ?? throw new InvalidDataException("The world has no native checkpoint.");
        SaveUtil.LoadGame(CampaignDataPath.CreateRegular(GetCheckpointPath(checkpoint)));
        if (GameMain.GameSession?.Map is not { } map || map.WorldStepCount != draft.Shift)
        {
            throw new InvalidDataException("The native world does not match the committed shift.");
        }
        return NativeNpcTraffic.Capture(map);
    }

    public void ResolveNpcEncounter(Campaign draft, Guid encounterId, NpcEncounterOutcome outcome)
    {
        RequireHeadlessThread();
        string checkpoint = draft.NativeCheckpoint ?? throw new InvalidDataException("The world has no native checkpoint.");
        SaveUtil.LoadGame(CampaignDataPath.CreateRegular(GetCheckpointPath(checkpoint)));
        if (GameMain.GameSession is not { Map: { } map, Campaign: { } campaign } || map.WorldStepCount != draft.Shift)
        {
            throw new InvalidDataException("The NPC outcome does not match the committed world shift.");
        }
        NativeCampaignSettings.RestoreLegacyDefaults(campaign);
        var identities = NativeNpcTraffic.Bind(map, draft.NpcTraffic);
        var mission = identities.SingleOrDefault(pair => pair.Value == encounterId).Key
            ?? throw new InvalidDataException("The reserved NPC ship is missing from the committed campaign.");
        var remaining = draft.NpcEncounterClaims.Where(pair => pair.Key != encounterId).ToDictionary();
        NativeNpcTraffic.TrackAdvance(identities, remaining, () =>
        {
            if (outcome == NpcEncounterOutcome.Completed)
            {
                if (mission.Prefab.LocationTypeChangeOnCompleted is { } locationChange)
                {
                    AccessTools.Method(typeof(Mission), "ChangeLocationType").Invoke(mission, [locationChange]);
                }
                mission.ApplyActionsOnComplete();
            }
            else if (outcome == NpcEncounterOutcome.Failed) { mission.ApplyActionsOnFailure(); }
            else { throw new ArgumentOutOfRangeException(nameof(outcome)); }
            foreach (var location in map.Locations)
            {
                if (location.AvailableMissions.Contains(mission))
                {
                    location.SetAvailableMissions(location.AvailableMissions.Where(candidate => candidate != mission).ToArray());
                }
            }
        });
        draft.NativeCheckpoint = Capture();
        draft.NpcTraffic = NativeNpcTraffic.Capture(map, identities);
        RefreshStationStatuses(draft, LiveWorldReplica.ReadMap(GetCheckpointPath(draft.NativeCheckpoint)));
    }

    private static void RefreshStationStatuses(Campaign draft, XElement map, string? onlyCity = null)
    {
        var cities = onlyCity is null ? draft.Cities.Keys.ToArray() : [onlyCity];
        var locations = map.Elements("location").ToDictionary(location => (string)location.Attribute("i")!, StringComparer.Ordinal);
        foreach (string id in cities)
        {
            if (!locations.TryGetValue(id, out var location)) { continue; }
            var city = draft.Cities[id];
            draft.Cities[id] = city with
            {
                LocationType = (string?)location.Attribute("type"), Faction = (string?)location.Attribute("Faction"),
                OwnerId = StationProgressXml.IsOwned(location) ? city.OwnerId : null
            };
        }
    }

    private static void MergeOutpost(XElement published, XElement proposed, int city, long shift, bool owned)
    {
        if ((string?)proposed.Attribute("seed") != (string?)published.Attribute("seed") ||
            (int?)proposed.Attribute("currentlocation") != city ||
            (long?)proposed.Attribute("worldstepcount") != shift ||
            (long?)published.Attribute("worldstepcount") != shift)
        {
            throw new InvalidDataException("Station checkpoint does not match its world, city and shift.");
        }

        XElement targetLocation = FindLocation(published, city);
        XElement proposedLocation = FindLocation(proposed, city);
        var progress = proposedLocation.Element("PersistentOutpostData")
            ?? throw new InvalidDataException("Station checkpoint has no Home & Harbor state.");
        bool claimed = progress.Attributes().Any(attribute =>
            attribute.Name.LocalName.Equals("IsPlayerOwned", StringComparison.OrdinalIgnoreCase) &&
            bool.TryParse(attribute.Value, out bool value) && value);
        if (claimed != owned)
        {
            throw new InvalidDataException("The station's DLC ownership disagrees with the authoritative owner.");
        }
        targetLocation.Element("PersistentOutpostData")?.Remove();
        targetLocation.Add(new XElement(progress));
        StationProgressXml.CopyLocationFields(targetLocation, proposedLocation);
    }

    private static XElement CampaignElement(XDocument? document) =>
        document?.Root?.Element("MultiPlayerCampaign") is { } campaign && campaign.Element("map") is not null
            ? campaign : throw new InvalidDataException("Checkpoint has no multiplayer map.");

    private static XElement FindLocation(XElement map, int city) =>
        map.Elements("location").SingleOrDefault(location => (int?)location.Attribute("i") == city)
        ?? throw new InvalidDataException("The station does not exist in the saved map.");

    private static void FlushCheckpoint(string path)
    {
        using var checkpoint = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        if (checkpoint.Length == 0) { throw new IOException("Barotrauma wrote an empty checkpoint."); }
        checkpoint.Flush(flushToDisk: true);
    }

    public string GetCheckpointPath(string filename) => ResolveCheckpoint(directory, filename);

    public static string ResolveCheckpoint(string directory, string filename)
    {
        if (filename != Path.GetFileName(filename) || !filename.StartsWith("world-", StringComparison.Ordinal) ||
            !filename.EndsWith(".save", StringComparison.Ordinal))
        {
            throw new ArgumentException("Invalid native checkpoint name.", nameof(filename));
        }
        return Path.Combine(directory, filename);
    }

    private void RequireHeadlessThread()
    {
        if (Environment.CurrentManagedThreadId != gameThread)
        {
            throw new InvalidOperationException("Native map simulation must run on the game thread.");
        }
        if (Level.Loaded is not null || GameMain.GameSession is { IsRunning: true })
        {
            throw new InvalidOperationException("The world authority cannot advance from a playable level.");
        }
    }
}
