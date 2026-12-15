namespace BaroHub;

public sealed partial class Master
{
    public void ConfirmLandingRetirement(Guid operationId, Guid sourceId, long bootGeneration) => Change(draft =>
    {
        var worker = draft.Workers[sourceId];
        var transfer = draft.Transfers[operationId];
        Need(worker.Status == WorkerStatus.Ready && worker.BootGeneration == bootGeneration && transfer.Source == sourceId &&
            transfer.LandingCity is not null && transfer.SourceReleased && transfer.Status != TransferStatus.Cancelled,
            "This process has no released hull to retire.");
        return draft.Transfers[operationId] = transfer with { SourceHullRetired = true };
    });

    public Transfer PrepareSharedLanding(Guid operationId, Guid sourceId, string cityId, string vesselId, string ownerId,
        string vesselCheckpoint, IReadOnlyDictionary<string, string> checkpoints, long bootGeneration,
        IReadOnlyDictionary<string, long>? checkpointLives = null, VoyageHullCheckpoint[]? voyageFleet = null,
        IReadOnlyDictionary<string, string>? residents = null, string? pilotId = null) => Change(draft =>
    {
        if (draft.Transfers.TryGetValue(operationId, out var existing))
        {
            return PrepareTransfer(draft, operationId, sourceId, existing.Destination, vesselId, vesselCheckpoint,
                checkpoints, landingCity: cityId, dockAtDestination: existing.DockAtDestination);
        }
        var source = RequireCurrentWorker(draft, sourceId);
        Need(source.BootGeneration == bootGeneration && source.RouteId is not null, "This voyage round is no longer hosted here.");
        var route = draft.Routes[source.RouteId!];
        Need(route.From == cityId || route.To == cityId, "Land at an outpost on this voyage.");
        Need(!HasPendingMove(draft, sourceId) && !IsMovingInto(draft, cityId, null), "A server is already changing areas.");
        Need(!draft.Transfers.Values.Any(transfer => transfer.Status == TransferStatus.Prepared &&
            (transfer.Source == sourceId || transfer.Destination == sourceId)), "Wait for the current voyage handoff to finish.");
        var vessel = draft.Vessels[vesselId];
        Need(vessel.WorkerId == sourceId && vessel.OwnerId == ownerId && vessel.Loss is null,
            "This voyage does not host the docked submarine.");
        Need(draft.Vessels.Values.Any(other => other.Id != vesselId && other.WorkerId == sourceId && other.Loss is null),
            "The last submarine can use the native voyage transition.");
        var pilot = AvailablePlayer(draft, pilotId ?? ownerId);
        Need(pilot.IsLoaded && pilot.WorkerId == sourceId && MayPilotVessel(draft, pilot, vessel), "An authorized pilot must be loaded aboard.");
        var crew = draft.Players.Values.Where(player => player.CrewId == pilot.CrewId).ToArray();
        Need(crew.Select(member => member.Id).ToHashSet(StringComparer.Ordinal).SetEquals(checkpoints.Keys) &&
            crew.All(member => member.WorkerId == sourceId && (member.IsLoaded || member.Checkpoint == checkpoints[member.Id])),
            "The entire assigned crew needs its own character checkpoint.");
        if (voyageFleet is not null)
        {
            Need(voyageFleet.Any(hull => hull.VesselId == vesselId && hull.Archive == vesselCheckpoint),
                "The docking submarine must match the fleet checkpoint.");
            SaveVoyageFleet(draft, source, voyageFleet, residents ?? new Dictionary<string, string>(), checkpointLives);
        }
        foreach (var member in crew) { draft.Players[member.Id] = member with { VesselId = vesselId }; }
        foreach (var passenger in draft.Players.Values.Where(player =>
            player.VesselId == vesselId && player.CrewId != pilot.CrewId).ToArray())
        {
            Need(passenger.WorkerId == sourceId, "The submarine has a passenger assigned to another worker.");
            draft.Players[passenger.Id] = AvailablePlayer(draft, passenger.Id) with { VesselId = null };
        }

        var candidates = draft.Workers.Values.Where(worker => worker.CityId == cityId &&
            worker.Status is WorkerStatus.Ready or WorkerStatus.Starting).ToArray();
        Need(candidates.Length <= 1, "The station has competing workers.");
        var destination = candidates.SingleOrDefault();
        bool occupied = destination is not null && draft.Players.Values.Any(player => player.WorkerId == destination.Id && player.IsLoaded);
        bool reuse = destination is not null && !CanRetireIdleWorker(draft, destination.Id, carryStationCheckpoint: true);
        if (reuse)
        {
            Need(!HasPendingMove(draft, destination!.Id), "The station is already changing areas.");
            RequireCurrentWorker(draft, destination.Id);
        }
        else
        {
            if (destination is not null)
            {
                Need(destination.Status == WorkerStatus.Ready, "Wait for the station worker to finish starting.");
                DrainIfEmpty(draft, destination.Id);
            }
            destination = CreateWorker(draft, operationId, cityId, null) with
            {
                BootstrapVessel = vesselCheckpoint,
                StationCheckpoint = destination?.StationCheckpoint,
                HostedStationCheckpoint = destination?.HostedStationCheckpoint
            };
            draft.Workers[destination.Id] = destination;
        }
        var transfer = PrepareTransfer(draft, operationId, sourceId, destination!.Id, vesselId, vesselCheckpoint, checkpoints,
            checkpointLives: checkpointLives, landingCity: cityId, dockAtDestination: !reuse) with
        {
            RequiresOccupiedDestination = occupied,
            DepartingCrew = pilot.CrewId
        };
        return draft.Transfers[operationId] = transfer;
    });
}
