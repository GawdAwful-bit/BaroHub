namespace BaroHub;

public sealed partial class Master
{
    public TravelDecision ReserveRoundMove(Guid operationId, Guid workerId, string? pilotId, string? routeId,
        bool provisionVessel, string? vesselId = null, string? landingCity = null) => Change(draft =>
    {
        if (draft.RoundMoves.TryGetValue(workerId, out var prior) && prior.Id == operationId)
        {
            Need(prior.Pilot == pilotId && prior.RouteId == routeId &&
                (landingCity is null || prior.CityId == landingCity), "Round move ID belongs to another destination.");
            return new TravelDecision(TravelDisposition.StayOnWorker, workerId);
        }

        var source = RequireCurrentWorker(draft, workerId);
        Need(prior is null || prior.Completed, "This server already has a round move in progress.");
        Need(!IsMovingInto(draft, source.CityId, source.RouteId, except: workerId), "This area is reserved for an arriving server.");
        Need(!draft.Transfers.Values.Any(transfer => transfer.Status == TransferStatus.Prepared &&
            (transfer.Source == workerId || transfer.Destination == workerId)), "Wait for the current handoff to finish.");
        var roster = draft.Players.Values.Where(player => player.WorkerId == workerId).ToArray();
        var activeVessels = draft.Vessels.Values.Where(vessel => vessel.WorkerId == workerId).ToArray();
        bool split = false;
        string? cityId = null;
        if (source.CityId is not null)
        {
            Need(routeId is not null && draft.Routes.TryGetValue(routeId, out var route) && route.From == source.CityId,
                "Choose a route from this station.");
            Need(pilotId is not null && draft.Players.TryGetValue(pilotId, out var pilot) && pilot.WorkerId == workerId && pilot.IsLoaded &&
                draft.Crews[pilot.CrewId].Leader == pilotId, "Only the loaded crew leader can start a voyage.");
            var leader = draft.Players[pilotId!];
            Need(draft.Players.Values.Where(player => player.CrewId == leader.CrewId).All(player => player.WorkerId == workerId),
                "Your entire crew must be assigned to this station before departure.");
            var selected = vesselId is null ? activeVessels.Length == 1 ? activeVessels[0] : null
                : activeVessels.FirstOrDefault(vessel => vessel.Id == vesselId);
            Need(activeVessels.Length == 0 && provisionVessel || selected is not null &&
                MayPilotVessel(draft, leader, selected) && !IsReservedForSwap(draft, selected.Id),
                "Your crew needs its player's submarine at the station berth.");
            var otherCrews = roster.Where(player => player.CrewId != leader.CrewId).ToArray();
            split = activeVessels.Length > 1 || otherCrews.Any(player => player.IsLoaded);
            if (!split && otherCrews.Length != 0) { return new(TravelDisposition.Wait); }
        }
        else
        {
            Need(routeId is null && pilotId is null && source.RouteId is not null, "Only a voyage can move into its end station.");
            Need(activeVessels.Length <= 1, "Independent hulls must leave this voyage separately.");
            var voyage = draft.Routes[source.RouteId!];
            Need(landingCity is null || landingCity == voyage.From || landingCity == voyage.To,
                "The station must be at an end of this voyage.");
            cityId = landingCity ?? voyage.To;
        }
        if (IsMovingInto(draft, cityId, routeId)) { return new(TravelDisposition.Wait); }

        var candidates = draft.Workers.Values.Where(worker => worker.Id != workerId &&
            worker.Status is WorkerStatus.Ready or WorkerStatus.Starting &&
            SameArea(draft, cityId, routeId, worker.CityId, worker.RouteId)).ToArray();
        var occupied = candidates.FirstOrDefault(candidate => draft.Players.Values.Any(player =>
            player.WorkerId == candidate.Id && player.IsLoaded));
        if (occupied is not null)
        {
            if (occupied.Status != WorkerStatus.Ready || occupied.AppliedWorldRevision != draft.WorldRevision ||
                HasPendingMove(draft, occupied.Id)) { return new(TravelDisposition.Wait); }
            return new(TravelDisposition.JoinOccupiedWorker, occupied.Id);
        }

        // An unused warm worker can be retired. A worker holding unsaved or assigned gameplay state
        // must first hand that state back to the authority before another process claims the area.
        if (candidates.Length > 1 || candidates.Any(candidate => candidate.Status == WorkerStatus.Starting ||
            !CanRetireIdleWorker(draft, candidate.Id))) { return new(TravelDisposition.Wait); }
        if (split) { return new(TravelDisposition.SplitSource); }

        draft.RoundMoves[workerId] = new RoundMove(operationId, workerId, cityId, routeId, pilotId, candidates.SingleOrDefault()?.Id);
        return new(TravelDisposition.StayOnWorker, workerId);
    });

