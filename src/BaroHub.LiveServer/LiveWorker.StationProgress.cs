using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Networking;
using BaroHub.GameIntegration;
using HarmonyLib;

namespace BaroHub.LiveServer;

internal sealed partial class LiveWorker
{
    private sealed record StationPublication(Guid Command, string File, XElement Snapshot, bool Discovered,
        string? ResearchOwner, XElement? Research, Task Write);

    private static LiveWorker? stationWorker;
    private NativeStationCapture? stationCapture;
    private StationPublication? stationPublication;
    private XElement? stationBaseline;
    private XElement? stationView;
    private string? stationCity;
    private string? stationRoundType;
    private string? stationRoundFaction;
    private string? pendingClaimant;
    private bool stationDiscovered;
    private long nextStationCapture;
    private string? stationSaveError;
    private string? savedStationAtQuit;
    private readonly Dictionary<(string City, string Owner), long> researchSelections = [];

    private void InstallStationSaves()
    {
        stationCapture = new NativeStationCapture();
        stationWorker = this;
        patches.Patch(AccessTools.Method(typeof(CampaignMode), nameof(CampaignMode.SaveAndReloadLevel)),
            prefix: new HarmonyMethod(typeof(LiveWorker), nameof(AllowStationReload)),
            postfix: new HarmonyMethod(typeof(LiveWorker), nameof(TrackStationReload)));
        patches.Patch(AccessTools.DeclaredMethod(NativeStationCapture.RequireDlcType("SetOutpostOwnershipAction"), "Update"),
            postfix: new HarmonyMethod(typeof(LiveWorker), nameof(TrackStationClaim)));
        patches.Patch(AccessTools.DeclaredMethod(NativeStationCapture.RequireDlcType("OutpostBuilder"), "AllowedToManageOutpost"),
            postfix: new HarmonyMethod(typeof(LiveWorker), nameof(CheckStationOwner)));
        patches.Patch(AccessTools.Method(typeof(GameServer), "SaveAndQuitRound"),
            prefix: new HarmonyMethod(typeof(LiveWorker), nameof(DetectStationSave)),
            postfix: new HarmonyMethod(typeof(LiveWorker), nameof(TrackStationSave)));
    }

    private void PublishSavedStationAtQuit()
    {
        if (savedStationAtQuit is not { } path) { return; }
        var state = LocalWorkerLink.ReadWorld(statePath);
        if (WriteStationProgress(state, state.Workers[options.WorkerId], force: true, savedRound: path))
        {
            savedStationAtQuit = null;
        }
    }

    private bool ReloadEmptyStationAfterTypeChange(Campaign state, Worker worker, string[] players)
    {
        if (worker.CityId is not { } city || stationCity != city || state.Cities[city].LocationType is not { } publishedType) { return false; }
        string? publishedFaction = state.Cities[city].Faction;
        var location = campaign.Map.CurrentLocation;
        if (location.Type.Identifier == publishedType.ToIdentifier() && location.Faction?.Prefab.Identifier.Value == publishedFaction)
        {
            stationRoundType = publishedType;
            stationRoundFaction = publishedFaction;
            return false;
        }
        if ((stationRoundType == publishedType && stationRoundFaction == publishedFaction) || players.Length != 0 ||
            stationPublication is not null || stationSaveError is not null || crewDeparture is not null ||
            state.Players.Values.Any(player => player.WorkerId == worker.Id && player.IsLoaded) || Submarine.MainSub is not { } submarine)
        {
            return false;
        }

        session.EndRound("", CampaignMode.TransitionType.SaveAndReturnToSameLocation, endMissions: false);
        session.SubmarineInfo = new SubmarineInfo(submarine);
        GameMain.Server.EndGame(CampaignMode.TransitionType.SaveAndReturnToSameLocation, wasSaved: true);
        stationCity = null;
        stationView = null;
        pendingClaimant = null;
        if (worldRevision == state.WorldRevision) { worldRevision = -1; }
        ApplyWorld(state);
        campaign.Map.SelectLocation(-1);
        SaveUtil.SaveGame(session.DataPath, isSavingOnLoading: true);
        GameMain.NetLobbyScreen.SelectedModeIdentifier = GameModePreset.MultiPlayerCampaign.Identifier;
        GameMain.NetLobbyScreen.SelectedSub = session.SubmarineInfo;
        StartAssignedRound(campaign.Map);
        Console.WriteLine($"Reloaded empty station {city} as {publishedType} at master revision {worldRevision}.");
        return true;
    }

    private static void DetectStationSave(out DateTime? __state)
    {
        __state = stationWorker is { stationCity: not null } worker && Level.Loaded?.Type == LevelData.LevelType.Outpost
            ? File.GetLastWriteTimeUtc(worker.session.DataPath.SavePath) : null;
    }

    private static void TrackStationSave(DateTime? __state)
    {
        if (__state is DateTime prior && stationWorker is { } worker &&
            File.GetLastWriteTimeUtc(worker.session.DataPath.SavePath) != prior)
        {
            worker.savedStationAtQuit = worker.session.DataPath.SavePath;
        }
    }

