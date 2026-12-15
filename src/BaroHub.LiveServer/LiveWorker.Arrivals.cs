using Barotrauma;
using Barotrauma.Networking;
using Barotrauma.Items.Components;
using BaroHub.GameIntegration;
using Microsoft.Xna.Framework;

namespace BaroHub.LiveServer;

internal sealed partial class LiveWorker
{
    private sealed record Departure(Guid Transfer, Guid PrepareCommand,
        Dictionary<string, SourceBody> Originals, Guid? ReleaseCommand = null, SharedDock? Split = null,
        Guid? RetirementCommand = null);
    private sealed record SourceBody(Character Body, Vector2 Position);

    private sealed record StagedArrival(Dictionary<string, Character> Characters, Guid? CommitCommand = null);

    private Departure? departure;
    private Guid? cityRequest;
    private long nextArrivalRequest;
    private readonly Dictionary<Guid, StagedArrival> arrivals = [];
    private readonly HashSet<(Guid Transfer, string Player)> attached = [];
    private readonly HashSet<(Guid Transfer, string Player)> routed = [];
    private readonly HashSet<Submarine> awayFromStart = [];

    private void LookForDocking(Campaign state, Worker worker)
    {
        if (departure is { } pending)
        {
            ProcessSourceArrival(state, worker, pending);
            return;
        }
        if (roundMoveRequest is not null || Environment.TickCount64 < nextArrivalRequest || Level.Loaded is not { } level)
        {
            return;
        }
        var active = state.Vessels.Values.Where(candidate => candidate.WorkerId == worker.Id).ToArray();
        awayFromStart.RemoveWhere(hull => hull.Removed);
        foreach (var hull in Submarine.Loaded.Where(hull => hull.Info.IsPlayer && !hull.AtStartExit))
        {
            awayFromStart.Add(hull);
        }
        if (state.Transfers.Values.Any(transfer => transfer.Destination == worker.Id &&
            transfer.EntryRoute is not null && transfer.Status == TransferStatus.Prepared)) { return; }
        if (active.Length > 1)
        {
            if (options.CrewSessions && handoffs is not null) { LookForSharedLanding(state, worker, level, active); }
            return;
        }
        if (campaign.Map.SelectedLocationIndex < 0) { return; }
        var vessel = Submarine.MainSub is { Info.IsPlayer: true } main ? main : Submarine.Loaded.FirstOrDefault(sub =>
            sub.Info.IsPlayer && BoundVessel(active, sub) is not null);
        if (vessel is null) { return; }

        bool returning = options.CrewSessions && level.StartOutpost is { } start && awayFromStart.Contains(vessel) &&
            vessel.DockedTo.Contains(start);
        var destination = returning ? level.StartOutpost : level.EndOutpost;
        if (destination is null) { return; }
        var route = state.Routes[worker.RouteId!];
        string city = returning ? route.From : route.To;
        // The route's city identity is independent of the worker's current marker on the map.
        if (campaign.Map.Locations.IndexOf(returning ? level.StartLocation : level.EndLocation) != Index(city)) { return; }
        var destinationWorker = state.Workers.Values.SingleOrDefault(candidate => candidate.CityId == city &&
            candidate.Status == WorkerStatus.Ready && candidate.AppliedWorldRevision == state.WorldRevision);
        if (worker.Status != WorkerStatus.Ready || worker.AppliedWorldRevision != state.WorldRevision)
        {
            return;
        }
        var onboard = GameMain.Server.ConnectedClients.Where(client => client.InGame &&
            client.Character is { IsDead: false } character && (character.Submarine == vessel ||
                character.Submarine == destination) && AccountKey(client) is { } id &&
            state.Players.TryGetValue(id, out var player) && player.WorkerId == worker.Id && player.IsLoaded).ToArray();
        var assignedVessel = BoundVessel(active, vessel);
        string? owner = assignedVessel?.OwnerId ?? (AccountId.Parse(options.VesselOwner ?? "").TryUnwrap(out var account) &&
            account is not UnauthenticatedAccountId ? account.StringRepresentation : null);
        if (!returning && options.DockSinglePilotPlaytest && onboard.Length == 1 &&
            (assignedVessel is not null || worker.BootstrapVessel is not null || options.RoundRecoverySave is not null || destinationWorker is not null) &&
            (owner is null || AccountKey(onboard[0]) == owner))
        {
            if (options.WaitForDockSignal && !File.Exists(Path.Combine(world, "dock-playtest.ready"))) { return; }
            if (handoffs is not null && !handoffs.IsReady(onboard[0])) { return; }
            owner = AccountKey(onboard[0]);
            if (!vessel.DockedTo.Contains(destination)) { DockPlaytestVessel(vessel, destination); }
        }
        if (owner is null || !vessel.DockedTo.Contains(destination)) { return; }
        string? pilot = options.CrewSessions && assignedVessel is not null ? SelectLandingPilot(state, assignedVessel, onboard)
            : onboard.Any(client => AccountKey(client) == owner) ? owner : null;
        if (pilot is null) { return; }
        if (options.CrewSessions)
        {
            nextArrivalRequest = Environment.TickCount64 + 2_000;
            RequestRoundMove(worker, route: null, pilot: null, provision: false, (id, decision) =>
            {
                if (!vessel.Info.IsPlayer || !vessel.DockedTo.Contains(destination) || !onboard.Any(client => AccountKey(client) == pilot &&
                    FindClient(pilot) == client && client.Character is { IsDead: false }))
                {
                    throw new InvalidOperationException("The submarine or its pilot is no longer at the destination dock.");
                }
                var current = LocalWorkerLink.ReadWorld(statePath);
                if (decision.Disposition == TravelDisposition.StayOnWorker)
                {
                    ApplyWorld(current);
                    var formerPrimary = Submarine.MainSub;
                    session.Submarine = Submarine.MainSub = vessel;
                    try
                    {
                        BeginNativeRoundMove(id, returning ? CampaignMode.TransitionType.ReturnToPreviousLocation
                            : CampaignMode.TransitionType.ProgressToNextLocation);
                    }
                    catch
                    {
                        session.Submarine = Submarine.MainSub = formerPrimary;
                        throw;
                    }
                }
                else if (decision is { Disposition: TravelDisposition.JoinOccupiedWorker, DestinationWorker: Guid target })
                {
                    var crew = current.Players[pilot].CrewId;
                    var travellers = current.Players.Values.Where(player => player.WorkerId == worker.Id &&
                        player.CrewId == crew && player.IsLoaded).Select(player => FindClient(player.Id)).ToArray();
                    if (travellers.Any(client => client?.Character is not { IsDead: false } ||
                        handoffs is not null && !handoffs.IsReady(client)))
                    {
                        throw new InvalidOperationException("Waiting for the arriving crew's characters and BaroHub clients.");
                    }
                    PrepareStationArrival(worker, target, vessel, assignedVessel, owner, travellers.OfType<Client>().ToArray(),
                        requireOccupied: true, pilot: pilot);
                }
            }, message => Console.Error.WriteLine($"The arrival could not start: {message}"), landingCity: city);
            return;
        }

        // The legacy two-worker handoff playtest can provision a destination with no players.
        if (destinationWorker is null)
        {
            if (worker.BootstrapVessel is not null && !state.Workers.Values.Any(candidate => candidate.CityId == city &&
                candidate.Status is WorkerStatus.Starting or WorkerStatus.Ready))
            {
                if (cityRequest is Guid request && link.Receive(request) is { } reply)
                {
                    cityRequest = null;
                    if (!reply.Accepted) { Console.Error.WriteLine($"Could not open the destination city: {reply.Error}"); }
                }
                if (cityRequest is null)
                {
                    cityRequest = Guid.NewGuid();
                    link.Send(new WorkerCommand(cityRequest.Value, WorkerAction.OpenArrivalCity, worker.Id));
                }
            }
            return;
        }
        if (cityRequest is Guid opened)
        {
            link.Receive(opened);
            cityRequest = null;
        }
        PrepareStationArrival(worker, destinationWorker.Id, vessel, assignedVessel, owner, onboard, requireOccupied: false);
    }