    public Worker CompleteRoundMove(Guid operationId, Guid workerId, long worldRevision) => Change(draft =>
    {
        var move = RequireRoundMove(draft, operationId, workerId);
        var worker = draft.Workers[workerId];
        if (move.Completed) { return worker; }
        Need(worker.Status == WorkerStatus.Ready && worldRevision == draft.WorldRevision,
            "Apply the latest world revision before completing the round move.");
        if (move.IdleDestination is Guid idle)
        {
            Need(CanRetireIdleWorker(draft, idle), "The idle destination acquired gameplay state during the round move.");
            DrainIfEmpty(draft, idle);
        }
        var vessels = draft.Vessels.Values.Where(vessel => vessel.WorkerId == workerId).ToArray();
        if (vessels.Length == 0 && move.Pilot is { } pilot)
        {
            string vesselId = $"station-{workerId:N}";
            if (draft.Vessels.ContainsKey(vesselId)) { vesselId = $"station-{operationId:N}"; }
            draft.Vessels.Add(vesselId, new Vessel(vesselId, pilot, workerId, null, string.Empty));
            vessels = [draft.Vessels[vesselId]];
        }
        foreach (var vessel in vessels)
        {
            draft.Vessels[vessel.Id] = vessel with
            {
                Berth = move.CityId,
                OperatingCrewId = move.Pilot is { } pilotId && (vessel.PosseId is not null || vessel.OperatingCrewId is not null)
                    ? draft.Players[pilotId].CrewId : null
            };
        }
        if (move.Pilot is { } leader && vessels.Length == 1)
        {
            var crew = draft.Players[leader].CrewId;
            foreach (var player in draft.Players.Values.Where(player => player.CrewId == crew && player.WorkerId == workerId).ToArray())
            {
                draft.Players[player.Id] = player with { VesselId = vessels[0].Id };
            }
        }
        draft.RoundMoves[workerId] = move with { Completed = true };
        return draft.Workers[workerId] = worker with
        {
            CityId = move.CityId, RouteId = move.RouteId, AppliedWorldRevision = worldRevision,
            StationCheckpoint = null, HostedStationCheckpoint = null, BootstrapVessel = null, StartWithEmptyBerth = false,
            MissionIds = null, MissionCheckpoint = null, MissionWorldRevision = -1, VoyageRecoveryHull = null,
            VoyageFleet = null, RecoveringFleet = false
        };
    });

    public void CancelRoundMove(Guid operationId, Guid workerId) => Change(draft =>
    {
        Need(!RequireRoundMove(draft, operationId, workerId).Completed, "The round move has already completed.");
        return draft.RoundMoves.Remove(workerId);
    });

    private static RoundMove RequireRoundMove(Campaign draft, Guid id, Guid workerId)
    {
        Need(draft.RoundMoves.TryGetValue(workerId, out var move) && move.Id == id, "The worker has no matching round move.");
        return move!;
    }

    private static bool HasPendingMove(Campaign draft, Guid workerId) =>
        draft.RoundMoves.TryGetValue(workerId, out var move) && !move.Completed;

    private static bool IsMovingInto(Campaign draft, string? cityId, string? routeId, Guid except = default) =>
        draft.RoundMoves.Values.Any(move => !move.Completed && move.WorkerId != except &&
            SameArea(draft, cityId, routeId, move.CityId, move.RouteId));

    private static bool SameArea(Campaign draft, string? city, string? route, string? otherCity, string? otherRoute)
    {
        if (city is not null) { return city == otherCity; }
        if (route is null || otherRoute is null) { return false; }
        var a = draft.Routes[route];
        var b = draft.Routes[otherRoute];
        return a.From == b.From && a.To == b.To || a.From == b.To && a.To == b.From;
    }

    private static bool CanRetireIdleWorker(Campaign draft, Guid workerId, bool carryStationCheckpoint = false) =>
        !HasPendingMove(draft, workerId) && (carryStationCheckpoint || draft.Workers[workerId].StationCheckpoint is null) &&
        !draft.Players.Values.Any(player => player.WorkerId == workerId) &&
        !draft.Vessels.Values.Any(vessel => vessel.WorkerId == workerId) &&
        !draft.Ships.Values.Any(ship => ship.Status == ShipStatus.Intercepted && ship.EncounterWorker == workerId) &&
        !draft.Transfers.Values.Any(transfer => transfer.Status == TransferStatus.Prepared &&
            (transfer.Source == workerId || transfer.Destination == workerId));
}