    private void TrackStation(Campaign state, Worker worker, string nativeCheckpoint)
    {
        if (worker.CityId is not { } city || Level.Loaded is not { Type: LevelData.LevelType.Outpost, StartOutpost: { } outpost } ||
            campaign.Map.CurrentLocationIndex != Index(city) || stationCity == city) { return; }
        var map = LiveWorldReplica.ReadMap(nativeCheckpoint);
        stationBaseline = StationProgressXml.Project(StationProgressXml.Location(map, Index(city)));
        stationRoundType = (string?)stationBaseline.Attribute("type");
        stationRoundFaction = (string?)stationBaseline.Attribute("Faction");
        if (state.Cities[city].StationProgressCheckpoint is { } file && file.EndsWith(".xml", StringComparison.Ordinal))
        {
            var latest = XElement.Load(NativeRoundCheckpoint.Resolve(Path.Combine(world, "stations"), file, ".xml"));
            if (latest.Element("location")?.Element(StationProgressXml.ModuleMoves) is { } moves)
            {
                stationBaseline.Add(new XElement(moves));
                NativeStationCapture.RestorePendingMoves(outpost, stationBaseline);
            }
        }
        stationCity = city;
        stationDiscovered = (((string?)map.Element("discovered")?.Attribute("indices")) ?? "").Split(',').Contains(city);
        stationView = null;
        stationSaveError = null;
        nextStationCapture = 0;
    }

