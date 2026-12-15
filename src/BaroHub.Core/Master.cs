using System.Collections.Immutable;
using System.Text.Json;

namespace BaroHub;

public sealed partial class Master : IDisposable
{
    private readonly object gate = new();
    private readonly string path;
    private readonly FileStream lease;
    private readonly TimeProvider clock;
    private readonly IWorldSimulation simulation;
    private Campaign state;

    public Master(string path, TimeProvider clock, IWorldSimulation simulation, Func<Campaign> create)
    {
        this.path = Path.GetFullPath(path);
        this.clock = clock;
        this.simulation = simulation;
        Directory.CreateDirectory(Path.GetDirectoryName(this.path)!);
        lease = new FileStream(this.path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            if (File.Exists(this.path))
            {
                state = Read(File.ReadAllBytes(this.path));
                ValidateAssetOwners(state);
                CancelSwapsWithChangedAuthorization(state);
                ResetWorkerPresence(state);
                foreach (var move in state.RoundMoves.Values.Where(move => !move.Completed).ToArray())
                {
                    state.RoundMoves.Remove(move.WorkerId);
                }
                Save(state);
            }
            else
            {
                state = create();
                Need(state.ShiftInterval > TimeSpan.Zero, "The shift interval must be positive.");
                ValidateAssetOwners(state);
                var now = clock.GetUtcNow();
                if (state.NextShiftAt == default) { state.NextShiftAt = now + state.ShiftInterval; }
                UpdateClockState(state, now);
                Save(state);
            }
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    public Campaign Snapshot()
    {
        lock (gate)
        {
            return Read(JsonSerializer.SerializeToUtf8Bytes(state));
        }
    }

    public Worker OpenCity(string cityId) => OpenCity(cityId, startWithEmptyBerth: false);

    public Worker OpenArrivalCity(Guid voyageId)
    {
        lock (gate)
        {
            var voyage = RequireCurrentWorker(state, voyageId);
            Need(voyage.RouteId is not null, "Only a voyage can open its destination.");
            return OpenCity(state.Routes[voyage.RouteId!].To, startWithEmptyBerth: true);
        }
    }

    private Worker OpenCity(string cityId, bool startWithEmptyBerth)
    {
        lock (gate)
        {
            Need(state.Cities.ContainsKey(cityId), "Unknown city.");
            Need(!IsMovingInto(state, cityId, null), "The station is reserved for an arriving server.");
            var existing = state.Workers.Values.SingleOrDefault(worker =>
                worker.CityId == cityId && worker.Status is WorkerStatus.Starting or WorkerStatus.Ready);
            return existing ?? Change(draft =>
            {
                var worker = CreateWorker(draft, Guid.NewGuid(), cityId, null) with { StartWithEmptyBerth = startWithEmptyBerth };
                return draft.Workers[worker.Id] = worker;
            });
        }
    }

    public Worker OpenVoyage(Guid workerId, string routeId) => Change(draft =>
    {
        Need(draft.Routes.ContainsKey(routeId), "Unknown route.");
        if (draft.Workers.TryGetValue(workerId, out var existing))
        {
            Need(existing.RouteId == routeId, "Worker ID belongs to another route.");
            return existing;
        }
        Need(!IsMovingInto(draft, null, routeId), "The route is reserved for an arriving server.");
        return CreateWorker(draft, workerId, null, routeId);
    });

    public Worker AcknowledgeWorld(Guid workerId, long worldRevision) => Change(draft =>
    {
        var worker = draft.Workers[workerId];
        Need(worker.Status is WorkerStatus.Starting or WorkerStatus.Ready, "Worker is closing.");
        Need(worldRevision == draft.WorldRevision, "Worker must apply the latest world revision.");
        return draft.Workers[workerId] = worker with { Status = WorkerStatus.Ready, AppliedWorldRevision = worldRevision };
    });

    public Worker ConfirmStopped(Guid workerId) => Change(draft =>
    {
        var worker = draft.Workers[workerId];
        Need(worker.Status is WorkerStatus.Draining or WorkerStatus.Stopped, "Worker still accepts players.");
        ReleaseNpcEncounters(draft, workerId);
        return draft.Workers[workerId] = worker with { Status = WorkerStatus.Stopped };
    });

    public Guid ReserveEncounter(string shipId, Guid workerId) => Change(draft =>
    {
        var worker = RequireCurrentWorker(draft, workerId);
        var ship = draft.Ships[shipId];
        Need(worker.RouteId == ship.RouteId, "Worker is on another route.");
        if (ship.Status == ShipStatus.Intercepted && ship.EncounterWorker is Guid owner) { return owner; }
        Need(ship.Status == ShipStatus.Underway, "Ship is no longer travelling.");
        draft.Ships[shipId] = ship with
        {
            Status = ShipStatus.Intercepted,
            EncounterWorker = workerId,
            InterceptShift = draft.Shift
        };
        draft.WorldRevision++;
        return workerId;
    });

    public void ConfirmShipDestroyed(string shipId, Guid workerId) => Change(draft =>
    {
        var ship = draft.Ships[shipId];
        Need(ship.EncounterWorker == workerId && ship.Status is ShipStatus.Intercepted or ShipStatus.Destroyed,
            "Worker does not own this encounter.");
        if (ship.Status == ShipStatus.Destroyed) { return false; }
        RequireCurrentWorker(draft, workerId);
        draft.Ships[shipId] = ship with { Status = ShipStatus.Destroyed };
        draft.WorldRevision++;
        return true;
    });

    public Crew RegisterPlayer(string playerId, Guid workerId, string checkpoint) => Change(draft =>
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(playerId);
        RequireCurrentWorker(draft, workerId);
        Need(!IsMovingInto(draft, draft.Workers[workerId].CityId, draft.Workers[workerId].RouteId, except: workerId),
            "This area is reserved for an arriving server.");
        var crew = new Crew(Guid.NewGuid(), playerId);
        draft.Crews.Add(crew.Id, crew);
        draft.Players.Add(playerId, new Player(playerId, crew.Id, workerId, checkpoint, LastCityId: draft.Workers[workerId].CityId));
        return crew;
    });

    public Invite InvitePlayer(string leaderId, string invitee, Guid? workerId = null) => Change(draft =>
    {
        var inviter = AvailablePlayer(draft, leaderId);
        var invited = AvailablePlayer(draft, invitee);
        RequireCrewCommandWorker(draft, inviter, workerId);
        RequireCrewCommandWorker(draft, invited, workerId);
        Need(draft.Crews[inviter.CrewId].Leader == leaderId && invited.CrewId != inviter.CrewId,
            "Only the crew leader can invite a non-member.");
        var invitation = draft.Invites.Values.FirstOrDefault(invite =>
            invite.CrewId == inviter.CrewId && invite.Invitee == invitee) ?? new Invite(Guid.NewGuid(), inviter.CrewId, invitee);
        if (draft.Invites.ContainsKey(invitation.Id)) { return invitation; }
        draft.Invites.Add(invitation.Id, invitation);
        return invitation;
    });

    public void AcceptInvite(string playerId, Guid inviteId, Guid? workerId = null) => Change(draft =>
    {
        var player = AvailablePlayer(draft, playerId);
        RequireCrewCommandWorker(draft, player, workerId);
        var invite = draft.Invites[inviteId];
        Need(invite.Invitee == playerId, "Invitation belongs to another player.");
        Need(!draft.Transfers.Values.Any(transfer => transfer.DepartingCrew == invite.CrewId &&
            transfer.Status == TransferStatus.Prepared), "That crew is departing. Wait for its handoff to finish.");
        draft.Invites.Remove(inviteId);
        if (player.CrewId != invite.CrewId)
        {
            MoveMembership(draft, player, invite.CrewId);
        }
        return true;
    });

    public void DeclineInvite(string playerId, Guid inviteId, Guid? workerId = null) => Change(draft =>
    {
        if (workerId.HasValue) { RequireCrewCommandWorker(draft, AvailablePlayer(draft, playerId), workerId); }
        Need(draft.Invites[inviteId].Invitee == playerId, "Invitation belongs to another player.");
        return draft.Invites.Remove(inviteId);
    });

    public Crew LeaveCrew(string playerId, Guid? workerId = null) => Change(draft =>
    {
        var player = AvailablePlayer(draft, playerId);
        RequireCrewCommandWorker(draft, player, workerId);
        var crew = new Crew(Guid.NewGuid(), player.Id);
        draft.Crews.Add(crew.Id, crew);
        MoveMembership(draft, player, crew.Id);
        return crew;
    });

    public Vessel LaunchVessel(string vesselId, string ownerId, string checkpoint) => Change(draft =>
    {
        var player = AvailablePlayer(draft, ownerId);
        RequireCurrentWorker(draft, player.WorkerId);
        Need(!draft.Vessels.ContainsKey(vesselId), "Existing vessels cannot be provisioned again.");
        var vessel = new Vessel(vesselId, ownerId, player.WorkerId, null, checkpoint);
        draft.Vessels.Add(vesselId, vessel);
        return vessel;
    });

    // A trusted worker reports who is actually aboard. Null represents a character ashore.
    public Player SetAboard(string playerId, Guid workerId, string? vesselId) => Change(draft =>
    {
        var player = AvailablePlayer(draft, playerId);
        Need(player.WorkerId == workerId, "Player belongs to another worker.");
        if (vesselId is not null)
        {
            Need(draft.Vessels[vesselId].WorkerId == workerId, "Vessel is not active in this session.");
            Need(!draft.Transfers.Values.Any(transfer =>
                transfer.VesselId == vesselId && transfer.Status == TransferStatus.Prepared), "Vessel is in transit.");
            Need(!IsReservedForSwap(draft, vesselId), "Vessel is reserved for a station swap.");
        }
        return draft.Players[playerId] = player with { VesselId = vesselId };
    });

    public bool CanPilot(string playerId, Guid workerId, string vesselId)
    {
        lock (gate)
        {
            return state.Players.GetValueOrDefault(playerId)?.VesselId == vesselId &&
                state.HasHelmAccess(playerId, workerId, vesselId);
        }
    }

    public Transfer PrepareTransfer(Guid operationId, Guid sourceId, Guid destinationId, string vesselId,
        string vesselCheckpoint, IReadOnlyDictionary<string, string> characterCheckpoints) => Change(draft =>
        PrepareTransfer(draft, operationId, sourceId, destinationId, vesselId, vesselCheckpoint, characterCheckpoints));

    private static Transfer PrepareTransfer(Campaign draft, Guid operationId, Guid sourceId, Guid destinationId, string vesselId,
        string vesselCheckpoint, IReadOnlyDictionary<string, string> characterCheckpoints, bool startingVoyage = false,
        IReadOnlyDictionary<string, long>? checkpointLives = null, string? entryRoute = null,
        string? landingCity = null, bool dockAtDestination = false, bool allowReturn = false)
    {
        if (draft.Transfers.TryGetValue(operationId, out var existing))
        {
            Need(existing.Source == sourceId && existing.Destination == destinationId &&
                existing.VesselId == vesselId && existing.VesselCheckpoint == vesselCheckpoint && existing.EntryRoute == entryRoute &&
                existing.LandingCity == landingCity && existing.DockAtDestination == dockAtDestination &&
                existing.Players.ToHashSet(StringComparer.Ordinal).SetEquals(characterCheckpoints.Keys),
                "Operation ID is already in use.");
            return existing;
        }
        var source = RequireCurrentWorker(draft, sourceId);
        var destination = startingVoyage || dockAtDestination ? draft.Workers[destinationId] : RequireCurrentWorker(draft, destinationId);
        var vessel = draft.Vessels[vesselId];
        Need(sourceId != destinationId && vessel.WorkerId == sourceId, "Vessel is not at this source.");
        Need(!IsReservedForSwap(draft, vesselId), "Vessel is reserved for a station swap.");
        Need(!draft.Transfers.Values.Any(transfer =>
            transfer.VesselId == vesselId && transfer.Status == TransferStatus.Prepared), "Vessel already has a pending transfer.");

        var kind = source.CityId is null ? TransferKind.Arrival : TransferKind.Departure;
        if (kind == TransferKind.Arrival)
        {
            var route = draft.Routes[source.RouteId!];
            Need((landingCity ?? route.To) == destination.CityId || allowReturn && route.From == destination.CityId,
                "Destination is not the route's city.");
        }
        else
        {
            Need(destination.RouteId is not null && draft.Routes[entryRoute ?? destination.RouteId].From == source.CityId &&
                (entryRoute is null || SameArea(draft, null, entryRoute, null, destination.RouteId)),
                "Voyage must depart from the source city.");
        }

        var aboard = draft.Players.Values.Where(player => player.VesselId == vesselId)
            .Select(player => player.Id).Order(StringComparer.Ordinal).ToImmutableArray();
        Need(aboard.Length > 0 && aboard.ToHashSet(StringComparer.Ordinal).SetEquals(characterCheckpoints.Keys),
            "Every boarded character must be checkpointed, and characters ashore must stay.");
        if (kind == TransferKind.Departure)
        {
            Need(aboard.Any(id => MayPilotVessel(draft, draft.Players[id], vessel)),
                "A departing vessel must have its owner or an authorized pilot aboard.");
        }
        foreach (var id in aboard)
        {
            var player = AvailablePlayer(draft, id);
            Need(player.WorkerId == sourceId, "The source does not own this character.");
            draft.Players[id] = WithCharacterCheckpoint(player, characterCheckpoints[id], checkpointLives?.GetValueOrDefault(id) ?? 0);
        }

        var request = new Transfer(operationId, sourceId, destinationId, aboard, kind,
            vesselId, vesselCheckpoint, TransferStatus.Prepared, EntryRoute: entryRoute, LandingCity: landingCity,
            DockAtDestination: dockAtDestination);
        draft.Transfers.Add(operationId, request);
        return request;
    }

    public Transfer CommitTransfer(Guid operationId, Guid destinationId, IReadOnlyCollection<string> attachedPlayers) =>
        CommitTransfer(operationId, destinationId, attachedPlayers, allowLateCrew: false);

    private Transfer CommitTransfer(Guid operationId, Guid destinationId, IReadOnlyCollection<string> attachedPlayers, bool allowLateCrew) =>
        Change(draft =>
        {
            var transfer = draft.Transfers[operationId];
            Need(transfer.Destination == destinationId, "Transfer belongs to another destination.");
            if (transfer.Status == TransferStatus.Committed) { return transfer; }
            Need(transfer.Status == TransferStatus.Prepared, "Transfer has been cancelled.");
            Need(transfer.LandingCity is null || transfer.SourceReleased && transfer.SourceHullRetired,
                "The landing crew's hull is still on the voyage.");
            var destination = RequireCurrentWorker(draft, destinationId);
            Need(transfer.EntryRoute is null || transfer.SourceReleased && transfer.EntryHullSpawned &&
                transfer.EntryBootGeneration == destination.BootGeneration, "The incoming hull has not spawned in the occupied voyage.");
            var attached = attachedPlayers.ToHashSet(StringComparer.Ordinal);
            Need(attached.IsSubsetOf(transfer.Players) &&
                (allowLateCrew ? attached.Count > 0 : attached.Count == transfer.Players.Length),
                "The destination has not attached the authorized roster.");
            var vessel = draft.Vessels[transfer.VesselId];
            bool arrival = transfer.Kind == TransferKind.Arrival;
            bool parked = arrival && !transfer.DockAtDestination;
            Need(arrival || transfer.Players.Any(id => MayPilotVessel(draft, draft.Players[id], vessel)),
                "The departing roster no longer has an authorized pilot.");
            draft.Vessels[vessel.Id] = vessel with
            {
                WorkerId = parked ? null : destinationId,
                Berth = destination.CityId,
                Checkpoint = transfer.VesselCheckpoint,
                Revision = vessel.Revision + 1,
                OperatingCrewId = arrival ? null : vessel.PosseId is not null || vessel.OperatingCrewId is not null
                    ? transfer.DepartingCrew ?? draft.Players[transfer.Players[0]].CrewId : null
            };
            foreach (var id in transfer.Players)
            {
                draft.Players[id] = draft.Players[id] with
                {
                    WorkerId = destinationId,
                    VesselId = parked ? null : vessel.Id,
                    IsLoaded = attached.Contains(id),
                    LastCityId = attached.Contains(id) ? destination.CityId ?? draft.Players[id].LastCityId : draft.Players[id].LastCityId
                };
            }
            var committed = draft.Transfers[operationId] = transfer with { Status = TransferStatus.Committed };
            if (arrival || draft.Workers[transfer.Source].StationCheckpoint is null)
            {
                DrainIfEmpty(draft, transfer.Source);
            }
            return committed;
        });

    public Transfer CancelTransfer(Guid operationId, Guid sourceId) => Change(draft =>
    {
        var transfer = draft.Transfers[operationId];
        Need(transfer.Source == sourceId, "Transfer belongs to another source.");
        Need(transfer.Status != TransferStatus.Committed, "A committed transfer cannot be cancelled.");
        Need(transfer.Kind == TransferKind.Arrival && transfer.LandingCity is null || !transfer.SourceReleased,
            "The departing hull has already been released.");
        var cancelled = draft.Transfers[operationId] = transfer with { Status = TransferStatus.Cancelled };
        DrainIfEmpty(draft, transfer.Destination);
        return cancelled;
    });

    public void Dispose()
    {
        lock (gate) { lease.Dispose(); }
    }

    private T Change<T>(Func<Campaign, T> apply)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(lease.SafeFileHandle.IsClosed, this);
            var draft = Read(JsonSerializer.SerializeToUtf8Bytes(state));
            var result = apply(draft);
            UpdateClockState(draft, clock.GetUtcNow());
            draft.Revision++;
            Save(draft);
            state = draft;
            return result;
        }
    }

    private void Save(Campaign draft) => AtomicJsonFile.Write(path, draft);

    private static Campaign Read(byte[] bytes) => JsonSerializer.Deserialize<Campaign>(bytes)
        ?? throw new InvalidDataException("Missing campaign state.");

    private static Worker CreateWorker(Campaign draft, Guid id, string? cityId, string? routeId)
    {
        var worker = new Worker(id, cityId, routeId, WorkerStatus.Starting, -1);
        draft.Workers.Add(id, worker);
        return worker;
    }

    private static Worker RequireCurrentWorker(Campaign draft, Guid id)
    {
        var worker = draft.Workers[id];
        Need(worker.Status == WorkerStatus.Ready && worker.AppliedWorldRevision == draft.WorldRevision,
            "Worker has not applied the current world revision.");
        return worker;
    }

    private static Player AvailablePlayer(Campaign draft, string id)
    {
        Need(!draft.Transfers.Values.Any(transfer =>
            transfer.Status == TransferStatus.Prepared && transfer.Players.Contains(id)), "Character is in transit.");
        return draft.Players[id];
    }

    private static void RequireCrewCommandWorker(Campaign draft, Player player, Guid? workerId)
    {
        if (workerId is not Guid worker) { return; }
        RequireCurrentWorker(draft, worker);
        Need(!HasPendingMove(draft, worker), "Wait for your server to finish changing areas.");
        Need(player.WorkerId == worker && player.IsLoaded, "That player is not loaded in this session.");
    }

    private static void MoveMembership(Campaign draft, Player player, Guid newCrew)
    {
        draft.Players[player.Id] = player with { CrewId = newCrew };
        var oldCrew = draft.Crews[player.CrewId];
        if (oldCrew.Leader != player.Id) { return; }
        var successor = draft.Players.Values.Where(member => member.CrewId == oldCrew.Id)
            .OrderBy(member => member.Id, StringComparer.Ordinal).FirstOrDefault();
        draft.Crews[oldCrew.Id] = oldCrew with { Leader = successor?.Id ?? string.Empty };
        foreach (var invitation in draft.Invites.Values.Where(invite => invite.CrewId == oldCrew.Id).ToArray())
        {
            draft.Invites.Remove(invitation.Id);
        }
    }

    private static void DrainIfEmpty(Campaign draft, Guid id)
    {
        if (draft.Players.Values.Any(player => player.WorkerId == id) ||
            draft.Vessels.Values.Any(vessel => vessel.WorkerId == id) ||
            draft.Ships.Values.Any(ship => ship.Status == ShipStatus.Intercepted && ship.EncounterWorker == id) ||
            draft.Transfers.Values.Any(transfer => transfer.Status == TransferStatus.Prepared &&
                (transfer.Source == id || transfer.Destination == id))) { return; }
        var worker = draft.Workers[id];
        if (worker.Status is WorkerStatus.Starting or WorkerStatus.Ready)
        {
            draft.Workers[id] = worker with { Status = WorkerStatus.Draining };
        }
    }

    private static void Need(bool condition, string error)
    {
        if (!condition) { throw new InvalidOperationException(error); }
    }
}
