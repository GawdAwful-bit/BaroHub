using Barotrauma;
using Barotrauma.Networking;
using BaroHub.GameIntegration;
using BaroHub.Networking;

namespace BaroHub.LiveServer;

internal sealed partial class LiveWorker
{
    private sealed record DepartureRequest(string Pilot, string Route);

    private sealed record CrewDeparture(Guid Id, Guid Prepare, Client Requester, Submarine Hull, string[] Cargo,
        Dictionary<string, SourceBody> Passengers, long Deadline, Guid? Release = null,
        Dictionary<string, SourceBody>? Staying = null, long RestartAt = 0, string? StationSave = null,
        StationResidentHull? Resident = null);

    private CrewDeparture? crewDeparture;
    private (CrewDepartureRequest Request, Client Requester)? departureRequest;

    private void RequestCrewDeparture(CrewDepartureRequest request, Client client)
    {
        if (HostStopping)
        {
            GameMain.Server.SendDirectChatMessage("The host is saving and shutting down.", client);
            return;
        }
        if (Level.Loaded?.Type != LevelData.LevelType.Outpost || crewDeparture is not null || departureRequest is not null ||
            roundMoveRequest is not null || nativeRoundMove is not null)
        {
            GameMain.Server.SendDirectChatMessage("A crew departure is already in progress.", client);
            return;
        }
        departureRequest = (request, client);
    }

