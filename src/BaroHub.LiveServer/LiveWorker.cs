using System.Globalization;
using Barotrauma;
using Barotrauma.Networking;
using BaroHub.GameIntegration;
using HarmonyLib;

namespace BaroHub.LiveServer;

internal sealed partial class LiveWorker : IDisposable
{
    private static readonly Action<GameServer, float> SetEndRoundTimer =
        AccessTools.PropertySetter(typeof(GameServer), nameof(GameServer.EndRoundTimer)).CreateDelegate<Action<GameServer, float>>();
    private readonly ServerOptions options;
    private readonly HandoffNetwork? handoffs;
    private readonly string world;
    private readonly string statePath;
    private readonly string reports;
    private readonly LocalWorkerLink link;
    private readonly Harmony patches = new("barohub.live.worker");
    private readonly NativeInventoryReplication inventoryReplication = new();
    private readonly GameSession session;
    private readonly MultiPlayerCampaign campaign;
    private readonly long bootGeneration;
    private long worldRevision;
    private string appliedCheckpoint;
    private Guid? pulse;
    private string? pulseError;
    private Task<(Guid? Pending, string? Error)>? pulseIo;
    private Task? reportIo;
    private bool publishBootSave;
    private System.Xml.Linq.XElement? stationJoinLayout;
    private readonly VoyageHullCheckpoint[]? recoveringFleet;
    private Guid? stationRestart;
    private LiveCrewControls? crewControls;
    private LiveCrewReputation? crewReputation;

