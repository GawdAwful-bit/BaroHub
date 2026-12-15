using System.Xml.Linq;
using Barotrauma;
using BaroHub.GameIntegration;

namespace BaroHub.LiveServer;

internal sealed partial class LiveWorker
{
    private (Guid Command, bool Stopping, Task Write)? hostedCheckpoint;
    private Guid? hostSuspension;
    private bool finalStationCapture;
    private long nextHostedCheckpoint;
    private bool HostStopping => options.HostStopFile is { } file && File.Exists(file);

    private bool TickHostedCheckpoint(Campaign state, Worker worker, string[] players)
    {
        if (options.HostStopFile is null) { return false; }
        bool stopping = HostStopping;
        if (hostedCheckpoint is { } pending)
        {
            if (!pending.Write.IsCompleted) { return stopping; }
            if (pending.Write.IsFaulted)
            {
                hostedCheckpoint = null;
                Console.Error.WriteLine($"Could not publish the hosted checkpoint: {pending.Write.Exception!.GetBaseException().Message}");
            }
            else
            {
                if (link.Receive(pending.Command) is not { } reply) { return stopping; }
                hostedCheckpoint = null;
                if (!reply.Accepted) { Console.Error.WriteLine($"Hosted checkpoint rejected: {reply.Error}"); }
                else if (pending.Stopping && stopping)
                {
                    Suspend();
                    return true;
                }
            }
        }
        if (!stopping && (Environment.TickCount64 < nextHostedCheckpoint || players.Length == 0)) { return false; }
        if (worker.Status != WorkerStatus.Ready || roundMoveRequest is not null || nativeRoundMove is not null ||
            crewDeparture is not null || departure is not null || submarineSwap is not null ||
            fleetPublication is not null || crewReputation?.HasChanges == true ||
            state.Transfers.Values.Any(transfer => transfer.Status == TransferStatus.Prepared &&
                (transfer.Source == worker.Id || transfer.Destination == worker.Id)))
        {
            return false;
        }
        if (players.Any(account => !state.Players.TryGetValue(account, out var player) || player.WorkerId != worker.Id))
        {
            return false;
        }

        bool registered = state.Vessels.Values.Any(vessel => vessel.WorkerId == worker.Id && vessel.Loss is null);
        bool assigned = state.Players.Values.Any(player => player.WorkerId == worker.Id);
        if (!registered && (worker.RouteId is not null || !assigned && players.Length == 0))
        {
            if (stopping) { Suspend(); }
            return stopping;
        }
        if (worker.CityId is not null && (stopping ? !FlushHostedStation(state, worker) : !WriteStationProgress(state, worker)))
        {
            return stopping;
        }

        nextHostedCheckpoint = Environment.TickCount64 + (stopping ? 1_000 : 30_000);
        try
        {
            var lives = new Dictionary<string, long>(StringComparer.Ordinal);
            var characters = CaptureVoyageCharacters(state, worker, lives);
            var archives = new List<string>();
            var hulls = CaptureVoyageFleet(state, worker, deferredFlush: archives);
            Guid command = Guid.NewGuid();
            WorkerCommand request;
            if (worker.CityId is not null)
            {
                string archive = SaveHostedStation(hulls, archives);
                request = new WorkerCommand(command, WorkerAction.SaveHostedStation, worker.Id, Location: worker.CityId,
                    StationCheckpoint: archive, BootGeneration: bootGeneration, CharacterCheckpoints: characters,
                    CheckpointLives: lives, VoyageFleet: hulls);
            }
            else
            {
                string[] missions = session.Missions.Where(mission =>
                    mission is not SubmarineEncounterMission npc || !npcRoundMissions.ContainsValue(npc))
                    .Select(mission => mission.Prefab.Identifier.Value).ToArray();
                request = new WorkerCommand(command, WorkerAction.SaveVoyageFleet, worker.Id, Location: worker.RouteId, BootGeneration: bootGeneration,
                    CharacterCheckpoints: characters, CheckpointLives: lives, VoyageFleet: hulls, MissionIds: missions);
            }
            hostedCheckpoint = (command, stopping, Task.Run(() =>
            {
                foreach (string path in archives) { NativeRoundCheckpoint.FlushArchive(path); }
                link.Send(request);
            }));
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            Console.Error.WriteLine($"Could not save the hosted worker: {error.Message}");
        }
        return stopping;

        void Suspend()
        {
            Guid operation = Guid.NewGuid();
            link.Send(new WorkerCommand(operation, WorkerAction.SuspendHostedWorker, worker.Id, BootGeneration: bootGeneration));
            hostSuspension = operation;
        }
    }

    private bool FlushHostedStation(Campaign state, Worker worker)
    {
        if (stationPublication is not null && !WriteStationProgress(state, worker, acknowledgeOnly: true))
        {
            if (stationPublication is null) { finalStationCapture = false; }
            return false;
        }
        if (finalStationCapture) { return true; }
        var complete = WriteStationProgress(state, worker, force: true);
        finalStationCapture = complete || stationPublication is not null;
        return complete;
    }

    private bool AwaitHostSuspension()
    {
        if (hostSuspension is not Guid operation) { return false; }
        if (link.Receive(operation) is not { } reply) { return true; }
        hostSuspension = null;
        if (reply.Accepted)
        {
            Console.WriteLine("Hosted checkpoint committed. Stopping worker.");
            LocalWorkerLink.Publish(options.HostStopFile + ".ack", new { WorkerId = options.WorkerId, BootGeneration = bootGeneration });
            GameMain.ShouldRun = false;
            return true;
        }
        Console.Error.WriteLine($"Hosted worker could not suspend: {reply.Error}");
        return false;
    }

    private string SaveHostedStation(VoyageHullCheckpoint[] hulls, List<string> deferredFlush)
    {
        if (stationBaseline is null || Submarine.MainSub is not { } primary || Level.Loaded?.StartOutpost is not { } outpost)
        {
            throw new InvalidOperationException("The owned station layout has not been captured.");
        }
        string name = $"{Guid.NewGuid():N}.save";
        string path = Path.Combine(Directory.CreateDirectory(Path.Combine(world, "stations")).FullName, name);
        var layout = new XElement(stationBaseline);
        if (primary.Info.IsPlayer && !primary.Info.IsWreck)
        {
            string vesselDirectory = Directory.CreateDirectory(Path.Combine(world, "vessels")).FullName;
            string hull = hulls.Length > 0 ? Path.Combine(vesselDirectory, hulls[0].Archive)
                : Path.Combine(vesselDirectory, $"{Guid.NewGuid():N}.sub");
            if (hulls.Length == 0) { NativeRoundCheckpoint.SaveVoyageHull(primary, hull, deferredFlush); }
            if (!primary.DockedTo.Contains(outpost))
            {
                throw new InvalidOperationException("Dock the primary hull before saving this station.");
            }
            NativeRoundCheckpoint.SaveStationWithHull(session, path, hull, layout, deferredFlush);
        }
        else
        {
            if (hulls.Length > 0) { throw new InvalidOperationException("A station with secondary hulls needs a primary hull at the berth."); }
            NativeRoundCheckpoint.SaveVacatedStation(session, path, layout, deferredFlush);
        }
        return name;
    }
}
