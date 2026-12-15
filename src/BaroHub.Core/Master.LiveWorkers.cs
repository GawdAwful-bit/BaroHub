namespace BaroHub;

public sealed partial class Master
{
    public void SaveWorkerCharacter(Guid workerId, string playerId, string checkpoint, long life = 0,
        long bootGeneration = 0) => Change(draft =>
    {
        var player = AvailablePlayer(draft, playerId);
        var worker = draft.Workers[workerId];
        Need(player.WorkerId == workerId && worker.Status == WorkerStatus.Ready && worker.BootGeneration == bootGeneration,
            "This worker no longer hosts the character.");
        return draft.Players[playerId] = WithCharacterCheckpoint(player, checkpoint, life);
    });

    private static Player WithCharacterCheckpoint(Player player, string checkpoint, long life)
    {
        Need(player.CharacterLife == life, "This checkpoint belongs to a previous character.");
        ArgumentException.ThrowIfNullOrWhiteSpace(checkpoint);
        return player with { Checkpoint = checkpoint, DeadCharacter = null };
    }

    public void RecordWorkerDeath(Guid workerId, string playerId, string deadCharacter, long life,
        long bootGeneration) => Change(draft =>
    {
        var worker = draft.Workers[workerId];
        Need(worker.Status == WorkerStatus.Ready && worker.BootGeneration == bootGeneration,
            "This death report belongs to a retired worker.");
        ArgumentException.ThrowIfNullOrWhiteSpace(deadCharacter);
        if (!draft.Players.TryGetValue(playerId, out var player))
        {
            var crew = new Crew(Guid.NewGuid(), playerId);
            draft.Crews.Add(crew.Id, crew);
            player = new Player(playerId, crew.Id, workerId, string.Empty);
        }
        if (player.CharacterLife > life) { return player; }
        Need(player.WorkerId == workerId && player.CharacterLife == life, "This worker does not host that character.");
        var transfers = draft.Transfers.Values.Where(transfer => transfer.Source == workerId &&
            transfer.Status == TransferStatus.Prepared && !transfer.SourceReleased && transfer.Players.Contains(playerId)).ToArray();
        foreach (var transfer in transfers)
        {
            draft.Transfers[transfer.Id] = transfer with { Status = TransferStatus.Cancelled };
            DrainIfEmpty(draft, transfer.Destination);
        }
        return draft.Players[playerId] = player with
        {
            Checkpoint = string.Empty, DeadCharacter = deadCharacter, CharacterLife = checked(life + 1), VesselId = null
        };
    });