    public LiveWorker(ServerOptions options, HandoffNetwork? handoffs)
    {
        this.options = options;
        this.handoffs = handoffs;
        world = Path.GetFullPath(options.WorldDirectory);
        statePath = Path.Combine(world, "campaign.json");
        reports = Directory.CreateDirectory(Path.Combine(world, "workers")).FullName;
        link = new LocalWorkerLink(world);
        var state = LocalWorkerLink.ReadWorld(statePath);
        var worker = state.Workers[options.WorkerId];
        recoveringFleet = worker.RecoveringFleet ? worker.VoyageFleet : null;
        if (recoveringFleet is { Length: > 0 })
        {
            fleetCharactersToRestore.UnionWith(state.Players.Values.Where(player => player.WorkerId == worker.Id &&
                !string.IsNullOrWhiteSpace(player.Checkpoint)).Select(player => player.Id));
        }
        bootGeneration = worker.BootGeneration;
        if (worker.Status is WorkerStatus.Draining or WorkerStatus.Stopped)
        {
            throw new InvalidOperationException("Cannot start a retired worker.");
        }
        var saveRoot = SaveUtil.GetSaveFolder(SaveUtil.SaveType.Multiplayer);
        var path = Path.Combine(saveRoot, $"worker-{worker.Id:N}-{Guid.NewGuid():N}.save");
        string checkpoints = Path.Combine(world, "checkpoints");
        var staged = NativeWorkerBootstrap.StageWorld(state, checkpoints, path);
        appliedCheckpoint = state.NativeCheckpoint ?? throw new InvalidDataException("Master has no native checkpoint.");
        if (options.RoundRecoverySave is { } recovery)
        {
            if (worker.RouteId is null || worker.StationCheckpoint is not null || worker.BootstrapVessel is not null)
            {
                throw new InvalidOperationException("A saved voyage can only restore an assigned voyage worker.");
            }
            NativeWorkerBootstrap.StageRoundRecovery(recovery, path);
            publishBootSave = true;
        }
        if ((worker.HostedStationCheckpoint ?? worker.StationCheckpoint) is { } stationSave)
        {
            File.Copy(NativeRoundCheckpoint.Resolve(Path.Combine(world, "stations"), stationSave, ".save"),
                path, overwrite: true);
            stationRestart = Guid.ParseExact(Path.GetFileNameWithoutExtension(stationSave), "N");
            foreach (var transfer in state.Transfers.Values.Where(transfer => transfer.Destination == worker.Id &&
                transfer.Status == TransferStatus.Committed))
            {
                foreach (var id in transfer.Players) { attached.Add((transfer.Id, id)); }
            }
        }
        SaveUtil.LoadGame(CampaignDataPath.CreateRegular(staged.SavePath));
        session = GameMain.GameSession ?? throw new InvalidOperationException("Worker could not load the campaign.");
        campaign = session.Campaign as MultiPlayerCampaign ?? throw new InvalidOperationException("Worker needs a multiplayer campaign.");
        NativeCampaignSettings.RestoreLegacyDefaults(campaign);
        var map = campaign.Map;
        string[]? recoveredMissions = null;
        string? recoveredMissionCheckpoint = null;
        if (options.RoundRecoverySave is not null)
        {
            var route = state.Routes[worker.RouteId!];
            if (map.CurrentLocationIndex != Index(route.From) || map.SelectedLocationIndex != Index(route.To))
            {
                throw new InvalidDataException("The recovery save belongs to a different voyage.");
            }
            recoveredMissions = options.RoundRecoveryMissions ?? map.CurrentLocation.SelectedMissions
                .Where(mission => mission.Locations[1] == map.SelectedLocation)
                .Select(mission => mission.Prefab.Identifier.Value).ToArray();
            recoveredMissionCheckpoint = NativeDepartureMissions.Capture(map, map.SelectedLocation!, recoveredMissions);
        }
        if (stationRestart is not null || options.RoundRecoverySave is not null)
        {
            LiveWorldReplica.Apply(session, NativeWorldSimulation.ResolveCheckpoint(checkpoints, state.NativeCheckpoint!), staged.Shift);
        }
        if (map.WorldStepCount != staged.Shift) { throw new InvalidDataException("Incorrect worker checkpoint."); }
        if (worker.BootstrapVessel is { } hull)
        {
            NativeRoundCheckpoint.SelectVoyageHull(session, NativeRoundCheckpoint.Resolve(Path.Combine(world, "vessels"), hull, ".sub"));
            StampBootstrapVessel(state, worker, session.SubmarineInfo, hull);
            publishBootSave = true;
        }
        if (worker.StartWithEmptyBerth && stationRestart is null)
        {
            NativeRoundCheckpoint.SelectEmptyBerth(session, path);
            publishBootSave = true;
        }
        bool masterTemplateAfterLoss = options.RoundRecoverySave is null && stationRestart is null &&
            worker.BootstrapVessel is null && session.SubmarineInfo.IsPlayer &&
            state.Vessels.Values.Any(vessel => vessel.Loss?.WorkerId == worker.Id);
        bool removedSunkHulls = NativeVesselLoss.RemoveSunkHulls(session, state, worker.Id, Path.Combine(world, "vessels"),
            replacePrimary: masterTemplateAfterLoss);
        if (worker.RouteId is { } routeId)
        {
            var route = state.Routes[routeId];
            map.SetLocation(Index(route.From));
            map.SelectLocation(Index(route.To));
            if (map.SelectedConnection is null) { throw new InvalidOperationException("The assigned voyage has no connection."); }
            if (worker.MissionIds is { } missionIds)
            {
                NativeDepartureMissions.Select(map, map.SelectedLocation!, missionIds,
                    worker.MissionWorldRevision == state.WorldRevision ? worker.MissionCheckpoint : null);
            }
            else if (recoveredMissions is not null)
            {
                NativeDepartureMissions.Select(map, map.SelectedLocation!, recoveredMissions, recoveredMissionCheckpoint);
            }
        }
        else
        {
            map.SetLocation(Index(worker.CityId ?? throw new InvalidOperationException("Unassigned station.")));
            map.SelectLocation(-1);
        }
        worldRevision = staged.Revision;
        var prefix = new HarmonyMethod(typeof(LiveWorker), nameof(RejectWorkerWorldStep));
        foreach (var method in AccessTools.GetDeclaredMethods(typeof(Map)).Where(method => method.Name == nameof(Map.ProgressWorld)))
        {
            patches.Patch(method, prefix: prefix);
        }
        patches.Patch(AccessTools.Method(typeof(CampaignMode), nameof(CampaignMode.LoadNewLevel)),
            prefix: new HarmonyMethod(typeof(LiveWorker), nameof(AllowInitialRound)));
        patches.Patch(AccessTools.Method(typeof(GameServer), nameof(GameServer.EndGame)),
            prefix: new HarmonyMethod(typeof(LiveWorker), nameof(KeepHostedRound)));
        GameMain.NetLobbyScreen.ToggleCampaignMode(true);
        GameMain.NetLobbyScreen.SelectedModeIdentifier = GameModePreset.MultiPlayerCampaign.Identifier;
        GameMain.NetLobbyScreen.SelectedSub = session.SubmarineInfo;
        if (options.DockSinglePilotPlaytest || options.StationDeparturePlaytest)
        {
            GameMain.Server.ServerSettings.RespawnMode = RespawnMode.MidRound;
        }
        InstallCombat(state);
        InstallVesselLoss();
        InstallVoyageEntry();
        InstallNpcInterception();
        InstallPersonalResearch(state, worker);
        if (handoffs is not null) { handoffs.RequestNpcTraffic = SendNpcTraffic; }
        if (removedSunkHulls) { SaveUtil.SaveGame(session.DataPath, isSavingOnLoading: true); }
        StartAssignedRound(map);
        if (options.CrewSessions)
        {
            InstallStationSaves();
            crewControls = new LiveCrewControls(this);
            crewReputation = new LiveCrewReputation(this, state);
            if (handoffs is not null)
            {
                handoffs.DepartCrew = RequestCrewDeparture;
                handoffs.OpenShipyard = OpenShipyard;
                handoffs.RequestSubSwap = RequestSubSwap;
                handoffs.DecideSubSwap = DecideSubSwap;
                patches.Patch(AccessTools.Method(typeof(GameServer), nameof(GameServer.TrySwitchSubmarine)),
                    prefix: new HarmonyMethod(typeof(LiveWorker), nameof(AllowStockSubmarineVote)));
            }
            patches.Patch(AccessTools.Method(typeof(CampaignMode), nameof(CampaignMode.AllowedToManageCampaign),
                [typeof(Client), typeof(ClientPermissions)]),
                prefix: new HarmonyMethod(typeof(LiveWorker), nameof(BlockSharedMapSelection)));
        }
    }