    private void PrepareStationArrival(Worker worker, Guid destinationWorker, Submarine vessel, Vessel? assignedVessel,
        string owner, Client[] onboard, bool requireOccupied, string? pilot = null)
    {
        var characters = onboard.ToDictionary(client => AccountKey(client)!,
            client => new SourceBody(client.Character!, client.Character!.WorldPosition), StringComparer.Ordinal);
        var checkpoints = onboard.ToDictionary(client => AccountKey(client)!, NativeCharacterTransfer.Capture, StringComparer.Ordinal);
        Guid operation = Guid.NewGuid();
        string subName = $"{operation:N}.sub";
        string path = Path.Combine(Directory.CreateDirectory(Path.Combine(world, "vessels")).FullName, subName);
        NativeRoundCheckpoint.SaveVoyageHull(vessel, path);
        Guid command = Guid.NewGuid();
        link.Send(new WorkerCommand(command, WorkerAction.PrepareArrival, worker.Id, TransferId: operation,
            DestinationId: destinationWorker, VesselId: assignedVessel?.Id ?? $"voyage-{worker.Id:N}", VesselCheckpoint: subName,
            CharacterCheckpoints: checkpoints, VesselOwner: owner, RequireOccupiedDestination: requireOccupied,
            CheckpointLives: CheckpointLives(characters), Pilot: pilot));
        foreach (var client in onboard)
        {
            var character = client.Character;
            GameMain.Server.SetClientCharacter(client, null);
            character.Enabled = false;
        }
        departure = new Departure(operation, command, characters);
    }