    public void AcceptWorkerPresence(Guid workerId, long worldRevision, IReadOnlyCollection<string> players,
        long bootGeneration = 0, IReadOnlyDictionary<string, string>? names = null) => Change(draft =>
    {
        var worker = draft.Workers[workerId];
        Need(worker.Status is WorkerStatus.Starting or WorkerStatus.Ready, "The worker no longer accepts players.");
        Need(bootGeneration == worker.BootGeneration, "This heartbeat belongs to a retired worker process.");
        Need(!worker.HostSuspended, "This worker has suspended for host shutdown.");
        var present = players.ToHashSet(StringComparer.Ordinal);
        bool currentRevision = worldRevision == draft.WorldRevision;
        Need(currentRevision || present.Count == 0 && worker.Status == WorkerStatus.Ready &&
            worldRevision >= 0 && worldRevision < draft.WorldRevision, "Worker has not applied the current world revision.");
        Need(present.Count == 0 || !draft.RoundMoves.Values.Any(move => !move.Completed && move.IdleDestination == workerId),
            "This empty worker is yielding its area to an arriving server.");
        foreach (string id in present)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(id);
            if (draft.Players.ContainsKey(id)) { continue; }
            var crew = new Crew(Guid.NewGuid(), id);
            draft.Crews.Add(crew.Id, crew);
            draft.Players.Add(id, new Player(id, crew.Id, workerId, string.Empty));
        }
        foreach (var player in draft.Players.Values.Where(player => player.WorkerId == workerId).ToArray())
        {
            bool released = draft.Transfers.Values.Any(transfer => transfer.Source == workerId && transfer.SourceReleased &&
                transfer.Status == TransferStatus.Prepared && transfer.Players.Contains(player.Id));
            bool loaded = present.Contains(player.Id) && !released && player.Reconnect is null;
            draft.Players[player.Id] = player with
            {
                IsLoaded = loaded,
                LastCityId = loaded ? worker.CityId ?? player.LastCityId : player.LastCityId,
                DisplayName = loaded ? names?.GetValueOrDefault(player.Id) ?? player.DisplayName : player.DisplayName
            };
        }
        return currentRevision
            ? draft.Workers[workerId] = worker with { Status = WorkerStatus.Ready, AppliedWorldRevision = worldRevision }
            : worker;
    });

    public Transfer PrepareWorkerArrival(Guid operationId, Guid sourceId, Guid destinationId,
        string vesselId, string ownerId, string vesselCheckpoint, IReadOnlyDictionary<string, string> characterCheckpoints,
        bool requireOccupiedDestination = false, IReadOnlyDictionary<string, long>? checkpointLives = null, string? pilotId = null)
    {
        return Change(draft =>
        {
            if (!draft.Transfers.ContainsKey(operationId))
            {
                var source = RequireCurrentWorker(draft, sourceId);
                Need(source.RouteId is not null, "Only a voyage worker can report an arrival.");
                Need(!HasPendingMove(draft, sourceId) && !HasPendingMove(draft, destinationId), "A server is already changing areas.");
                Need(!requireOccupiedDestination || draft.Players.Values.Any(player => player.WorkerId == destinationId && player.IsLoaded),
                    "The destination is no longer occupied. Recheck the arrival route.");
                string pilot = pilotId ?? ownerId;
                Need(characterCheckpoints.ContainsKey(pilot), "An authorized pilot must be among the arriving players.");
                if (!draft.Vessels.TryGetValue(vesselId, out var vessel))
                {
                    Need(pilot == ownerId, "Only the owner can register the arriving submarine.");
                    vessel = new Vessel(vesselId, ownerId, sourceId, null, vesselCheckpoint);
                    draft.Vessels.Add(vesselId, vessel);
                }
                Need(vessel.OwnerId == ownerId && vessel.WorkerId == sourceId && MayPilotVessel(draft, AvailablePlayer(draft, pilot), vessel),
                    "That player cannot land this submarine.");
                foreach (var playerId in characterCheckpoints.Keys)
                {
                    var player = AvailablePlayer(draft, playerId);
                    Need(player.IsLoaded && player.WorkerId == sourceId &&
                        (player.VesselId is null || player.VesselId == vesselId), "An arriving player is not loaded on this voyage.");
                    draft.Players[playerId] = player with { VesselId = vesselId };
                }
            }
            var transfer = PrepareTransfer(draft, operationId, sourceId, destinationId, vesselId, vesselCheckpoint,
                characterCheckpoints, checkpointLives: checkpointLives, allowReturn: requireOccupiedDestination);
            if (!requireOccupiedDestination || transfer.RequiresOccupiedDestination) { return transfer; }
            return draft.Transfers[transfer.Id] = transfer with { RequiresOccupiedDestination = true };
        });
    }

    public Transfer PrepareWorkerDeparture(Guid operationId, Guid sourceId, string routeId,
        string vesselId, string ownerId, string pilotId, string vesselCheckpoint,
        IReadOnlyDictionary<string, string> characterCheckpoints, bool provisionVessel = false,
        IEnumerable<string>? missionIds = null, string? missionCheckpoint = null, bool requireSourceSplit = false,
        IReadOnlyDictionary<string, long>? checkpointLives = null, Guid? occupiedVoyage = null) => Change(draft =>
    {
        var missions = (missionIds ?? []).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (!draft.Transfers.ContainsKey(operationId))
        {
            var source = RequireCurrentWorker(draft, sourceId);
            Need(source.CityId is not null && draft.Routes.TryGetValue(routeId, out var route) && route.From == source.CityId,
                "Choose an open route from this station.");
            Need(!HasPendingMove(draft, sourceId) && !IsMovingInto(draft, null, routeId), "A server is already changing to that area.");
            if (occupiedVoyage is Guid target)
            {
                var destination = RequireCurrentWorker(draft, target);
                Need(SameArea(draft, null, routeId, destination.CityId, destination.RouteId) && !HasPendingMove(draft, target),
                    "The destination is no longer hosting this route.");
                Need(!draft.Transfers.Values.Any(transfer => transfer.Source == target &&
                    transfer.LandingCity is not null && transfer.Status == TransferStatus.Prepared),
                    "Wait for the crew that is docking from this voyage.");
                Need(draft.Players.Values.Any(player => player.WorkerId == target && player.IsLoaded),
                    "The voyage emptied. Recheck the departure route.");
            }
            var pilot = AvailablePlayer(draft, pilotId);
            Need(pilot.WorkerId == sourceId && pilot.IsLoaded && draft.Crews[pilot.CrewId].Leader == pilotId,
                "Only the loaded crew leader can depart.");
            if (requireSourceSplit)
            {
                Need(draft.Vessels.Values.Any(vessel => vessel.WorkerId == sourceId && vessel.Id != vesselId) ||
                    draft.Players.Values.Any(player => player.WorkerId == sourceId && player.IsLoaded && player.CrewId != pilot.CrewId),
                    "The other crew has left the source. Recheck the departure route.");
                var idle = draft.Workers.Values.Where(worker => worker.Status is WorkerStatus.Ready or WorkerStatus.Starting &&
                    SameArea(draft, null, routeId, worker.CityId, worker.RouteId)).ToArray();
                Need(idle.All(worker => worker.Status == WorkerStatus.Ready && CanRetireIdleWorker(draft, worker.Id)),
                    "Another worker is already on the voyage route. Recheck the departure route.");
                foreach (var worker in idle) { DrainIfEmpty(draft, worker.Id); }
            }
            var crew = draft.Players.Values.Where(player => player.CrewId == pilot.CrewId).ToArray();
            Need(crew.All(player => player.WorkerId == sourceId),
                "Your entire crew must be assigned to this station before departure.");
            Need(crew.Select(player => player.Id).ToHashSet(StringComparer.Ordinal).SetEquals(characterCheckpoints.Keys),
                "The departure checkpoints must cover exactly the departing crew.");
            Need(characterCheckpoints.Values.All(checkpoint => !string.IsNullOrWhiteSpace(checkpoint)),
                "Each departing crew member needs a saved character.");
            if (!draft.Vessels.TryGetValue(vesselId, out var vessel))
            {
                Need(provisionVessel && pilotId == ownerId, "This station has no assigned player submarine.");
                Need(!draft.Vessels.Values.Any(other => other.WorkerId == sourceId), "The station already has an assigned submarine.");
                vessel = new Vessel(vesselId, ownerId, sourceId, source.CityId, vesselCheckpoint);
                draft.Vessels.Add(vesselId, vessel);
            }
            Need(vessel.WorkerId == sourceId && vessel.OwnerId == ownerId, "That station does not hold this player's submarine.");
            Need(MayPilotVessel(draft, pilot, vessel), "The crew leader cannot pilot this submarine.");
            foreach (var member in crew)
            {
                var player = AvailablePlayer(draft, member.Id);
                Need(player.IsLoaded || player.Checkpoint == characterCheckpoints[player.Id],
                    "A crew member needs to load into the station so their character can be saved.");
                draft.Players[player.Id] = player with { VesselId = vesselId };
            }
            foreach (var player in draft.Players.Values.Where(player => player.VesselId == vesselId &&
                !characterCheckpoints.ContainsKey(player.Id)).ToArray())
            {
                Need(player.WorkerId == sourceId, "The submarine has an occupant assigned to another worker.");
                draft.Players[player.Id] = AvailablePlayer(draft, player.Id) with { VesselId = null };
            }
            if (occupiedVoyage is Guid existingVoyage)
            {
                var entry = PrepareTransfer(draft, operationId, sourceId, existingVoyage, vesselId, vesselCheckpoint,
                    characterCheckpoints, checkpointLives: checkpointLives, entryRoute: routeId) with
                {
                    DepartingCrew = pilot.CrewId
                };
                return draft.Transfers[operationId] = entry;
            }
            var voyage = CreateWorker(draft, operationId, null, routeId) with
            {
                BootstrapVessel = vesselCheckpoint, MissionIds = missions, MissionCheckpoint = missionCheckpoint,
                MissionWorldRevision = draft.WorldRevision
            };
            draft.Workers[voyage.Id] = voyage;
            var created = PrepareTransfer(draft, operationId, sourceId, operationId, vesselId, vesselCheckpoint,
                characterCheckpoints, startingVoyage: true, checkpointLives: checkpointLives) with { DepartingCrew = pilot.CrewId };
            return draft.Transfers[operationId] = created;
        }
        if (occupiedVoyage is Guid replay)
        {
            return PrepareTransfer(draft, operationId, sourceId, replay, vesselId, vesselCheckpoint,
                characterCheckpoints, checkpointLives: checkpointLives, entryRoute: routeId);
        }
        var assigned = draft.Workers[operationId];
        Need(assigned.RouteId == routeId && assigned.MissionCheckpoint == missionCheckpoint &&
            (assigned.MissionIds ?? []).SequenceEqual(missions, StringComparer.Ordinal),
            "Operation ID belongs to another voyage plan.");
        return PrepareTransfer(draft, operationId, sourceId, operationId, vesselId, vesselCheckpoint, characterCheckpoints,
            startingVoyage: true, checkpointLives: checkpointLives);
    });

    public Transfer ReleaseWorkerHandoff(Guid transferId, Guid sourceId, string? stationCheckpoint = null,
        IReadOnlyDictionary<string, string>? stationCharacters = null, IReadOnlyDictionary<string, long>? checkpointLives = null,
        StationResidentHull? remainingHull = null) => Change(draft =>
    {
        var transfer = draft.Transfers[transferId];
        Need(transfer.Source == sourceId &&
            transfer.Status is TransferStatus.Prepared or TransferStatus.Committed,
            "The source cannot release this handoff.");
        if (transfer.SourceReleased) { return transfer; }
        if (transfer.LandingCity is not null) { RequireCurrentWorker(draft, transfer.Destination); }
        if (transfer.EntryRoute is not null)
        {
            var destination = RequireCurrentWorker(draft, transfer.Destination);
            Need(transfer.EntryBootGeneration == destination.BootGeneration,
                "The occupied voyage is still waiting for a clear entry.");
            if (!draft.Players.Values.Any(player => player.WorkerId == destination.Id && player.IsLoaded))
            {
                return draft.Transfers[transferId] = transfer with { Status = TransferStatus.Cancelled };
            }
        }
        if (transfer.RequiresOccupiedDestination && !draft.Players.Values.Any(player =>
            player.WorkerId == transfer.Destination && player.IsLoaded))
        {
            return draft.Transfers[transferId] = transfer with { Status = TransferStatus.Cancelled };
        }
        if (transfer.Kind == TransferKind.Departure)
        {
            RequireCurrentWorker(draft, transfer.Destination);
            ArgumentException.ThrowIfNullOrWhiteSpace(stationCheckpoint);
            ArgumentNullException.ThrowIfNull(stationCharacters);
            foreach (var (id, checkpoint) in stationCharacters)
            {
                var player = AvailablePlayer(draft, id);
                Need(player.WorkerId == sourceId, "The station cannot checkpoint a character in another session.");
                draft.Players[id] = WithCharacterCheckpoint(player, checkpoint, checkpointLives?.GetValueOrDefault(id) ?? 0);
            }
            var source = draft.Workers[sourceId];
            var residents = draft.Vessels.Values.Where(vessel => vessel.WorkerId == sourceId && vessel.Id != transfer.VesselId).ToArray();
            Need(residents.Length == 0 && remainingHull is null || residents.Length == 1 && remainingHull is not null &&
                residents[0].Id == remainingHull.VesselId && residents[0].Revision == remainingHull.VesselRevision &&
                remainingHull.Archive.EndsWith(".sub", StringComparison.Ordinal) &&
                Guid.TryParseExact(remainingHull.Archive[..^4], "N", out _),
                "The station restart must preserve its other active submarine.");
            if (remainingHull is not null)
            {
                draft.Vessels[remainingHull.VesselId] = residents[0] with { Checkpoint = remainingHull.Archive };
            }
            draft.Workers[sourceId] = source with { StationCheckpoint = stationCheckpoint, HostedStationCheckpoint = null };
        }
        foreach (string id in transfer.Players)
        {
            draft.Players[id] = draft.Players[id] with { IsLoaded = false };
        }
        return draft.Transfers[transferId] = transfer with { SourceReleased = true };
    });

    public Transfer CommitWorkerHandoff(Guid transferId, Guid destinationId, IReadOnlyCollection<string> attachedPlayers)
    {
        lock (gate)
        {
            var transfer = state.Transfers[transferId];
            Need(transfer.SourceReleased, "The roster is still present at the source.");
            Need(transfer.EntryRoute is null || transfer.Status == TransferStatus.Committed || transfer.EntryHullSpawned &&
                transfer.EntryBootGeneration == state.Workers[destinationId].BootGeneration,
                "The incoming hull has not spawned in the occupied voyage.");
            return CommitTransfer(transferId, destinationId, attachedPlayers, allowLateCrew: transfer.DepartingCrew is not null);
        }
    }

    public Transfer ConfirmVoyageEntry(Guid transferId, Guid destinationId, long bootGeneration, bool spawned,
        string? residentVessel = null, string? residentCheckpoint = null) => Change(draft =>
    {
        var transfer = draft.Transfers[transferId];
        var worker = RequireCurrentWorker(draft, destinationId);
        Need(transfer.Destination == destinationId && transfer.EntryRoute is not null &&
            transfer.Status == TransferStatus.Prepared && bootGeneration == worker.BootGeneration,
            "This worker does not own the pending voyage entry.");
        Need(spawned == transfer.SourceReleased, "The entry must be cleared before release and spawned after release.");
        if (residentVessel is not null || residentCheckpoint is not null)
        {
            var vessel = draft.Vessels[residentVessel ?? throw new InvalidOperationException("Missing resident vessel.")];
            Need(!spawned && vessel.WorkerId == destinationId && vessel.Loss is null &&
                residentCheckpoint is not null && residentCheckpoint.EndsWith(".sub", StringComparison.Ordinal) &&
                Guid.TryParseExact(residentCheckpoint[..^4], "N", out _), "The resident recovery hull is invalid.");
            draft.Vessels[vessel.Id] = vessel with { Checkpoint = residentCheckpoint! };
            draft.Workers[worker.Id] = worker with { VoyageRecoveryHull = residentCheckpoint };
        }
        return draft.Transfers[transferId] = transfer with { EntryBootGeneration = bootGeneration, EntryHullSpawned = spawned };
    });

    public Transfer RejectWorkerHandoff(Guid transferId, Guid destinationId) => Change(draft =>
    {
        var transfer = draft.Transfers[transferId];
        Need(transfer.Destination == destinationId, "The worker cannot reject another worker's handoff.");
        Need(transfer.Status != TransferStatus.Committed, "The handoff is already committed.");
        Need(transfer.Kind == TransferKind.Arrival && transfer.LandingCity is null || !transfer.SourceReleased,
            "The departing hull has already been released.");
        var cancelled = draft.Transfers[transferId] = transfer with { Status = TransferStatus.Cancelled };
        DrainIfEmpty(draft, destinationId);
        return cancelled;
    });

    public void RestartStation(Guid workerId) => Change(draft =>
    {
        var worker = draft.Workers[workerId];
        Need(worker.CityId is not null && worker.StationCheckpoint is not null &&
            worker.Status is WorkerStatus.Ready or WorkerStatus.Starting, "The station has no restart checkpoint.");
        draft.RoundMoves.Remove(workerId);
        foreach (var swap in draft.SubmarineSwaps.Values.Where(swap => swap.WorkerId == workerId &&
            swap.Status is SubmarineSwapStatus.AwaitingApproval or SubmarineSwapStatus.Approved).ToArray())
        {
            draft.SubmarineSwaps[swap.Id] = swap with { Status = SubmarineSwapStatus.Cancelled };
        }
        foreach (var player in draft.Players.Values.Where(player => player.WorkerId == workerId).ToArray())
        {
            draft.Players[player.Id] = player with { IsLoaded = false };
        }
        return draft.Workers[workerId] = worker with
        {
            Status = WorkerStatus.Starting, AppliedWorldRevision = -1, BootGeneration = worker.BootGeneration + 1, HostSuspended = false
        };
    });

    public void RecoverManagedWorker(Guid workerId, bool persistentHost = false, bool unexpectedExit = false) => Change(draft =>
    {
        ReleaseNpcEncounters(draft, workerId);
        var worker = draft.Workers[workerId];
        draft.RoundMoves.Remove(workerId);
        if (worker.Status is WorkerStatus.Draining or WorkerStatus.Stopped)
        {
            return draft.Workers[workerId] = worker with { Status = WorkerStatus.Stopped };
        }
        foreach (var player in draft.Players.Values.Where(player => player.WorkerId == workerId).ToArray())
        {
            if (unexpectedExit && worker.Status == WorkerStatus.Ready && !worker.HostSuspended && player.IsLoaded &&
                player.Reconnect is null && !draft.Transfers.Values.Any(transfer => transfer.Status == TransferStatus.Prepared &&
                    transfer.Players.Contains(player.Id)))
            {
                DetachDisconnectedPlayer(draft, worker, player, Guid.NewGuid(), retired: true);
            }
            else { draft.Players[player.Id] = player with { IsLoaded = false }; }
        }
        foreach (var landing in draft.Transfers.Values.Where(transfer => transfer.Source == workerId &&
            transfer.LandingCity is not null && transfer.Status == TransferStatus.Prepared).ToArray())
        {
            draft.Transfers[landing.Id] = landing.SourceReleased
                ? landing with { SourceHullRetired = true }
                : landing with { Status = TransferStatus.Cancelled };
            if (!landing.SourceReleased) { DrainIfEmpty(draft, landing.Destination); }
        }
        var stationLanding = draft.Transfers.Values.SingleOrDefault(transfer => transfer.Destination == workerId &&
            transfer.DockAtDestination && transfer.Status == TransferStatus.Prepared);
        if (stationLanding is { SourceReleased: false })
        {
            draft.Transfers[stationLanding.Id] = stationLanding with { Status = TransferStatus.Cancelled };
        }
        var incoming = draft.Transfers.Values.SingleOrDefault(transfer => transfer.Kind == TransferKind.Departure && transfer.EntryRoute is null &&
            transfer.Destination == workerId && transfer.Status == TransferStatus.Prepared);
        if (incoming is { SourceReleased: false })
        {
            draft.Transfers[incoming.Id] = incoming with { Status = TransferStatus.Cancelled };
        }
        var replacement = draft.Vessels.Values.Where(vessel => vessel.Loss is { WorkerId: var host, ReplacementId: not null } && host == workerId)
            .Select(vessel => draft.Vessels.GetValueOrDefault(vessel.Loss!.ReplacementId!))
            .Where(vessel => vessel is not null && vessel.WorkerId == workerId && vessel.Loss is null)
            .OrderBy(vessel => vessel!.Id, StringComparer.Ordinal).FirstOrDefault();
        string? voyageRecovery = null;
        var fleet = GetRecoverableFleet(draft, worker);
        var releasedHulls = draft.Transfers.Values.Where(transfer => transfer.Source == workerId &&
            transfer.Status == TransferStatus.Prepared && transfer.SourceReleased).ToArray();
        var assignedHulls = persistentHost && worker.RouteId is not null
            ? draft.Vessels.Values.Where(vessel => vessel.WorkerId == workerId && vessel.Loss is null &&
                releasedHulls.All(transfer => transfer.VesselId != vessel.Id)).ToArray() : [];
        if (fleet is null && assignedHulls.Length > 0 && assignedHulls.All(hull => IsHullArchive(hull.Checkpoint)) &&
            incoming is not { SourceReleased: true })
        {
            fleet = assignedHulls.OrderBy(hull => hull.Checkpoint != worker.BootstrapVessel)
                .ThenBy(hull => hull.Id, StringComparer.Ordinal)
                .Select(hull => new VoyageHullCheckpoint(hull.Id, hull.Checkpoint, hull.Revision, 0, 0, false)).ToArray();
        }
        if (worker.VoyageRecoveryHull is { } recovery &&
            draft.Transfers.Values.Any(transfer => transfer.Destination == workerId && transfer.EntryRoute is not null &&
                transfer.Status == TransferStatus.Prepared && transfer.SourceReleased) &&
            draft.Vessels.Values.Count(vessel => vessel.WorkerId == workerId && vessel.Loss is null) == 1 &&
            draft.Vessels.Values.Any(vessel => vessel.WorkerId == workerId && vessel.Checkpoint == recovery))
        {
            voyageRecovery = recovery;
        }
        string? bootstrap = worker.BootstrapVessel;
        bool releasedInbound = incoming is { SourceReleased: true } || stationLanding is { SourceReleased: true };
        if (!releasedInbound && !(persistentHost && worker.CityId is not null))
        {
            bootstrap = fleet?[0].Archive ?? voyageRecovery ?? replacement?.Checkpoint ??
                    (persistentHost && assignedHulls.Length == 0 && releasedHulls.Length == 0 ? bootstrap : null);
        }
        return draft.Workers[workerId] = worker with
        {
            Status = releasedInbound || fleet is not null || voyageRecovery is not null || replacement is not null ||
                persistentHost && (worker.CityId is not null || bootstrap is not null)
                ? WorkerStatus.Starting : WorkerStatus.Stopped,
            BootstrapVessel = bootstrap,
            VoyageFleet = fleet ?? worker.VoyageFleet, RecoveringFleet = fleet is not null ||
                persistentHost && worker.CityId is not null && worker.HostedStationCheckpoint is not null && worker.VoyageFleet is { Length: > 1 },
            AppliedWorldRevision = -1, BootGeneration = worker.BootGeneration + 1, HostSuspended = false
        };
    });
}