    public void Tick()
    {
        if (AwaitHostSuspension()) { return; }
        var state = LocalWorkerLink.ReadWorld(statePath);
        UpdatePersonalResearch(state);
        voyageWorld = state;
        if (UpdateNpcInterception(state.Workers[options.WorkerId])) { return; }
        UpdateCombatSettings(state);
        ProcessDisconnects();
        if (TickVesselLoss(state)) { return; }
        crewReputation?.Tick(state);
        if (UpdateRoundMove()) { return; }
        PublishSavedStationAtQuit();
        if (GameMain.Server is not { GameStarted: true } server || Level.Loaded is null) { return; }
        if (GameMain.GameSession != session) { throw new InvalidOperationException("The worker's native campaign was replaced."); }
        RestoreVoyageFleet();
        if (publishBootSave)
        {
            NativeStationCapture.SaveJoinArchive(session.DataPath, stationJoinLayout);
            var packaged = SaveUtil.DecompressSaveAndLoadGameSessionDoc(session.DataPath.SavePath);
            if ((string?)packaged?.Root?.Attribute("submarine") != session.SubmarineInfo.Name)
            {
                throw new IOException("The worker could not publish its loaded submarine to joining players.");
            }
            publishBootSave = false;
        }
        var worker = state.Workers[options.WorkerId];
        if (worker.Status is WorkerStatus.Draining or WorkerStatus.Stopped)
        {
            if (worker.Status == WorkerStatus.Draining) { CompleteSourceArrival(state); }
            return;
        }
        var players = NativePlayerPresence.Capture();
        if (stationCapture is not null && worker.CityId is not null)
        {
            TrackStation(state, worker, NativeWorldSimulation.ResolveCheckpoint(Path.Combine(world, "checkpoints"), appliedCheckpoint));
            if (ReloadEmptyStationAfterTypeChange(state, worker, players)) { return; }
            if (!HostStopping && worker.Status == WorkerStatus.Ready && (players.Length > 0 || stationView is not null))
            {
                if (worldRevision != state.WorldRevision && Level.Loaded.StartOutpost is { } outpost)
                {
                    stationView = stationCapture.Capture(campaign.Map, outpost);
                }
                if (crewDeparture?.StationSave is null && submarineSwap is null) { WriteStationProgress(state, worker); }
            }
        }
        ApplyWorld(state, liveUpdate: true);
        if (worker.CityId is not null && state.Transfers.Values.Any(transfer => transfer.Destination == worker.Id &&
            transfer.DockAtDestination && transfer.Status == TransferStatus.Prepared) &&
            (Level.Loaded.StartOutpost is not { } dock || Submarine.MainSub is not { } hull || !hull.DockedTo.Contains(dock)))
        {
            throw new InvalidOperationException("The split arrival hull was not docked in its destination station.");
        }
        if (options.CrewSessions)
        {
            TickReturningPlayers(state, worker);
            TickAssetChat(state);
        }
        ReportPresence(players);
        SyncPersonalResearch(state);
        if (stationRestart is Guid restart)
        {
            RestoreStationPlayers(state, worker, restart);
            RouteReturningCrew(state, worker);
        }
        crewControls?.Tick();
        if (TickSubSwaps(state, worker)) { return; }
        UpdateVoyageEntries(state, worker);
        UpdateVoyageFleet(state, worker);
        ApplyIncomingTransfers(state);
        if (TickHostedCheckpoint(state, worker, players)) { return; }
        if (crewReputation?.HasChanges != true)
        {
            if (worker.RouteId is not null && (!HostStopping || departure is not null)) { LookForDocking(state, worker); }
            else if (worker.CityId is not null && (options.CrewSessions || options.StationDeparturePlaytest) &&
                (!HostStopping || crewDeparture is not null)) { LookForDeparture(state, worker); }
        }

        if (reportIo is { IsCompleted: false }) { return; }
        if (reportIo?.Exception is { } ioError)
        {
            Console.Error.WriteLine($"Could not publish the worker status: {ioError.GetBaseException().Message}");
        }
        var shipMissions = campaign.Map.Locations.SelectMany(location => location.AvailableMissions)
            .Where(mission => mission is SubmarineEncounterMission && mission.Prefab.TimeLimitWorldSteps > -1)
            .Select(mission => new ShipView(mission.Prefab.Identifier.Value,
                campaign.Map.Locations.IndexOf(mission.Locations[0]), campaign.Map.Locations.IndexOf(mission.Locations[1]),
                mission.WorldStepsSinceUnlocked))
            .OrderBy(ship => ship.Id, StringComparer.Ordinal).ThenBy(ship => ship.From).ThenBy(ship => ship.To)
            .ThenBy(ship => ship.Age).ToArray();
        string reportPath = Path.Combine(reports, $"{worker.Id:N}.json");
        var report = new WorkerReport(worker.Id, worldRevision, campaign.Map.WorldStepCount, campaign.Map.CurrentLocationIndex,
                campaign.Map.SelectedLocationIndex, campaign.RoundID, Level.Loaded.Seed,
                options.AdvertiseHost, server.ServerSettings.Port, players, shipMissions, pulseError,
                session.Missions.Select(mission => mission.Prefab.Identifier.Value).ToArray(),
                PvpEnabled: server.ServerSettings.AllowFriendlyFire,
                Permadeath: server.ServerSettings.RespawnMode == RespawnMode.Permadeath,
                NpcHulls: npcRoundMissions.Where(pair => pair.Value.MissionSub is not null)
                    .Select(pair => new NpcHullView(pair.Key, pair.Value.Prefab.Identifier.Value, pair.Value.MissionSub.ID)).ToArray(),
                BootGeneration: bootGeneration);
        reportIo = Task.Run(() => LocalWorkerLink.Publish(reportPath, report, flushToDisk: false));
    }

