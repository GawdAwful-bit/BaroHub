namespace BaroHub;

public sealed partial class Master
{
    // The station worker reports docking for a particular live hull.
    public Vessel SetVesselDocked(string vesselId, Guid workerId, bool docked) => Change(draft =>
    {
        var worker = draft.Workers[workerId];
        var vessel = draft.Vessels[vesselId];
        Need(worker.Status == WorkerStatus.Ready && worker.CityId is not null && vessel.WorkerId == workerId,
            "Vessel is not live at this station.");
        string? berth = docked ? worker.CityId : null;
        if (vessel.Berth == berth) { return vessel; }
        Need(!IsReservedForSwap(draft, vesselId), "Vessel is reserved for a station swap.");
        return draft.Vessels[vesselId] = vessel with { Berth = berth, Revision = vessel.Revision + 1 };
    });

    // The station plugin validates the terminal interaction before forwarding the authenticated player.
    public SubmarineSwap RequestSubmarineSwap(Guid operationId, Guid workerId, string requesterId,
        string? outgoingId, string incomingId, long? bootGeneration = null) => Change(draft =>
    {
        var worker = draft.Workers[workerId];
        RequireSwapGeneration(worker, bootGeneration);
        if (draft.SubmarineSwaps.TryGetValue(operationId, out var existing))
        {
            Need(existing.WorkerId == workerId && existing.RequestedBy == requesterId &&
                existing.OutgoingId == outgoingId && existing.IncomingId == incomingId, "Operation ID is already in use.");
            return existing;
        }

        Need(operationId != Guid.Empty, "The station swap needs an operation ID.");
        Need(worker.CityId is not null, "Submarine swaps require a station.");
        var outgoing = outgoingId is null ? null : draft.Vessels[outgoingId];
        var incoming = draft.Vessels[incomingId];
        string approver = outgoing is null ? requesterId : draft.SubmarineSwapApprover(outgoing, workerId, requesterId)
            ?? throw new InvalidOperationException("The docked submarine needs its owner or a posse member at the station to respond.");
        var request = new SubmarineSwap(operationId, workerId, worker.CityId!, requesterId, approver,
            outgoingId, outgoing?.Revision ?? 0, incomingId, incoming.Revision,
            approver == requesterId ? SubmarineSwapStatus.Approved : SubmarineSwapStatus.AwaitingApproval, worker.BootGeneration);
        ValidateSwap(draft, request);
        Need(!IsReservedForSwap(draft, outgoingId) && !IsReservedForSwap(draft, incomingId),
            "A vessel is already reserved for another swap.");
        draft.SubmarineSwaps.Add(operationId, request);
        return request;
    });

    public SubmarineSwap RespondToSubmarineSwap(Guid operationId, string ownerId, bool approve,
        Guid? workerId = null, long? bootGeneration = null) => Change(draft =>
    {
        var swap = draft.SubmarineSwaps[operationId];
        Need(workerId is null || swap.WorkerId == workerId, "This swap belongs to another station worker.");
        RequireSwapGeneration(draft.Workers[swap.WorkerId], bootGeneration);
        Need(swap.OwnerId == ownerId, "Only the outgoing submarine's owner can respond.");
        var decision = approve ? SubmarineSwapStatus.Approved : SubmarineSwapStatus.Denied;
        if (swap.Status == decision || (approve && swap.Status == SubmarineSwapStatus.Applied)) { return swap; }
        Need(swap.Status == SubmarineSwapStatus.AwaitingApproval, "This swap already has a decision.");
        if (approve)
        {
            ValidateSwap(draft, swap);
            Need(!IsReservedForSwap(draft, swap.OutgoingId) && !IsReservedForSwap(draft, swap.IncomingId),
                "A vessel is already reserved for another swap.");
        }
        return draft.SubmarineSwaps[operationId] = swap with { Status = decision };
    });

