namespace BaroHub;

public sealed partial class Master
{
    public Vessel RecordVesselLoss(Guid workerId, string vesselId, long revision, long bootGeneration, string nativeName,
        string? recoveryCheckpoint = null) => Change(draft =>
    {
        var vessel = draft.Vessels[vesselId];
        if (vessel.Loss is not null) { return vessel; }
        var worker = draft.Workers[workerId];
        Need(vessel.WorkerId == workerId && vessel.Revision == revision &&
            worker.Status == WorkerStatus.Ready && worker.BootGeneration == bootGeneration,
            "Only the current worker can record the loss of this submarine.");
        ArgumentException.ThrowIfNullOrWhiteSpace(nativeName);
        var transfers = draft.Transfers.Values.Where(transfer => transfer.VesselId == vesselId).ToArray();
        var swappedArchives = draft.SubmarineSwaps.Values.Where(swap =>
            swap.OutgoingId == vesselId && swap.Status == SubmarineSwapStatus.Applied).Select(swap => $"{swap.Id:N}.sub");
        var archives = transfers.Select(transfer => transfer.VesselCheckpoint).Concat(swappedArchives).Append(vessel.Checkpoint)
            .Where(checkpoint => !string.IsNullOrWhiteSpace(checkpoint)).Distinct(StringComparer.Ordinal).ToArray();
        foreach (var transfer in transfers.Where(transfer => transfer.Status == TransferStatus.Prepared))
        {
            draft.Transfers[transfer.Id] = transfer with { Status = TransferStatus.Cancelled };
            if (draft.Workers[transfer.Destination].BootstrapVessel == transfer.VesselCheckpoint)
            {
                var destination = draft.Workers[transfer.Destination];
                draft.Workers[destination.Id] = destination with { BootstrapVessel = null };
            }
            DrainIfEmpty(draft, transfer.Destination);
        }
        foreach (var swap in draft.SubmarineSwaps.Values.Where(swap =>
                     (swap.OutgoingId == vesselId || swap.IncomingId == vesselId) &&
                     swap.Status is SubmarineSwapStatus.AwaitingApproval or SubmarineSwapStatus.Approved).ToArray())
        {
            draft.SubmarineSwaps[swap.Id] = swap with { Status = SubmarineSwapStatus.Cancelled };
        }
        if (draft.RoundMoves.TryGetValue(workerId, out var move) && !move.Completed) { draft.RoundMoves.Remove(workerId); }
        foreach (var player in draft.Players.Values.Where(player => player.VesselId == vesselId).ToArray())
        {
            draft.Players[player.Id] = player with { VesselId = null };
        }
        if (worker.BootstrapVessel is { } bootstrap && archives.Contains(bootstrap, StringComparer.Ordinal))
        {
            draft.Workers[workerId] = worker with { BootstrapVessel = null };
        }
        string? replacementId = null;
        if (recoveryCheckpoint is { } recovery)
        {
            Need(recovery.EndsWith(".sub", StringComparison.Ordinal) &&
                Guid.TryParseExact(recovery[..^4], "N", out _), "The recovery hull needs its own checkpoint.");
            Need(!archives.Contains(recovery, StringComparer.Ordinal), "An old submarine archive cannot be used for recovery.");
            replacementId = $"recovered-{recovery[..^4]}";
            draft.Vessels.Add(replacementId, new Vessel(replacementId, vessel.OwnerId, workerId, vessel.Berth, recovery,
                PosseId: vessel.PosseId, OperatingCrewId: vessel.OperatingCrewId));
        }
        return draft.Vessels[vesselId] = vessel with
        {
            WorkerId = null, Berth = null, Checkpoint = string.Empty, Revision = checked(revision + 1),
            Loss = new VesselLoss(workerId, nativeName, archives, draft.Shift, replacementId)
        };
    });
}
