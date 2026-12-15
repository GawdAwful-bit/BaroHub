using Barotrauma;
using Barotrauma.Networking;
using BaroHub.GameIntegration;

namespace BaroHub.LiveServer;

internal sealed partial class LiveWorker
{
    private sealed record SharedDock(Submarine Hull, Submarine Outpost, string[] Cargo, long Deadline, bool Cancelling = false);

    private void LookForSharedLanding(Campaign state, Worker worker, Level level, Vessel[] active)
    {
        if (worker.Status != WorkerStatus.Ready || worker.AppliedWorldRevision != state.WorldRevision ||
            !GameMain.Server.ConnectedClients.Where(client => client.InGame).All(HasVoyageScene)) { return; }
        foreach (var hull in Submarine.Loaded.Where(sub => sub.Info.IsPlayer && !sub.IsRespawnShuttle))
        {
            if (hull.DockedTo.Count() != 1 || BoundVessel(active, hull) is not { Loss: null } vessel) { continue; }

            var outpost = hull.DockedTo.Single();
            if (outpost == level.StartOutpost && !awayFromStart.Contains(hull)) { continue; }
            var city = outpost == level.StartOutpost ? level.StartLocation
                : outpost == level.EndOutpost ? level.EndLocation : null;
            if (city is null) { continue; }
            string? pilot = SelectLandingPilot(state, vessel, GameMain.Server.ConnectedClients.Where(client =>
                client is { InGame: true, NeedsMidRoundSync: false, Character.IsDead: false } &&
                (client.Character.Submarine == hull || client.Character.Submarine == outpost) &&
                handoffs?.IsSceneReady(client, campaign.RoundID) == true));
            if (pilot is null) { continue; }
            var route = state.Routes[worker.RouteId!];
            int index = campaign.Map.Locations.IndexOf(city);
            string? cityId = Index(route.From) == index ? route.From : Index(route.To) == index ? route.To : null;
            if (cityId is null) { continue; }

            try
            {
                PrepareSharedLanding(state, worker, vessel, state.Players[pilot].CrewId, cityId, hull, outpost, pilot);
            }
            catch (Exception error) when (error is InvalidOperationException or IOException or System.Xml.XmlException)
            {
                Console.Error.WriteLine($"Could not checkpoint the docking crew: {error.Message}");
            }
            nextArrivalRequest = Environment.TickCount64 + 2_000;
            return;
        }
    }

    private void PrepareSharedLanding(Campaign state, Worker worker, Vessel vessel, Guid crew, string city,
        Submarine hull, Submarine outpost, string pilot)
    {
        var originals = new Dictionary<string, SourceBody>(StringComparer.Ordinal);
        var checkpoints = new Dictionary<string, string>(StringComparer.Ordinal);
        var lives = new Dictionary<string, long>(StringComparer.Ordinal);
        var connectedCrew = new List<Client>();
        foreach (var member in state.Players.Values.Where(member => member.CrewId == crew))
        {
            if (member.WorkerId != worker.Id) { return; }
            string checkpoint = member.Checkpoint;
            if (FindClient(member.Id) is { } client)
            {
                if (!member.IsLoaded || handoffs?.IsReady(client) != true || client.Character is not { IsDead: false } body) { return; }
                originals.Add(member.Id, new SourceBody(body, body.WorldPosition));
                checkpoint = NativeCharacterTransfer.Capture(client);
                connectedCrew.Add(client);
            }
            else if (member.IsLoaded) { return; }
            if (string.IsNullOrWhiteSpace(checkpoint)) { return; }
            checkpoints.Add(member.Id, checkpoint);
            lives.Add(member.Id, member.CharacterLife);
        }
        if (!originals.ContainsKey(pilot)) { return; }

        Guid operation = Guid.NewGuid();
        string archive = $"{operation:N}.sub";
        var fleet = CaptureVoyageFleet(state, worker, vessel.Id, archive);
        var residents = CaptureVoyageCharacters(state, worker, lives, checkpoints);
        var dock = new SharedDock(hull, outpost, Cargo(hull), Environment.TickCount64 + 90_000);
        var command = new WorkerCommand(Guid.NewGuid(), WorkerAction.PrepareSharedLanding, worker.Id, Location: city,
            TransferId: operation, VesselId: vessel.Id, VesselOwner: vessel.OwnerId, VesselCheckpoint: archive,
            CharacterCheckpoints: checkpoints, CheckpointLives: lives, BootGeneration: bootGeneration,
            VoyageFleet: fleet, VoyageCharacters: residents, Pilot: pilot);
        link.Send(command);
        foreach (var client in connectedCrew)
        {
            client.Character.Enabled = false;
            GameMain.Server.SetClientCharacter(client, null);
        }
        departure = new Departure(operation, command.Id, originals, Split: dock);
    }