    private void ReportPresence(string[] players)
    {
        if (pulseIo is { } previous)
        {
            if (!previous.IsCompleted) { return; }
            (pulse, pulseError) = previous.GetAwaiter().GetResult();
        }
        Guid? outstanding = pulse;
        string? priorError = pulseError;
        var request = new WorkerCommand(Guid.NewGuid(), WorkerAction.Pulse, options.WorkerId, WorldRevision: worldRevision,
            Players: players, BootGeneration: bootGeneration,
            PlayerNames: GameMain.Server.ConnectedClients.Where(client => client.InGame && AccountKey(client) is not null)
                .GroupBy(client => AccountKey(client)!, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First().Name, StringComparer.Ordinal));
        pulseIo = Task.Run(() =>
        {
            try
            {
                if (outstanding is Guid id)
                {
                    if (link.Receive(id) is not { } reply) { return (outstanding, priorError); }
                    outstanding = null;
                    priorError = reply.Accepted ? null : reply.Error;
                }
                link.Send(request);
                return ((Guid?)request.Id, priorError);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return (outstanding, error.Message);
            }
        });
    }

    public void Dispose()
    {
        crewControls?.Dispose();
        if (combatWorker == this) { combatWorker = null; }
        if (vesselLossWorker == this) { vesselLossWorker = null; }
        if (voyageWorker == this) { voyageWorker = null; }
        if (npcWorker == this) { npcWorker = null; }
        pvpRules?.Dispose();
        crewReputation?.Dispose();
        inventoryReplication.Dispose();
        if (stationWorker == this) { stationWorker = null; }
        stationCapture?.Dispose();
        if (handoffs is not null)
        {
            handoffs.DepartCrew = null;
            handoffs.OpenShipyard = null;
            handoffs.RequestSubSwap = null;
            handoffs.DecideSubSwap = null;
            handoffs.SyncWrecks = null;
            handoffs.ConfirmVoyageHull = null;
            handoffs.ConfirmVoyageRetirement = null;
            handoffs.RequestNpcTraffic = null;
        }
        patches.UnpatchSelf();
    }