    private void LookForDeparture(Campaign state, Worker worker)
    {
        if (crewDeparture is { } existing)
        {
            ProcessStationDeparture(state, worker, existing);
            return;
        }

        if (roundMoveRequest is not null || worker.Status != WorkerStatus.Ready || worker.AppliedWorldRevision != state.WorldRevision) { return; }
        if (departureRequest is { } selected)
        {
            departureRequest = null;
            try
            {
                if (selected.Request.Station != campaign.Map.CurrentLocationIndex || selected.Request.Destination < 0 ||
                    selected.Request.Destination >= campaign.Map.Locations.Count)
                {
                    throw new InvalidOperationException("Reopen the station map and choose a destination.");
                }
                BeginStationDeparture(selected.Requester, $"{worker.CityId}>{selected.Request.Destination}",
                    (selected.Request.MissionIds ?? []).Select(identifier => identifier.Value).ToArray(), state, worker);
            }
            catch (Exception error) when (error is InvalidOperationException or IOException or ArgumentException)
            {
                if (GameMain.Server.ConnectedClients.Contains(selected.Requester))
                {
                    GameMain.Server.SendDirectChatMessage(error.Message, selected.Requester);
                }
            }
            return;
        }

        if (!options.StationDeparturePlaytest) { return; }
        string requestPath = Path.Combine(world, "depart.json");
        if (!File.Exists(requestPath)) { return; }
        try
        {
            var request = LocalWorkerLink.Read<DepartureRequest>(requestPath);
            var leader = GameMain.Server.ConnectedClients.SingleOrDefault(client => client.Name.Equals(request.Pilot, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException("The requested crew leader is not connected.");
            BeginStationDeparture(leader, request.Route, [], state, worker);
        }
        catch (Exception error) when (error is InvalidOperationException or IOException or ArgumentException or System.Text.Json.JsonException)
        {
            Console.Error.WriteLine($"Departure refused: {error.Message}");
        }
        finally { File.Delete(requestPath); }
    }

    private void BeginStationDeparture(Client leader, string routeId, string[] missions, Campaign state, Worker worker,
        bool splitApproved = false, Guid? occupiedVoyage = null, string? vesselId = null)
    {
        if (GameMain.Server.ServerSettings.IsPublic || Level.Loaded?.StartOutpost is not { } station)
        {
            throw new InvalidOperationException("The station needs a docked player submarine.");
        }
        if (!state.Routes.TryGetValue(routeId, out var route) || route.From != worker.CityId ||
            !campaign.Map.CurrentLocation.Connections.Any(connection => !connection.Locked &&
                connection.Locations.Contains(campaign.Map.Locations[Index(route.To)])))
        {
            throw new InvalidOperationException("Choose an open route from this station.");
        }

        if (missions.Length > campaign.Settings.TotalMaxMissionCount || missions.Distinct(StringComparer.Ordinal).Count() != missions.Length)
        {
            throw new InvalidOperationException("Choose a valid set of missions for your voyage.");
        }
        string? missionCheckpoint = occupiedVoyage is null
            ? NativeDepartureMissions.Capture(campaign.Map, campaign.Map.Locations[Index(route.To)], missions) : null;

        if (AccountKey(leader) is not { } leaderId || FindClient(leaderId) != leader ||
            !state.Players.TryGetValue(leaderId, out var requestor) || requestor.WorkerId != worker.Id || !requestor.IsLoaded ||
            state.Crews[requestor.CrewId].Leader != leaderId)
        {
            throw new InvalidOperationException("Only the loaded crew leader can start a voyage.");
        }
        var active = state.Vessels.Values.Where(vessel => vessel.WorkerId == worker.Id && vessel.Loss is null).ToArray();
        if (active.Length > 2) { throw new InvalidOperationException("This station can preserve one other live submarine during departure."); }
        var selection = Submarine.Loaded.Where(sub => sub.Info.IsPlayer && sub.DockedTo.Contains(station))
            .Select(sub => (Hull: sub, Vessel: BoundVessel(active, sub)))
            .Where(candidate => candidate.Vessel is { } vessel && (vesselId is null || vesselId == vessel.Id) &&
                state.MayPilotVessel(requestor, vessel))
            .OrderByDescending(candidate => candidate.Hull == leader.Character?.Submarine)
            .ThenByDescending(candidate => candidate.Vessel!.OwnerId == leaderId).FirstOrDefault();
        var assigned = selection.Vessel;
        bool canProvisionStarter = active.Length == 0 && (options.StationDeparturePlaytest ||
            options.AllowStarterHull && state.Vessels.Count == 0);
        var hull = selection.Hull;
        if (hull is null && canProvisionStarter && Submarine.MainSub is { Info.IsWreck: false } starter &&
            starter.Info.Name != NativeRoundCheckpoint.EmptyBerthName)
        {
            hull = starter;
        }
        if (hull is not { Info.IsPlayer: true } || !hull.DockedTo.Contains(station) ||
            active.Length == 2 && hull.DockedTo.Any(docked => docked != station))
        {
            throw new InvalidOperationException("Your crew needs its player's submarine at this berth.");
        }

        if (!splitApproved)
        {
            RequestRoundMove(worker, routeId, leaderId, assigned is null, (id, decision) =>
            {
                var current = LocalWorkerLink.ReadWorld(statePath);
                if (FindClient(leaderId) != leader || leader.Character is not { IsDead: false } || !hull.DockedTo.Contains(station))
                {
                    throw new InvalidOperationException("The crew leader and its docked submarine must still be at the station.");
                }
                switch (decision.Disposition)
                {
                    case TravelDisposition.StayOnWorker:
                        if (GameMain.Server.ConnectedClients.Any(client => client.InGame &&
                            (AccountKey(client) is not { } account || !current.Players.TryGetValue(account, out var player) ||
                                player.CrewId != requestor.CrewId)))
                        {
                            throw new InvalidOperationException("The station roster changed. Start the voyage again.");
                        }
                        ApplyWorld(current);
                        var target = campaign.Map.Locations[Index(route.To)];
                        campaign.Map.SelectLocation(Index(route.To));
                        NativeDepartureMissions.Select(campaign.Map, target, missions, missionCheckpoint);
                        BeginNativeRoundMove(id, CampaignMode.TransitionType.LeaveLocation, missions, missionCheckpoint);
                        break;
                    case TravelDisposition.SplitSource:
                        BeginStationDeparture(leader, routeId, missions, current, current.Workers[worker.Id], splitApproved: true,
                            vesselId: assigned?.Id);
                        break;
                    case TravelDisposition.JoinOccupiedWorker when handoffs is not null && decision.DestinationWorker is Guid destination:
                        BeginStationDeparture(leader, routeId, [], current, current.Workers[worker.Id], splitApproved: true,
                            occupiedVoyage: destination, vesselId: assigned?.Id);
                        break;
                    default:
                        throw new InvalidOperationException("The route or station roster is still reserved. Try starting the voyage again shortly.");
                }
            }, message =>
            {
                if (FindClient(leaderId) == leader) { GameMain.Server.SendDirectChatMessage(message, leader); }
            }, vesselId: assigned?.Id);
            return;
        }

        var characters = new Dictionary<string, SourceBody>(StringComparer.Ordinal);
        var checkpoints = new Dictionary<string, string>(StringComparer.Ordinal);
        var onlineCrew = new List<Client>();
        foreach (var member in state.Players.Values.Where(member => member.CrewId == requestor.CrewId))
        {
            if (member.WorkerId != worker.Id)
            {
                throw new InvalidOperationException("Your entire crew must be assigned to this station before departure.");
            }
            if (FindClient(member.Id) is { } crewClient)
            {
                if (crewClient.Character is not { IsDead: false } body || !member.IsLoaded ||
                    handoffs is not null && !handoffs.IsReady(crewClient) ||
                    occupiedVoyage is not null && handoffs?.IsSceneReady(crewClient, campaign.RoundID) != true)
                {
                    throw new InvalidOperationException("Wait for your crew's characters and BaroHub clients to finish loading.");
                }
                characters.Add(member.Id, new SourceBody(body, body.WorldPosition));
                checkpoints.Add(member.Id, NativeCharacterTransfer.Capture(crewClient));
                onlineCrew.Add(crewClient);
            }
            else
            {
                if (member.IsLoaded || string.IsNullOrWhiteSpace(member.Checkpoint))
                {
                    throw new InvalidOperationException("A crew member must finish loading so BaroHub can save their character.");
                }
                checkpoints.Add(member.Id, member.Checkpoint);
            }
        }
        Guid operation = Guid.NewGuid();
        Guid command = Guid.NewGuid();
        string subName = $"{operation:N}.sub";
        string path = Path.Combine(Directory.CreateDirectory(Path.Combine(world, "vessels")).FullName, subName);
        NativeRoundCheckpoint.SaveVoyageHull(hull, path);
        if (occupiedVoyage is not null)
        {
            if (new FileInfo(path).Length > NativeLiveHull.MaximumArchiveBytes)
            {
                throw new InvalidOperationException("The submarine archive is too large for occupied-voyage entry.");
            }
            using var validated = NativeLiveHull.ReadArchive(File.ReadAllBytes(path));
        }
        var lives = CheckpointLives(characters);
        foreach (string id in checkpoints.Keys)
        {
            lives.TryAdd(id, state.Players[id].CharacterLife);
        }
        link.Send(new WorkerCommand(command, WorkerAction.PrepareDeparture, worker.Id, Location: routeId,
            TransferId: operation, VesselId: assigned?.Id ?? $"station-{worker.Id:N}", VesselCheckpoint: subName,
            CharacterCheckpoints: checkpoints, VesselOwner: assigned?.OwnerId ?? leaderId, Pilot: leaderId,
            ProvisionVessel: assigned is null, MissionIds: missions, MissionCheckpoint: missionCheckpoint,
            RequireSourceSplit: occupiedVoyage is null, CheckpointLives: lives, DestinationId: occupiedVoyage ?? Guid.Empty));
        Freeze(onlineCrew);
        crewDeparture = new CrewDeparture(operation, command, leader, hull, Cargo(hull), characters, Environment.TickCount64 + 90_000);
        GameMain.Server.SendDirectChatMessage(occupiedVoyage is null ? "BaroHub is starting your crew's voyage."
            : "Waiting for a clear entry into the occupied voyage. Your crew will join the round already in progress.", leader);
        Console.WriteLine($"Station reserved departure {operation} for {checkpoints.Count} crew member(s).");
    }

    private void ProcessStationDeparture(Campaign state, Worker worker, CrewDeparture pending)
    {
        if (link.Receive(pending.Prepare) is { Accepted: false } refusal)
        {
            Resume(pending.Passengers);
            crewDeparture = null;
            if (GameMain.Server.ConnectedClients.Contains(pending.Requester))
            {
                GameMain.Server.SendDirectChatMessage(refusal.Error ?? "BaroHub could not reserve the voyage.", pending.Requester);
            }
            Console.Error.WriteLine($"Departure reservation rejected: {refusal.Error}");
            return;
        }
        if (!state.Transfers.TryGetValue(pending.Id, out var transfer)) { return; }
        if (transfer.Status == TransferStatus.Cancelled)
        {
            Resume(pending.Passengers);
            if (pending.Staying is not null) { Resume(pending.Staying); }
            crewDeparture = null;
            if (GameMain.Server.ConnectedClients.Contains(pending.Requester) && transfer.EntryRoute is not null)
            {
                GameMain.Server.SendDirectChatMessage("The occupied-voyage entry was cancelled. Your crew is still at the station.", pending.Requester);
            }
            return;
        }
        if (pending.Release is Guid request && link.Receive(request) is { Accepted: false } releaseFailure)
        {
            if (pending.Staying is not null) { Resume(pending.Staying); }
            crewDeparture = pending with { Release = null, Staying = null };
            Console.Error.WriteLine($"Could not release the station departure: {releaseFailure.Error}");
            return;
        }
        if (transfer.SourceReleased)
        {
            RouteDepartingAndRestart(state, pending, transfer);
            return;
        }
        if (pending.Release is not null) { return; }

        var target = state.Workers[transfer.Destination];
        if (target.Status is WorkerStatus.Draining or WorkerStatus.Stopped ||
            (transfer.EntryRoute is null || target.Status != WorkerStatus.Ready) && Environment.TickCount64 >= pending.Deadline ||
            transfer.EntryRoute is not null && (!GameMain.Server.ConnectedClients.Contains(pending.Requester) ||
                !state.Players.Values.Any(player => player.WorkerId == target.Id && player.IsLoaded)))
        {
            CancelDeparture(worker, transfer, "The voyage could not start. The crew is still at the station.");
            return;
        }
        if (target.Status != WorkerStatus.Ready || target.AppliedWorldRevision != state.WorldRevision ||
            ReadWorkerReport(target.Id) is not { } report || report.WorldRevision != state.WorldRevision) { return; }
        if (transfer.EntryRoute is not null && transfer.EntryBootGeneration != target.BootGeneration) { return; }

        if (!Cargo(pending.Hull).SequenceEqual(pending.Cargo) || transfer.Players.Any(id =>
            FindClient(id)?.Character is { } body && pending.Passengers.GetValueOrDefault(id)?.Body != body))
        {
            CancelDeparture(worker, transfer, "The crew's characters or submarine cargo changed. Start departure again.");
            return;
        }

        string stationSave = $"{transfer.Id:N}.save";
        string savePath = Path.Combine(Directory.CreateDirectory(Path.Combine(world, "stations")).FullName, stationSave);
        if (pending.StationSave is null)
        {
            StationResidentHull? resident = null;
            try
            {
                if (stationCapture is not null && Level.Loaded?.StartOutpost is { } outpost)
                {
                    NativeStationCapture.SyncResources(campaign.Map.CurrentLocation, outpost);
                }
                var remaining = state.Vessels.Values.SingleOrDefault(vessel => vessel.WorkerId == worker.Id &&
                    vessel.Id != transfer.VesselId && vessel.Loss is null);
                if (remaining is null)
                {
                    NativeRoundCheckpoint.SaveVacatedStation(session, savePath);
                }
                else
                {
                    var hull = Submarine.Loaded.SingleOrDefault(sub => sub != pending.Hull && BoundVessel([remaining], sub) == remaining)
                        ?? throw new InvalidOperationException("The resident submarine is no longer loaded at this station.");
                    if (hull.DockedTo.Any(docked => !docked.Info.IsOutpost))
                    {
                        throw new InvalidOperationException("The resident submarine must be separate before saving the station.");
                    }
                    string archive = $"{Guid.NewGuid():N}.sub";
                    string archivePath = Path.Combine(world, "vessels", archive);
                    NativeRoundCheckpoint.SaveVoyageHull(hull, archivePath);
                    NativeRoundCheckpoint.SaveStationWithHull(session, savePath, archivePath);
                    resident = new(remaining.Id, archive, remaining.Revision);
                }
            }
            catch (Exception error) when (error is IOException or InvalidOperationException)
            {
                Console.Error.WriteLine($"Station restart checkpoint failed: {error.Message}");
                CancelDeparture(worker, transfer, "The station could not be saved. The crew is still at the station.");
                return;
            }
            pending = pending with { StationSave = stationSave, Resident = resident };
            crewDeparture = pending;
        }
        if (!WriteStationProgress(state, worker, force: true, savedRound: savePath)) { return; }

        var staying = GameMain.Server.ConnectedClients.Where(client => AccountKey(client) is { } id && FindClient(id) == client &&
            client.Character is { IsDead: false } && state.Players.TryGetValue(id, out var player) && player.WorkerId == worker.Id &&
            !transfer.Players.Contains(id)).ToArray();
        var checkpoints = staying.ToDictionary(client => AccountKey(client)!, NativeCharacterTransfer.Capture, StringComparer.Ordinal);
        var bodies = staying.ToDictionary(client => AccountKey(client)!,
            client => new SourceBody(client.Character!, client.Character!.WorldPosition), StringComparer.Ordinal);
        Guid release = Guid.NewGuid();
        link.Send(new WorkerCommand(release, WorkerAction.ReleaseHandoff, worker.Id, TransferId: transfer.Id,
            StationCheckpoint: stationSave, StationCharacters: checkpoints, CheckpointLives: CheckpointLives(bodies),
            StationResident: pending.Resident));
        Freeze(staying);
        crewDeparture = pending with { Release = release, Staying = bodies, StationSave = stationSave };
    }

    private void CancelDeparture(Worker worker, Transfer transfer, string message)
    {
        link.Send(new WorkerCommand(Guid.NewGuid(), WorkerAction.CancelHandoff, worker.Id, TransferId: transfer.Id));
        foreach (var id in transfer.Players)
        {
            if (FindClient(id) is { } client) { GameMain.Server.SendDirectChatMessage(message, client); }
        }
    }

    private void RouteDepartingAndRestart(Campaign state, CrewDeparture pending, Transfer transfer)
    {
        if (pending.RestartAt > 0)
        {
            if (Environment.TickCount64 >= pending.RestartAt) { GameMain.ShouldRun = false; }
            return;
        }
        if (ReadWorkerReport(transfer.Destination) is not { } destination || destination.WorldRevision != state.WorldRevision)
        {
            return;
        }
        if (transfer.EntryRoute is not null && (!transfer.EntryHullSpawned ||
            transfer.EntryBootGeneration != state.Workers[transfer.Destination].BootGeneration)) { return; }
        var remainingBodies = pending.Passengers.Values.Where(passenger => !passenger.Body.Removed).ToArray();
        foreach (var passenger in remainingBodies) { NativeCharacterTransfer.Retire(passenger.Body); }
        if (remainingBodies.Length > 0) { return; }
        foreach (var id in transfer.Players)
        {
            if (FindClient(id) is not { } client) { continue; }
            if (handoffs is not null && handoffs.IsReady(client)) { handoffs.Offer(client, transfer.Id, destination); }
            GameMain.Server.SendDirectChatMessage($"Your voyage is ready at {destination.Host}:{destination.Port}.", client);
        }
        foreach (var client in GameMain.Server.ConnectedClients.Where(client => AccountKey(client) is { } id && !transfer.Players.Contains(id)))
        {
            if (handoffs is not null && handoffs.IsReady(client))
            {
                handoffs.ReopenStation(client, transfer.Id, options.AdvertiseHost, GameMain.Server.ServerSettings.Port);
            }
            GameMain.Server.SendDirectChatMessage("The station is restarting. Your character and gear are saved here.", client);
        }
        crewDeparture = pending with { RestartAt = Environment.TickCount64 + 1_500 };
        Console.WriteLine($"Station checkpoint committed for departure {transfer.Id}. Restarting the station.");
    }

    private void RestoreStationPlayers(Campaign state, Worker worker, Guid restart)
    {
        foreach (var player in state.Players.Values.Where(player => player.WorkerId == worker.Id && !string.IsNullOrEmpty(player.Checkpoint)))
        {
            if (attached.Contains((restart, player.Id)) || HoldingReturn(state, player.Id) || IsReleasedOutbound(state, player.Id) ||
                FindClient(player.Id) is not { } client) { continue; }
            Attach(client, CreateArrivalBody(state, player.Id, TransferKind.Arrival));
            attached.Add((restart, player.Id));
            handoffs?.Attached(client, restart);
        }
    }

    private void RouteReturningCrew(Campaign state, Worker worker)
    {
        if (handoffs is null) { return; }
        foreach (var transfer in state.Transfers.Values.Where(transfer => transfer.Source == worker.Id &&
            transfer.DepartingCrew is not null && transfer.SourceReleased && transfer.Status != TransferStatus.Cancelled &&
            state.Workers[transfer.Destination].Status == WorkerStatus.Ready &&
            (transfer.EntryRoute is null || transfer.EntryHullSpawned &&
                transfer.EntryBootGeneration == state.Workers[transfer.Destination].BootGeneration)))
        {
            foreach (var id in transfer.Players)
            {
                Guid assignment = state.Players[id].WorkerId;
                if ((transfer.Status == TransferStatus.Committed && assignment != transfer.Destination) ||
                    FindClient(id) is not { } client || !handoffs.IsReady(client) || routed.Contains((transfer.Id, id))) { continue; }
                if (ReadWorkerReport(transfer.Destination) is not { } report || report.WorldRevision != state.WorldRevision) { continue; }
                if (client.Character is { } temporary)
                {
                    GameMain.Server.SetClientCharacter(client, null);
                    NativeCharacterTransfer.Retire(temporary);
                }
                handoffs.Offer(client, transfer.Id, report);
                routed.Add((transfer.Id, id));
            }
        }
    }

    private static string[] Cargo(Submarine hull) => hull.GetItems(alsoFromConnectedSubs: false)
        .Where(hull.IsEntitySavedWithSubmarine)
        .OrderBy(item => item.ID).Select(item => $"{item.ID}/{item.ParentInventory?.Owner.ID}").ToArray();

    private static void Freeze(IEnumerable<Client> roster)
    {
        foreach (var client in roster)
        {
            client.Character!.Enabled = false;
        }
    }

    private static void Resume(Dictionary<string, SourceBody> roster)
    {
        foreach (var (id, original) in roster)
        {
            if (FindClient(id) is { } client) { GameMain.Server.SetClientCharacter(client, original.Body); }
            original.Body.Enabled = true;
        }
    }
}
