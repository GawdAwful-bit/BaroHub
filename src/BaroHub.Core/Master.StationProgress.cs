namespace BaroHub;

public sealed partial class Master
{
    public City PublishStationProgress(Guid workerId, long basedOnRevision, string stationCheckpoint,
        string? cityId = null, long bootGeneration = 0, string? previousStationProgress = null, string? claimantId = null,
        bool ownershipLost = false) => Change(draft =>
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stationCheckpoint);
        var worker = draft.Workers[workerId];
        Need(worker.CityId is not null && worker.Status == WorkerStatus.Ready && worker.BootGeneration == bootGeneration,
            "Only a ready station worker can publish its outpost.");
        var city = draft.Cities[worker.CityId!];
        Need(cityId is null || city.Id == cityId, "The worker has left the station in the checkpoint.");
        if (city.StationProgressCheckpoint == stationCheckpoint) { return city; }
        if (cityId is null)
        {
            Need(!stationCheckpoint.EndsWith(".xml", StringComparison.Ordinal) && claimantId is null && !ownershipLost &&
                basedOnRevision == draft.WorldRevision && worker.AppliedWorldRevision == basedOnRevision,
                "Station checkpoint was captured against an older world revision.");
        }
        else
        {
            Need(stationCheckpoint.EndsWith(".xml", StringComparison.Ordinal) && basedOnRevision >= 0 && basedOnRevision <= draft.WorldRevision &&
                city.StationProgressCheckpoint == previousStationProgress,
                "The station checkpoint is based on a different saved version of this station.");
            if (ownershipLost)
            {
                Need(claimantId is null && city.OwnerId is not null, "Invalid station ownership change.");
                draft.Cities[city.Id] = city with { OwnerId = null, PosseId = null };
            }
            else if (claimantId is not null)
            {
                var claimant = AvailablePlayer(draft, claimantId);
                // The trusted worker records the authenticated actor at the native claim event.
                // They may have disconnected while their immutable checkpoint was in flight.
                Need(claimant.WorkerId == workerId && (city.OwnerId is null || city.OwnerId == claimantId),
                    "The station claim requires its authenticated player at this station.");
                city = draft.Cities[city.Id] = city with { OwnerId = claimantId };
            }
        }
        if (simulation is not IStationProgressSimulation stationWorld)
        {
            throw new InvalidOperationException("This authority cannot merge native station checkpoints.");
        }
        stationWorld.MergeStationProgress(draft, city.Id, stationCheckpoint);
        draft.WorldRevision++;
        return draft.Cities[city.Id] = draft.Cities[city.Id] with { StationProgressCheckpoint = stationCheckpoint };
    });
}