    private static string? SelectLandingPilot(Campaign state, Vessel vessel, IEnumerable<Client> candidates) =>
        candidates.Select(AccountKey).OfType<string>().Select(id => state.Players.GetValueOrDefault(id))
            .OfType<Player>().Where(player => player.IsLoaded && player.WorkerId == vessel.WorkerId &&
                state.MayPilotVessel(player, vessel) && (player.Id == vessel.OwnerId || state.Crews[player.CrewId].Leader == player.Id) &&
                (player.VesselId is null || player.VesselId == vessel.Id))
            .OrderByDescending(player => player.VesselId == vessel.Id).ThenByDescending(player => player.Id == vessel.OwnerId)
            .ThenBy(player => player.Id, StringComparer.Ordinal).FirstOrDefault()?.Id;

    private bool CanReleaseSharedLanding(Campaign state, Worker worker, Departure pending, Transfer transfer, SharedDock split)
    {
        if (split.Cancelling) { return false; }
        var destination = state.Workers[transfer.Destination];
        if (destination.Status is WorkerStatus.Stopped or WorkerStatus.Draining || Environment.TickCount64 >= split.Deadline ||
            split.Hull.Removed || !split.Hull.DockedTo.Contains(split.Outpost) || !Cargo(split.Hull).SequenceEqual(split.Cargo))
        {
            link.Send(new WorkerCommand(Guid.NewGuid(), WorkerAction.CancelHandoff, worker.Id, TransferId: transfer.Id));
            departure = pending with { Split = split with { Cancelling = true } };
            return false;
        }
        return destination.Status == WorkerStatus.Ready && destination.AppliedWorldRevision == state.WorldRevision &&
            ReadWorkerReport(transfer.Destination) is { } report && report.WorldRevision == state.WorldRevision;
    }

    private void RetireLandingHull(Campaign state, Worker worker, Transfer transfer, SharedDock split)
    {
        var remaining = state.Vessels.Values.Where(vessel => vessel.WorkerId == worker.Id && vessel.Id != transfer.VesselId &&
            vessel.Loss is null).ToArray();
        var replacement = Submarine.Loaded.FirstOrDefault(candidate => candidate != split.Hull &&
            candidate.Info.IsPlayer && BoundVessel(remaining, candidate) is not null)
            ?? salvageWrecks.FirstOrDefault(hull => !hull.Removed) ?? split.Outpost;
        var exit = split.Outpost.GetHulls(alsoFromConnectedSubs: false).First().WorldPosition;
        ushort retired = split.Hull.ID;
        ushort? lastEvent = GameMain.Server.EntityEventManager.Events.LastOrDefault()?.ID;
        var hullEntities = MapEntity.MapEntityList.Where(entity => entity.Submarine == split.Hull).ToArray();
        NativeLiveHull.Retire(session, split.Hull, replacement, exit);
        retiredHullEntities.Add(split.Hull);
        retiredHullEntities.UnionWith(hullEntities.Where(entity => entity.Removed));
        foreach (Guid entry in voyageHulls.Keys.Where(id => voyageHulls[id].Hull == split.Hull).ToArray())
        {
            voyageHulls.Remove(entry);
        }
        retiredVoyageHulls.Add(retired, new RetiredHull(exit, lastEvent, []));
        Console.WriteLine($"Retired docked hull {transfer.VesselId} ({retired}) from voyage round {campaign.RoundID}.");
    }
}