    private static bool BlockSharedMapSelection(ClientPermissions permissions, ref bool __result)
    {
        if (permissions != ClientPermissions.ManageMap) { return true; }
        __result = false;
        return false;
    }

    private static bool RejectWorkerWorldStep() => false;
    private static bool AllowInitialRound() => Level.Loaded is null || allowManagedLevelLoad;
    private static bool KeepHostedRound(GameServer __instance, bool wasSaved)
    {
        if (!GameMain.ShouldRun || !__instance.GameStarted || wasSaved) { return true; }

        // An expired timer makes GameServer.Update return before servicing the network.
        // Rearm it after skipping auto-end, retaining the one-time crew-down message.
        if (__instance.EndRoundTimer >= __instance.EndRoundDelay) { SetEndRoundTimer(__instance, float.Epsilon); }
        return false;
    }

    private void StartAssignedRound(Map map)
    {
        var connection = map.SelectedConnection;
        var level = connection?.LevelData ?? map.CurrentLocation.LevelData;
        bool mirror = connection is not null && connection.Locations[0] != map.CurrentLocation;
        StartAssignedRound(level, mirror);
    }

    private void StartAssignedRound(LevelData level, bool mirror)
    {
        QueueNpcRoundStart(level, mirror);
    }

    private void StartReadyRound(LevelData level, bool mirror)
    {
        ApplyRoundCombatSettings(LocalWorkerLink.ReadWorld(statePath));
        var mode = typeof(CampaignMode);
        (AccessTools.PropertySetter(mode, nameof(CampaignMode.NextLevel)) ??
            throw new MissingMethodException("Native campaign level setter")).Invoke(campaign, [level]);
        (AccessTools.PropertySetter(mode, nameof(CampaignMode.MirrorLevel)) ??
            throw new MissingMethodException("Native campaign direction setter")).Invoke(campaign, [mirror]);

        // The ordinary lobby chooses a mode from votes/settings and can replace an assigned
        // campaign with Sandbox. Start the stock server coroutine with its assigned preset.
        var start = AccessTools.Method(typeof(GameServer), "StartGame",
            [typeof(SubmarineInfo), typeof(SubmarineInfo), typeof(Option<SubmarineInfo>), typeof(GameModePreset), typeof(CampaignSettings)])
            ?? throw new MissingMethodException("Native dedicated round start");
        var iterator = (IEnumerable<CoroutineStatus>)start.Invoke(GameMain.Server,
            [session.SubmarineInfo, GameMain.NetLobbyScreen.SelectedShuttle, Option<SubmarineInfo>.None(),
            GameModePreset.MultiPlayerCampaign, CampaignSettings.Empty])!;
        stationJoinLayout = null;
        if (stationCapture is not null && level.Type == LevelData.LevelType.Outpost)
        {
            // Stock startup can save new bots after generating the level. Joining
            // clients still need the same outpost inputs that the server generated from.
            var archivedMap = LiveWorldReplica.ReadMap(session.DataPath.SavePath);
            stationJoinLayout = StationProgressXml.Location(archivedMap, campaign.Map.CurrentLocationIndex);
            iterator = NativeStationCapture.StartWithJoinLayout(iterator, stationJoinLayout);
        }
        var server = typeof(GameServer);
        AccessTools.Field(server, "initiatedStartGame").SetValue(GameMain.Server, true);
        var starting = CoroutineManager.StartCoroutine(iterator, "BaroHubAssignedRound");
        AccessTools.Field(server, "startGameCoroutine").SetValue(GameMain.Server, starting);
    }

    private static int Index(string id) => int.Parse(id, CultureInfo.InvariantCulture);
}

public sealed record ShipView(string Id, int From, int To, int Age);
public sealed record NpcHullView(Guid EncounterId, string Prefab, ushort EntityId);
public sealed record WorkerReport(Guid WorkerId, long WorldRevision, long Shift, int Location, int Destination,
    ushort RoundId, string LevelSeed, string Host, int Port, string[] Players, ShipView[] Ships, string? PulseError,
    string[]? ActiveMissions = null, bool PvpEnabled = false, bool Permadeath = false, NpcHullView[]? NpcHulls = null,
    long BootGeneration = 0);