    private static void DockPlaytestVessel(Submarine vessel, Submarine station)
    {
        if (GameMain.Server.ServerSettings.IsPublic) { throw new InvalidOperationException("The playtest needs a private vessel server."); }
        var port = DockingPort.List.Where(candidate => candidate.Item.Submarine == vessel && !candidate.IsHorizontal)
            .OrderByDescending(candidate => candidate.Item.WorldPosition.Y).First();
        var berth = DockingPort.List.Where(candidate => candidate.Item.Submarine == station && !candidate.IsHorizontal && !candidate.Docked)
            .OrderByDescending(candidate => candidate.MainDockingPort).First();
        if (port.Docked) { port.Undock(applyEffects: false); }
        vessel.SetPosition(DockingPort.GetSubPositionForDockingFromBelow(port, berth));
        port.Dock(berth);
        port.Lock(isNetworkMessage: false, applyEffects: false);
    }

    private void ProcessSourceArrival(Campaign state, Worker worker, Departure pending)
    {
        if (link.Receive(pending.PrepareCommand) is { Accepted: false } prepareFailure)
        {
            foreach (var (id, character) in pending.Originals)
            {
                if (FindClient(id) is { } client) { GameMain.Server.SetClientCharacter(client, character.Body); }
                else { character.Body.Enabled = true; }
            }
            Console.Error.WriteLine($"Arrival reservation rejected: {prepareFailure.Error}");
            departure = null;
            return;
        }
        var released = pending.ReleaseCommand is Guid request ? link.Receive(request) : null;
        if (!state.Transfers.TryGetValue(pending.Transfer, out var transfer)) { return; }
        if (transfer.Status == TransferStatus.Cancelled)
        {
            foreach (var (id, origin) in pending.Originals)
            {
                if (origin.Body.IsDead || origin.Body.Removed && string.IsNullOrEmpty(state.Players[id].Checkpoint)) { continue; }
                var body = !origin.Body.Removed ? origin.Body
                    : NativeCharacterTransfer.Restore(state.Players[id].Checkpoint, id, origin.Position);
                if (FindClient(id) is { } client) { GameMain.Server.SetClientCharacter(client, body); }
                else { body.Enabled = true; }
            }
            departure = null;
            return;
        }
        if (released is { Accepted: false } failure)
        {
            if (pending.Split is not null && !transfer.SourceReleased)
            {
                departure = pending with { ReleaseCommand = null };
                return;
            }
            throw new InvalidOperationException($"The coordinator rejected source retirement: {failure.Error}");
        }
        if (!transfer.SourceReleased && pending.ReleaseCommand is null)
        {
            if (pending.Split is { } split && !CanReleaseSharedLanding(state, worker, pending, transfer, split)) { return; }
            foreach (var character in pending.Originals.Values.Select(original => original.Body).Where(character => !character.Removed))
            {
                NativeCharacterTransfer.Retire(character);
            }
            if (pending.Originals.Values.Any(character => !character.Body.Removed)) { return; }
            Guid command = Guid.NewGuid();
            link.Send(new WorkerCommand(command, WorkerAction.ReleaseHandoff, worker.Id, TransferId: pending.Transfer));
            departure = pending with { ReleaseCommand = command };
        }
        if (transfer.SourceReleased)
        {
            if (pending.Split is { } split && !transfer.SourceHullRetired)
            {
                if (!split.Hull.Removed) { RetireLandingHull(state, worker, transfer, split); }
                if (pending.RetirementCommand is not Guid confirmation || link.Receive(confirmation) is { Accepted: false })
                {
                    Guid command = Guid.NewGuid();
                    link.Send(new WorkerCommand(command, WorkerAction.ConfirmLandingRetirement, worker.Id,
                        TransferId: transfer.Id, BootGeneration: bootGeneration));
                    departure = pending with { RetirementCommand = command };
                }
                return;
            }
            if (pending.RetirementCommand is Guid retired) { link.Receive(retired); }
            var report = ReadWorkerReport(transfer.Destination);
            if (report is null || report.WorldRevision != state.WorldRevision ||
                state.Workers[transfer.Destination].Status != WorkerStatus.Ready) { return; }
            foreach (var id in transfer.Players)
            {
                if (!routed.Contains((transfer.Id, id)) && FindClient(id) is { } client)
                {
                    if (handoffs is not null && handoffs.IsReady(client)) { handoffs.Offer(client, transfer.Id, report); }
                    GameMain.Server.SendDirectChatMessage(
                        $"Your crew has docked. If you need to reconnect, use Direct Join at {report.Host}:{report.Port}.", client);
                    routed.Add((transfer.Id, id));
                }
            }
            if (transfer.Status == TransferStatus.Committed && pending.Split is not null) { departure = null; }
        }
    }

