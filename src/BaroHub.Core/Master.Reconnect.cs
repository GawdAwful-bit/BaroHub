namespace BaroHub;

public sealed record PlayerReconnect(Guid Id, Guid Source, long SourceGeneration, Guid FormerCrew,
    bool Retired = false, Guid? Destination = null, bool WithCrew = false, string? SourceVessel = null);

public sealed partial class Master
{
    public void RecordPlayerDisconnect(Guid operation, Guid workerId, long generation, string playerId,
        string? checkpoint, long life) => Change(draft =>
    {
        var worker = draft.Workers[workerId];
        var player = AvailablePlayer(draft, playerId);
        if (player.Reconnect?.Id == operation) { return false; }
        Need(player.WorkerId == workerId && player.Reconnect is null && worker.BootGeneration == generation &&
            worker.Status == WorkerStatus.Ready && !worker.HostSuspended && !HasPendingMove(draft, workerId),
            "This worker is no longer responsible for the disconnect.");
        if (checkpoint is not null && player.CharacterLife == life) { player = WithCharacterCheckpoint(player, checkpoint, life); }
        DetachDisconnectedPlayer(draft, worker, player, operation, retired: false);
        return true;
    });

    public void ConfirmPlayerRetired(Guid operation, Guid workerId, long generation, string playerId) => Change(draft =>
    {
        var player = draft.Players[playerId];
        var reconnect = player.Reconnect;
        Need(reconnect?.Id == operation && reconnect.Source == workerId && reconnect.SourceGeneration == generation &&
            draft.Workers[workerId].BootGeneration == generation, "This worker does not own the disconnected body.");
        if (reconnect!.Retired) { return false; }
        draft.Players[playerId] = player with { Reconnect = reconnect with { Retired = true }, WorkerId = Guid.Empty,
            VesselId = null, IsLoaded = false };
        return true;
    });

    public Guid RouteReturningPlayer(Guid workerId, long generation, string playerId, Guid operation) => Change(draft =>
    {
        var entry = draft.Workers[workerId];
        var player = AvailablePlayer(draft, playerId);
        Need(entry.Status == WorkerStatus.Ready && !entry.HostSuspended && entry.BootGeneration == generation,
            "This server cannot route a returning player yet.");
        return RouteReturningPlayer(draft, player, operation);
    });

    private static Guid RouteReturningPlayer(Campaign draft, Player player, Guid operation)
    {
        var reconnect = player.Reconnect;
        Need(reconnect?.Id == operation, "The player's reconnect has changed.");
        var source = draft.Workers[reconnect!.Source];
        bool sourceProcessExists = source.Status is WorkerStatus.Starting or WorkerStatus.Ready &&
            source.BootGeneration == reconnect.SourceGeneration;
        bool sourceAlive = sourceProcessExists && source.Status == WorkerStatus.Ready && !source.HostSuspended;
        Need(reconnect.Retired || !sourceProcessExists, "Waiting for the previous server to retire your character.");
        bool withCrew = sourceAlive && HasReturningCrew(draft, player, reconnect);
        if (reconnect.Destination is Guid assigned && draft.Workers[assigned].Status is WorkerStatus.Starting or WorkerStatus.Ready &&
            !draft.Workers[assigned].HostSuspended && (!reconnect.WithCrew || withCrew)) { return assigned; }
        Worker destination;
        if (withCrew)
        {
            Need(!HasPendingMove(draft, source.Id) && !HasPreparedTransfer(draft, source.Id), "Waiting for your crew's server to finish its move.");
            destination = source;
        }
        else
        {
            destination = OpenReturnStation(draft, player.LastCityId, emptyBerth: true);
        }
        draft.Players[player.Id] = player with
        {
            WorkerId = destination.Id,
            VesselId = withCrew && reconnect.SourceVessel is { } hull && draft.Vessels.GetValueOrDefault(hull)?.WorkerId == destination.Id ? hull : null,
            Reconnect = reconnect with { Retired = true, Destination = destination.Id, WithCrew = withCrew }
        };
        return destination.Id;
    }

    private static bool HasReturningCrew(Campaign draft, Player player, PlayerReconnect reconnect) =>
        draft.Players.Values.Any(member => member.Id != player.Id && member.CrewId == reconnect.FormerCrew &&
            member.IsLoaded && member.WorkerId == reconnect.Source);

    private static Worker OpenReturnStation(Campaign draft, string? lastCity, bool emptyBerth)
    {
        string city = lastCity ?? draft.StartCityId ?? draft.Cities.Keys.First();
        Need(!IsMovingInto(draft, city, null), "Waiting for your station to finish opening.");
        var station = draft.Workers.Values.SingleOrDefault(worker => worker.CityId == city &&
            worker.Status is WorkerStatus.Ready or WorkerStatus.Starting);
        Need(station is null || !station.HostSuspended && !HasPendingMove(draft, station.Id), "Waiting for your station to reopen.");
        if (station is not null) { return station; }
        var opened = CreateWorker(draft, Guid.NewGuid(), city, null) with { StartWithEmptyBerth = emptyBerth };
        return draft.Workers[opened.Id] = opened;
    }

    public void CompletePlayerReconnect(Guid workerId, long generation, string playerId, Guid operation) => Change(draft =>
    {
        var worker = draft.Workers[workerId];
        var player = AvailablePlayer(draft, playerId);
        Need(worker.Status == WorkerStatus.Ready && !worker.HostSuspended && worker.BootGeneration == generation &&
            player.WorkerId == workerId && !HasPendingMove(draft, workerId), "The reconnect destination changed.");
        if (player.Reconnect is null) { return false; }
        var returning = player.Reconnect;
        Need(returning.Id == operation && returning.Destination == workerId, "The player has another reconnect in progress.");
        if (returning.WithCrew)
        {
            Need(worker.BootGeneration == returning.SourceGeneration && draft.Players.Values.Any(member => member.Id != playerId &&
                member.CrewId == returning.FormerCrew && member.WorkerId == workerId && member.IsLoaded),
                "The crew has left this server.");
            MoveMembership(draft, player, returning.FormerCrew);
            player = draft.Players[playerId];
        }
        draft.Players[playerId] = player with { Reconnect = null, LastCityId = worker.CityId ?? player.LastCityId };
        return true;
    });

    private static void DetachDisconnectedPlayer(Campaign draft, Worker worker, Player player, Guid operation, bool retired)
    {
        var crew = new Crew(Guid.NewGuid(), player.Id);
        draft.Crews.Add(crew.Id, crew);
        MoveMembership(draft, player, crew.Id);
        string? lastCity = worker.CityId ?? player.LastCityId;
        if (lastCity is null && worker.RouteId is { } route)
        {
            // Older saves predate LastCityId. The inbound voyage leg still identifies their departure station.
            string? entry = draft.Transfers.Values.LastOrDefault(transfer => transfer.Kind == TransferKind.Departure &&
                transfer.Status == TransferStatus.Committed && transfer.Destination == worker.Id && transfer.Players.Contains(player.Id))?.EntryRoute;
            lastCity = draft.Routes[entry ?? route].From;
        }
        draft.Players[player.Id] = player with
        {
            CrewId = crew.Id,
            WorkerId = retired ? Guid.Empty : worker.Id,
            VesselId = retired ? null : player.VesselId,
            IsLoaded = false,
            LastCityId = lastCity,
            Reconnect = new PlayerReconnect(operation, worker.Id, worker.BootGeneration, player.CrewId, retired,
                SourceVessel: player.VesselId)
        };
    }
}
