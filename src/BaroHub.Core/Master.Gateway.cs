namespace BaroHub;

public readonly record struct GatewayDestination(Guid WorkerId, Guid Operation, long Generation, long WorldRevision);

public sealed partial class Master
{
    public GatewayDestination? RouteGatewayPlayer(string account)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(account);
        lock (gate)
        {
            var player = state.Players.GetValueOrDefault(account);
            var transfer = state.Transfers.Values.LastOrDefault(candidate => candidate.Players.Contains(account) &&
                candidate.Status == TransferStatus.Prepared);
            if (transfer is not null)
            {
                return transfer.SourceReleased && (transfer.LandingCity is null || transfer.SourceHullRetired)
                    ? Ready(transfer.Destination, transfer.Id) : null;
            }
            if (player?.IsLoaded == true) { return null; }
            if (player?.Reconnect is { } reconnect)
            {
                if (reconnect.Destination is Guid existing && state.Workers[existing] is
                    { Status: WorkerStatus.Starting or WorkerStatus.Ready, HostSuspended: false } &&
                    (!reconnect.WithCrew || state.Workers[reconnect.Source] is
                        { Status: WorkerStatus.Ready, HostSuspended: false } source &&
                        source.BootGeneration == reconnect.SourceGeneration && HasReturningCrew(state, player, reconnect)))
                {
                    return Ready(existing, reconnect.Id);
                }
                Guid worker = Change(draft => RouteReturningPlayer(draft, draft.Players[account], reconnect.Id));
                return Ready(worker, reconnect.Id);
            }
            if (player is not null && state.Workers.TryGetValue(player.WorkerId, out var assigned) &&
                assigned.Status is WorkerStatus.Starting or WorkerStatus.Ready && !assigned.HostSuspended)
            {
                var arrival = state.Transfers.Values.LastOrDefault(candidate => candidate.Status == TransferStatus.Committed &&
                    candidate.Destination == assigned.Id && candidate.Players.Contains(account));
                return Ready(assigned.Id, arrival?.Id ?? assigned.Id);
            }
            string startCity = state.StartCityId ?? state.Cities.Keys.First();
            if (player is null && state.Workers.Values.FirstOrDefault(worker => worker.CityId == startCity &&
                worker.Status is WorkerStatus.Starting or WorkerStatus.Ready) is { } starter)
            {
                return Ready(starter.Id, starter.Id);
            }

            Guid station = Change(draft =>
            {
                var destination = OpenReturnStation(draft, player?.LastCityId,
                    emptyBerth: player is not null || draft.Vessels.Count != 0);
                if (player is not null)
                {
                    draft.Players[account] = player with { WorkerId = destination.Id, VesselId = null };
                }
                return destination.Id;
            });
            return Ready(station, station);
        }

        GatewayDestination? Ready(Guid id, Guid operation) =>
            state.Workers.TryGetValue(id, out var worker) && worker.Status == WorkerStatus.Ready &&
            !worker.HostSuspended && worker.AppliedWorldRevision == state.WorldRevision && !HasPendingMove(state, id)
                ? new GatewayDestination(id, operation, worker.BootGeneration, state.WorldRevision)
                : null;
    }
}