    private void ApplyIncomingTransfers(Campaign state)
    {
        foreach (var transfer in state.Transfers.Values.Where(transfer => transfer.Destination == options.WorkerId &&
            transfer.SourceReleased && (transfer.LandingCity is null || transfer.SourceHullRetired)))
        {
            Submarine? incomingHull = null;
            if (transfer.Status == TransferStatus.Cancelled)
            {
                if (arrivals.Remove(transfer.Id, out var cancelled))
                {
                    foreach (var body in cancelled.Characters.Values) { NativeCharacterTransfer.Retire(body); }
                }
                continue;
            }
            if (transfer.EntryRoute is not null)
            {
                if (!transfer.EntryHullSpawned || voyageHulls.GetValueOrDefault(transfer.Id) is not { } replica) { continue; }
                incomingHull = replica.Hull;
            }
            if (transfer.Status == TransferStatus.Committed)
            {
                foreach (var id in transfer.Players)
                {
                    if (attached.Contains((transfer.Id, id)) || HoldingReturn(state, id) || state.Players[id].WorkerId != options.WorkerId ||
                        string.IsNullOrEmpty(state.Players[id].Checkpoint) ||
                        IsReleasedOutbound(state, id) || FindClient(id) is not { } client || !HasVoyageScene(client)) { continue; }
                    var body = arrivals.TryGetValue(transfer.Id, out var stagedArrival) && stagedArrival.Characters.Remove(id, out var prepared)
                        ? prepared : CreateArrivalBody(state, id, transfer.Kind, incomingHull);
                    if (incomingHull is not null || transfer.LandingCity is not null)
                    {
                        client.SpectateOnly = false;
                    }
                    Attach(client, body);
                    fleetCharactersToRestore.Remove(id);
                    handoffs?.Attached(client, transfer.Id);
                    attached.Add((transfer.Id, id));
                }
                if (transfer.Players.All(id => attached.Contains((transfer.Id, id))))
                {
                    if (arrivals.Remove(transfer.Id, out var completed))
                    {
                        foreach (var unused in completed.Characters.Values) { NativeCharacterTransfer.Retire(unused); }
                        if (completed.CommitCommand is Guid command) { link.Receive(command); }
                    }
                }
                continue;
            }
            if (transfer.DockAtDestination && (Level.Loaded?.StartOutpost is not { } dock ||
                Submarine.MainSub is not { } primary || !primary.DockedTo.Contains(dock))) { continue; }
            if (arrivals.TryGetValue(transfer.Id, out var pending))
            {
                if (pending.CommitCommand is Guid command && link.Receive(command) is { Accepted: false })
                {
                    // An intervening world revision can invalidate the worker pulse. Retry the
                    // commit from the same staged characters after the next ready snapshot.
                    arrivals[transfer.Id] = pending with { CommitCommand = null };
                }
                if (arrivals[transfer.Id].CommitCommand.HasValue) { continue; }
            }
            var readyPlayers = transfer.Players.Where(id => FindClient(id) is { } client && HasVoyageScene(client)).ToArray();
            if (readyPlayers.Length == 0 || (transfer.DepartingCrew is null && readyPlayers.Length != transfer.Players.Length) ||
                state.Workers[options.WorkerId].AppliedWorldRevision != state.WorldRevision) { continue; }
            var staged = pending?.Characters ?? new Dictionary<string, Character>(StringComparer.Ordinal);
            arrivals[transfer.Id] = new StagedArrival(staged);
            foreach (var id in readyPlayers)
            {
                if (staged.ContainsKey(id)) { continue; }
                Character body;
                try
                {
                    body = CreateArrivalBody(state, id, transfer.Kind, incomingHull);
                }
                catch (Exception error) when (error is InvalidOperationException or InvalidDataException or System.Xml.XmlException)
                {
                    Console.Error.WriteLine($"Worker rejected a transfer checkpoint: {error.Message}");
                    if (transfer.Kind == TransferKind.Arrival && transfer.LandingCity is null)
                    {
                        link.Send(new WorkerCommand(Guid.NewGuid(), WorkerAction.RejectHandoff, options.WorkerId, TransferId: transfer.Id));
                    }
                    break;
                }
                if (FindClient(id) is { Character: { } temporary } client)
                {
                    GameMain.Server.SetClientCharacter(client, null);
                    NativeCharacterTransfer.Retire(temporary);
                }
                body.Enabled = false;
                staged.Add(id, body);
            }
            if (!readyPlayers.All(staged.ContainsKey)) { continue; }
            Guid commit = Guid.NewGuid();
            link.Send(new WorkerCommand(commit, WorkerAction.CommitHandoff, options.WorkerId,
                TransferId: transfer.Id, Players: readyPlayers));
            arrivals[transfer.Id] = new StagedArrival(staged, commit);
        }
    }