    // The station stages its replacement while controls are frozen. Only the outgoing hull can
    // supply a new checkpoint. The incoming hull keeps its original stored equipment and cargo.
    public SubmarineSwap ApplySubmarineSwap(Guid operationId, Guid workerId, string? outgoingCheckpoint,
        string? stationCheckpoint = null, IReadOnlyDictionary<string, string>? stationCharacters = null,
        long? bootGeneration = null, IReadOnlyDictionary<string, long>? checkpointLives = null) => Change(draft =>
    {
        var swap = draft.SubmarineSwaps[operationId];
        Need(swap.WorkerId == workerId, "This swap belongs to another station worker.");
        var worker = draft.Workers[workerId];
        RequireSwapGeneration(worker, bootGeneration);
        if (swap.Status == SubmarineSwapStatus.Applied) { return swap; }
        Need(swap.Status == SubmarineSwapStatus.Approved, "The outgoing submarine's owner must approve first.");
        ValidateSwap(draft, swap);
        if (swap.OutgoingId is { } outgoingId)
        {
            var assigned = draft.Players.Values.Where(player => player.VesselId == outgoingId).ToArray();
            Need(!assigned.Any(player => stationCharacters is null || player.IsLoaded && !stationCharacters.ContainsKey(player.Id)),
                "Players must be ashore before the outgoing submarine is berthed.");
            ArgumentException.ThrowIfNullOrWhiteSpace(outgoingCheckpoint);
            var outgoing = draft.Vessels[outgoingId];
            draft.Vessels[outgoing.Id] = outgoing with
            {
                WorkerId = null,
                Checkpoint = outgoingCheckpoint,
                Revision = outgoing.Revision + 1,
                OperatingCrewId = null
            };
            foreach (var player in assigned) { draft.Players[player.Id] = player with { VesselId = null }; }
        }
        if (stationCheckpoint is not null)
        {
            Need(stationCheckpoint == $"{operationId:N}.save", "The station restart checkpoint does not match the swap.");
            ArgumentNullException.ThrowIfNull(stationCharacters);
            Need(stationCharacters.ContainsKey(swap.RequestedBy) && stationCharacters.ContainsKey(swap.OwnerId),
                "Save both submarine owners before restarting the station.");
            foreach (var (id, checkpoint) in stationCharacters)
            {
                var player = AvailablePlayer(draft, id);
                Need(player.WorkerId == workerId, "The station cannot checkpoint a character in another session.");
                draft.Players[id] = WithCharacterCheckpoint(player, checkpoint, checkpointLives?.GetValueOrDefault(id) ?? 0);
            }
            draft.Workers[workerId] = worker with { StationCheckpoint = stationCheckpoint, HostedStationCheckpoint = null, StartWithEmptyBerth = false };
        }
        var incoming = draft.Vessels[swap.IncomingId];
        draft.Vessels[incoming.Id] = incoming with
        {
            WorkerId = workerId,
            Revision = incoming.Revision + 1,
            OperatingCrewId = incoming.PosseId is not null ? draft.Players[swap.RequestedBy].CrewId : null
        };
        return draft.SubmarineSwaps[operationId] = swap with { Status = SubmarineSwapStatus.Applied };
    });

    public SubmarineSwap CancelSubmarineSwap(Guid operationId, Guid workerId, long? bootGeneration = null) => Change(draft =>
    {
        var swap = draft.SubmarineSwaps[operationId];
        Need(swap.WorkerId == workerId, "This swap belongs to another station worker.");
        RequireSwapGeneration(draft.Workers[workerId], bootGeneration);
        Need(swap.Status is SubmarineSwapStatus.AwaitingApproval or SubmarineSwapStatus.Approved or
            SubmarineSwapStatus.Cancelled, "This swap already has an outcome.");
        return draft.SubmarineSwaps[operationId] = swap with { Status = SubmarineSwapStatus.Cancelled };
    });

    private static void ValidateSwap(Campaign draft, SubmarineSwap swap)
    {
        var worker = draft.Workers[swap.WorkerId];
        var incoming = draft.Vessels[swap.IncomingId];
        var requester = AvailablePlayer(draft, swap.RequestedBy);
        var outgoing = swap.OutgoingId is { } outgoingId ? draft.Vessels[outgoingId] : null;
        Need((outgoing is null ? swap.RequestedBy : draft.SubmarineSwapApprover(outgoing, worker.Id, swap.RequestedBy)) == swap.OwnerId,
            "The docked submarine's approver has changed.");
        Need(worker.Status == WorkerStatus.Ready && worker.CityId == swap.CityId && worker.BootGeneration == swap.BootGeneration &&
            !HasPendingMove(draft, worker.Id) && requester.IsLoaded && requester.WorkerId == worker.Id &&
            draft.CanUseSharedVessel(requester.Id, incoming) && requester.VesselId is null,
            "Request an available personal or posse submarine from ashore at this station.");
        Need((outgoing is null ? !draft.Vessels.Values.Any(vessel => vessel.WorkerId == worker.Id)
                : outgoing.WorkerId == worker.Id && outgoing.Berth == swap.CityId && outgoing.Revision == swap.OutgoingRevision) &&
            incoming.WorkerId is null && incoming.Berth == swap.CityId && incoming.Revision == swap.IncomingRevision,
            "The specific submarines are no longer docked and berthed here.");
        Need(!draft.Transfers.Values.Any(transfer => transfer.Status == TransferStatus.Prepared &&
            (transfer.Source == worker.Id || transfer.Destination == worker.Id || transfer.VesselId == incoming.Id)),
            "A vessel is in transit.");
    }

    private static bool IsReservedForSwap(Campaign draft, string? vesselId) => vesselId is not null && draft.SubmarineSwaps.Values.Any(
        swap => swap.Status == SubmarineSwapStatus.Approved && (swap.OutgoingId == vesselId || swap.IncomingId == vesselId));

    private static void RequireSwapGeneration(Worker worker, long? bootGeneration) =>
        Need(bootGeneration is null || worker.BootGeneration == bootGeneration, "The swap command came from a retired station process.");
}