    private bool WriteStationProgress(Campaign state, Worker worker, bool force = false, string? savedRound = null,
        bool acknowledgeOnly = false)
    {
        if (stationCapture is null || worker.CityId is not { } city || stationCity != city || stationBaseline is null) { return true; }
        if (stationPublication is { } pending)
        {
            if (!pending.Write.IsCompleted) { return false; }
            try { pending.Write.GetAwaiter().GetResult(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                stationPublication = null;
                stationSaveError = error.Message;
                Console.Error.WriteLine($"Station {city} checkpoint could not be published: {error.Message}");
                nextStationCapture = Environment.TickCount64 + 15_000;
                return false;
            }
            if (link.Receive(pending.Command) is not { } receipt) { return false; }
            stationPublication = null;
            if (!receipt.Accepted)
            {
                stationSaveError = receipt.Error ?? "Master rejected the save.";
                Console.Error.WriteLine($"Station {city} checkpoint {pending.File} is retained locally: {stationSaveError}");
                nextStationCapture = Environment.TickCount64 + 15_000;
                return false;
            }
            stationBaseline = pending.Snapshot;
            if (pending.ResearchOwner is { } savedOwner && pending.Research is { } savedResearch)
            {
                playerResearch?.Acknowledge(savedOwner, savedResearch);
                if (playerResearch?.Pending(savedOwner) is null) { researchSelections.Remove((city, savedOwner)); }
            }
            stationDiscovered = pending.Discovered;
            stationSaveError = null;
            state = LocalWorkerLink.ReadWorld(statePath);
            if (state.Cities[city].OwnerId is not null) { pendingClaimant = null; }
        }
        if (acknowledgeOnly) { return stationSaveError is null; }
        if (Environment.TickCount64 < nextStationCapture && (!force || stationSaveError is not null))
        {
            return stationSaveError is null;
        }
        nextStationCapture = Environment.TickCount64 + 15_000;
        XElement snapshot;
        if (savedRound is not null)
        {
            // The stock end-round save includes deaths, taken items and the final layout after applying queued moves.
            var savedMap = LiveWorldReplica.ReadMap(savedRound);
            if ((int?)savedMap.Attribute("currentlocation") != Index(city))
            {
                throw new InvalidDataException("The native save belongs to a different station.");
            }
            snapshot = StationProgressXml.Project(StationProgressXml.Location(savedMap, Index(city)));
        }
        else if (Level.Loaded is { Type: LevelData.LevelType.Outpost, StartOutpost: { } outpost } &&
            campaign.Map.CurrentLocationIndex == Index(city))
        {
            snapshot = stationCapture.Capture(campaign.Map, outpost);
        }
        else { return true; }
        stationView = snapshot;
        bool discovered = stationDiscovered || state.Players.Values.Any(player => player.WorkerId == worker.Id && player.IsLoaded);
        bool owned = StationProgressXml.IsOwned(snapshot);
        var authority = state.Cities[city];
        string? researchOwner = owned ? authority.OwnerId : null;
        var research = researchOwner is null ? null : playerResearch?.Pending(researchOwner);
        long selectedAt = researchOwner is null ? worldRevision : researchSelections.GetValueOrDefault((city, researchOwner), worldRevision);
        if (owned && research is null)
        {
            // A selection made just before a gift still belongs to the previous owner.
            foreach (var (key, revision) in researchSelections.Where(pair => pair.Key.City == city && pair.Key.Owner != researchOwner).ToArray())
            {
                if (!state.AssetGifts.Values.Any(gift => gift.Kind == AssetKind.Station && gift.AssetId == city &&
                    gift.Owner == key.Owner && gift.StationRevision > revision)) { continue; }
                research = playerResearch?.Pending(key.Owner);
                if (research is null) { researchSelections.Remove(key); continue; }
                researchOwner = key.Owner;
                selectedAt = revision;
                break;
            }
        }
        if (research is null && stationDiscovered == discovered && XNode.DeepEquals(stationBaseline, snapshot)) { return true; }
        string name = $"{Guid.NewGuid():N}.xml";
        Guid command = Guid.NewGuid();
        string seed = campaign.Map.Seed;
        long shift = campaign.Map.WorldStepCount;
        var baseline = new XElement(stationBaseline);
        var savedSnapshot = new XElement(snapshot);
        var researchUpdate = research is { } change
            ? new XElement("playerResearch", new XAttribute("owner", researchOwner!), new XAttribute("selectedAtRevision", selectedAt),
                new XElement("baseline", change.Baseline), new XElement(change.Proposed)) : null;
        var request = new WorkerCommand(command, WorkerAction.PublishStationProgress, worker.Id, Location: city,
            WorldRevision: worldRevision, StationCheckpoint: name, PreviousStationProgress: authority.StationProgressCheckpoint,
            Player: authority.OwnerId is null && owned ? pendingClaimant : null,
            StationOwnershipLost: authority.OwnerId is not null && !owned, BootGeneration: bootGeneration);
        var write = Task.Run(() =>
        {
            string path = Path.Combine(Directory.CreateDirectory(Path.Combine(world, "stations")).FullName, name);
            NativeStationCapture.Write(path, seed, shift, discovered, baseline, savedSnapshot, researchUpdate);
            link.Send(request);
        });
        stationPublication = new StationPublication(command, name, snapshot, discovered, researchOwner, research?.Proposed, write);
        return false;
    }

    private static bool AllowStationReload() => stationWorker is { } worker && worker.roundMoveRequest is null &&
        worker.nativeRoundMove is null && worker.crewDeparture is null && worker.submarineSwap is null &&
        Level.Loaded?.Type == LevelData.LevelType.Outpost;

    private static void TrackStationReload()
    {
        if (stationWorker is { nativeRoundMove: null, roundMoveRequest: null, crewDeparture: null } worker && Level.Loaded is { } level &&
            CoroutineManager.IsCoroutineRunning("LevelTransition"))
        {
            worker.nativeRoundMove = new NativeRoundMove(Guid.Empty, level.LevelData, worker.campaign.RoundID,
                Environment.TickCount64 + 90_000, StationSave: worker.stationCity);
        }
    }

    private static void TrackStationClaim(object __instance)
    {
        if (stationWorker is not { stationCity: { } city } worker || worker.pendingClaimant is not null ||
            Level.Loaded is not { Type: LevelData.LevelType.Outpost } || worker.campaign.Map.CurrentLocationIndex != Index(city)) { return; }
        var state = LocalWorkerLink.ReadWorld(worker.statePath);
        if (state.Cities[city].OwnerId is not null) { return; }
        var dataType = NativeStationCapture.RequireDlcType("PersistentOutpostData");
        var data = AccessTools.Method(dataType, "GetPersistentOutpostData").Invoke(null, [worker.campaign.Map.CurrentLocation]);
        if (dataType.GetProperty("IsPlayerOwned")?.GetValue(data) is not true) { return; }
        var players = GameMain.Server.ConnectedClients.Where(client => client.InGame && client.Character is { IsDead: false } &&
            AccountKey(client) is { } id && state.Players.TryGetValue(id, out var player) && player.IsLoaded &&
            player.WorkerId == worker.options.WorkerId).ToArray();
        var parent = AccessTools.Property(__instance.GetType(), "ParentEvent")?.GetValue(__instance) as ScriptedEvent;
        var targets = parent?.GetTargets("triggerer_player".ToIdentifier()).OfType<Character>().ToHashSet();
        var identified = targets is null ? [] : players.Where(client => targets.Contains(client.Character)).ToArray();
        var claimant = identified.Length == 1 ? identified[0] : players.Length == 1 ? players[0] : null;
        if (claimant is not null)
        {
            worker.pendingClaimant = AccountKey(claimant);
            worker.nextStationCapture = 0;
        }
    }

    private static void CheckStationOwner(Barotrauma.Networking.Client client, ref bool __result)
    {
        if (stationWorker is not { stationCity: { } city } worker) { return; }
        var state = LocalWorkerLink.ReadWorld(worker.statePath);
        string? owner = state.Cities[city].OwnerId ?? worker.pendingClaimant;
        if (owner is not null)
        {
            __result = client is { InGame: true, NeedsMidRoundSync: false } && AccountKey(client) is { } account &&
                state.Players.TryGetValue(account, out var player) && player.WorkerId == worker.options.WorkerId && player.IsLoaded &&
                player.Reconnect is null && (account == worker.pendingClaimant || state.CanManageStation(account, state.Cities[city]));
        }
    }
}