    private Character CreateArrivalBody(Campaign state, string id, TransferKind kind, Submarine? incomingHull = null)
    {
        var location = (incomingHull ?? (kind == TransferKind.Arrival ? Level.Loaded?.StartOutpost : Submarine.MainSub))
            ?? throw new InvalidOperationException("The destination has no loaded spawn location.");
        Vector2 position = location.GetWaypoints(alsoFromConnectedSubs: false)
            .FirstOrDefault(point => point.CurrentHull is not null && point.SpawnType == SpawnType.Human)?.WorldPosition
            ?? location.GetHulls(alsoFromConnectedSubs: false).First().WorldPosition;
        return NativeCharacterTransfer.Restore(state.Players[id].Checkpoint, id, position);
    }

    private bool IsReleasedOutbound(Campaign state, string id) => state.Transfers.Values.Any(transfer =>
        transfer.Source == options.WorkerId && transfer.Status == TransferStatus.Prepared && transfer.SourceReleased &&
        transfer.Players.Contains(id));

    private static void Attach(Client client, Character body)
    {
        var temporary = client.Character;
        GameMain.Server.SetClientCharacter(client, body);
        if (temporary is not null && temporary != body) { NativeCharacterTransfer.Retire(temporary); }
    }

    private void CompleteSourceArrival(Campaign state)
    {
        if (departure is { } current && state.Transfers.GetValueOrDefault(current.Transfer)?.Status == TransferStatus.Committed)
        {
            GameMain.ShouldRun = false;
        }
    }

    private WorkerReport? ReadWorkerReport(Guid worker)
    {
        string path = Path.Combine(reports, $"{worker:N}.json");
        if (!File.Exists(path)) { return null; }
        return LocalWorkerLink.Read<WorkerReport>(path);
    }

    private static Client? FindClient(string id) => GameMain.Server.ConnectedClients.FirstOrDefault(client =>
        client.InGame && !client.NeedsMidRoundSync && AccountKey(client) == id);

    private static string? AccountKey(Client client) =>
        client.AccountId.TryUnwrap(out var id) && id is not UnauthenticatedAccountId ? id.StringRepresentation : null;
}
