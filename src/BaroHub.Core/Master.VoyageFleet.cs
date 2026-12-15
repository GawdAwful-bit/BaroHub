namespace BaroHub;

public sealed partial class Master
{
    public void SuspendHostedWorker(Guid workerId, long bootGeneration) => Change(draft =>
    {
        var worker = draft.Workers[workerId];
        Need(worker.Status == WorkerStatus.Ready && worker.BootGeneration == bootGeneration,
            "The worker changed before shutdown.");
        foreach (var player in draft.Players.Values.Where(player => player.WorkerId == workerId && player.IsLoaded).ToArray())
        {
            draft.Players[player.Id] = player with { IsLoaded = false };
        }
        draft.Workers[workerId] = worker with { HostSuspended = true };
        return true;
    });

    public void SaveVoyageFleet(Guid workerId, long bootGeneration, VoyageHullCheckpoint[] hulls,
        IReadOnlyDictionary<string, string> characters, IReadOnlyDictionary<string, long>? lives = null,
        string[]? missions = null, string? route = null) => Change(draft =>
    {
        var worker = draft.Workers[workerId];
        Need(worker.Status == WorkerStatus.Ready && worker.RouteId is not null && (route is null || worker.RouteId == route) &&
            worker.BootGeneration == bootGeneration &&
            !HasPendingMove(draft, workerId) && !draft.Transfers.Values.Any(transfer => transfer.Status == TransferStatus.Prepared &&
                (transfer.Source == workerId || transfer.Destination == workerId)), "The voyage changed while the checkpoint was saving.");
        SaveVoyageFleet(draft, worker, hulls, characters, lives);
        if (missions is not null)
        {
            draft.Workers[workerId] = draft.Workers[workerId] with { MissionIds = missions, MissionCheckpoint = null };
        }
        return true;
    });

    public void SaveHostedStation(Guid workerId, long bootGeneration, string archive, VoyageHullCheckpoint[] hulls,
        IReadOnlyDictionary<string, string> characters, IReadOnlyDictionary<string, long>? lives, string? city = null) => Change(draft =>
    {
        var worker = draft.Workers[workerId];
        Need(worker.Status == WorkerStatus.Ready && worker.CityId is not null && (city is null || worker.CityId == city) &&
            worker.BootGeneration == bootGeneration &&
            !HasPendingMove(draft, workerId) && !draft.Transfers.Values.Any(transfer => transfer.Status == TransferStatus.Prepared &&
                (transfer.Source == workerId || transfer.Destination == workerId)), "The station changed while the checkpoint was saving.");
        Need(archive.EndsWith(".save", StringComparison.Ordinal) && Guid.TryParseExact(archive[..^5], "N", out _),
            "The station archive name is invalid.");
        SaveVoyageFleet(draft, worker, hulls, characters, lives);
        draft.Workers[workerId] = draft.Workers[workerId] with { HostedStationCheckpoint = archive, BootstrapVessel = null, StartWithEmptyBerth = false };
        return true;
    });

    private static bool IsHullArchive(string archive) => archive.EndsWith(".sub", StringComparison.Ordinal) &&
        Guid.TryParseExact(archive[..^4], "N", out _);

    private static void SaveVoyageFleet(Campaign draft, Worker worker, VoyageHullCheckpoint[] hulls,
        IReadOnlyDictionary<string, string> characters, IReadOnlyDictionary<string, long>? lives)
    {
        var registered = draft.Vessels.Values.Where(vessel => vessel.WorkerId == worker.Id && vessel.Loss is null)
            .ToDictionary(vessel => vessel.Id, StringComparer.Ordinal);
        Need(registered.Count == hulls.Length && (hulls.Length != 0 || worker.CityId is not null) &&
            registered.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(hulls.Select(hull => hull.VesselId)),
            "The voyage checkpoint must contain every active hull.");
        foreach (var saved in hulls)
        {
            var vessel = registered[saved.VesselId];
            Need(vessel.Revision == saved.VesselRevision && float.IsFinite(saved.X) && float.IsFinite(saved.Y) &&
                IsHullArchive(saved.Archive), "The voyage hull checkpoint is stale or invalid.");
            draft.Vessels[vessel.Id] = vessel with { Checkpoint = saved.Archive };
        }
        foreach (var (account, checkpoint) in characters)
        {
            var player = AvailablePlayer(draft, account);
            Need(player.WorkerId == worker.Id, "The voyage cannot save a character in another session.");
            if (player.Reconnect is null)
            {
                draft.Players[account] = WithCharacterCheckpoint(player, checkpoint, lives?.GetValueOrDefault(account) ?? 0);
            }
        }
        draft.Workers[worker.Id] = worker with { VoyageFleet = hulls };
    }

    private static VoyageHullCheckpoint[]? GetRecoverableFleet(Campaign draft, Worker worker)
    {
        if (worker.RouteId is null || worker.VoyageFleet is null) { return null; }
        var released = draft.Transfers.Values.Where(transfer => transfer.Source == worker.Id && transfer.SourceReleased &&
            transfer.Status == TransferStatus.Prepared).Select(transfer => transfer.VesselId).ToHashSet(StringComparer.Ordinal);
        var active = draft.Vessels.Values.Where(vessel => vessel.WorkerId == worker.Id && vessel.Loss is null &&
            !released.Contains(vessel.Id)).ToDictionary(vessel => vessel.Id, StringComparer.Ordinal);
        var fleet = worker.VoyageFleet.Where(hull => active.TryGetValue(hull.VesselId, out var vessel) &&
            vessel.Revision == hull.VesselRevision && vessel.Checkpoint == hull.Archive).ToArray();
        return fleet.Length > 0 && fleet.Length == active.Count ? fleet : null;
    }
}
