using Barotrauma;
using BaroHub.GameIntegration;

namespace BaroHub.LiveServer;

internal sealed partial class LiveWorker
{
    private sealed record RoundMoveRequest(Guid Id, Guid Command, Action<Guid, TravelDecision> Accept, Action<string> Reject);
    private sealed record NativeRoundMove(Guid Id, LevelData Level, ushort PreviousRound, long Deadline,
        bool Started = false, Guid? Complete = null, string? StationSave = null,
        string[]? MissionIds = null, string? MissionCheckpoint = null, string? SwappedHull = null);

    private static bool allowManagedLevelLoad;
    private RoundMoveRequest? roundMoveRequest;
    private NativeRoundMove? nativeRoundMove;

    private void RequestRoundMove(Worker worker, string? route, string? pilot, bool provision,
        Action<Guid, TravelDecision> accept, Action<string> reject, string? vesselId = null, string? landingCity = null)
    {
        Guid move = Guid.NewGuid();
        Guid command = Guid.NewGuid();
        roundMoveRequest = new RoundMoveRequest(move, command, accept, reject);
        link.Send(new WorkerCommand(command, WorkerAction.ReserveRoundMove, worker.Id, Location: route,
            TransferId: move, Pilot: pilot, ProvisionVessel: provision, VesselId: vesselId, LandingCity: landingCity));
    }

    private bool UpdateRoundMove()
    {
        if (roundMoveRequest is { } request && crewReputation?.HasChanges != true && link.Receive(request.Command) is { } reply)
        {
            roundMoveRequest = null;
            try
            {
                if (!reply.Accepted || reply.Travel is null)
                {
                    throw new InvalidOperationException(reply.Error ?? "The master refused the move.");
                }
                request.Accept(request.Id, reply.Travel);
            }
            catch (Exception error) when (error is InvalidOperationException or IOException or InvalidDataException or
                ArgumentException or System.Xml.XmlException)
            {
                if (reply.Travel?.Disposition == TravelDisposition.StayOnWorker)
                {
                    link.Send(new WorkerCommand(Guid.NewGuid(), WorkerAction.CancelRoundMove, options.WorkerId,
                        TransferId: request.Id));
                }
                request.Reject(error.Message);
            }
        }

        if (nativeRoundMove is not { } move) { return false; }
        bool publishingReputation = crewReputation?.HasChanges == true;
        if (!GameMain.Server.GameStarted && !publishingReputation) { ReportPresence([]); }
        bool savingNativeRound = CoroutineManager.IsCoroutineRunning("LevelTransition");
        if (Environment.TickCount64 >= move.Deadline && (move.Started || savingNativeRound || move.StationSave is null))
        {
            throw new InvalidOperationException($"The same-server round move {move.Id} did not finish.");
        }
        if (savingNativeRound || publishingReputation) { return true; }
        var state = LocalWorkerLink.ReadWorld(statePath);
        if (!move.Started)
        {
            if (GameMain.Server.GameStarted || GameMain.GameSession != session || campaign.NextLevel != move.Level)
            {
                throw new InvalidOperationException("Barotrauma did not save the planned campaign transition.");
            }
            if (move.StationSave is not null && !WriteStationProgress(state, state.Workers[options.WorkerId],
                force: true, savedRound: session.DataPath.SavePath)) { return true; }
            stationCity = null;
            stationView = null;
            pendingClaimant = null;
            state = LocalWorkerLink.ReadWorld(statePath);
            if (move.SwappedHull is { } swappedHull)
            {
                if (session.SubmarineInfo.Name != swappedHull || campaign.PendingSubmarineSwitch is not null)
                {
                    throw new InvalidOperationException("The native round transition did not apply the approved submarine switch.");
                }
                // The master holds the parked hulls. The stock shared registry needs
                // only the active submarine for this station's round and save.
                session.OwnedSubmarines.Clear();
                session.OwnedSubmarines.Add(session.SubmarineInfo);
            }
            if (ApplyWorld(state) || move.SwappedHull is not null)
            {
                if (move.MissionIds is { } missions)
                {
                    NativeDepartureMissions.Select(campaign.Map, campaign.Map.SelectedLocation!, missions, move.MissionCheckpoint);
                }
                SaveUtil.SaveGame(session.DataPath, isSavingOnLoading: true);
            }
            var saved = SaveUtil.DecompressSaveAndLoadGameSessionDoc(session.DataPath.SavePath)?.Root;
            var savedMap = saved?.Element("MultiPlayerCampaign")?.Element("map");
            if ((string?)saved?.Attribute("submarine") != session.SubmarineInfo.Name ||
                (long?)savedMap?.Attribute("worldstepcount") != state.Shift ||
                (int?)savedMap?.Attribute("currentlocation") != campaign.Map.CurrentLocationIndex)
            {
                throw new IOException("The round save does not match the hull, location, and master shift for the next round.");
            }
            GameMain.NetLobbyScreen.SelectedModeIdentifier = GameModePreset.MultiPlayerCampaign.Identifier;
            GameMain.NetLobbyScreen.SelectedSub = session.SubmarineInfo;
            StartAssignedRound(move.Level, campaign.MirrorLevel);
            nativeRoundMove = move with { Started = true, Deadline = Environment.TickCount64 + 90_000 };
            return true;
        }
        if (!GameMain.Server.GameStarted || campaign.RoundID == move.PreviousRound) { return true; }
        if (Level.Loaded?.LevelData != move.Level || GameMain.GameSession != session)
        {
            throw new InvalidOperationException("Barotrauma started a different level from the planned transition.");
        }
        if (move.Id == Guid.Empty)
        {
            if (move.SwappedHull is not null)
            {
                if (Level.Loaded?.StartOutpost is not { } outpost || Submarine.MainSub is not { } active ||
                    active.Info.Name != move.SwappedHull || !active.DockedTo.Contains(outpost))
                {
                    throw new InvalidOperationException("The approved submarine is missing from the station berth.");
                }
                stationRestart = null;
                Console.WriteLine($"Native submarine switch completed on port {GameMain.Server.ServerSettings.Port}.");
            }
            nativeRoundMove = null;
            return false;
        }
        if (move.Complete is Guid command)
        {
            if (link.Receive(command) is not { } completed) { return true; }
            if (completed.Accepted)
            {
                nativeRoundMove = null;
                stationRestart = null;
                Console.WriteLine($"Finished same-server round move {move.Id} on port {GameMain.Server.ServerSettings.Port} " +
                    $"at master revision {worldRevision}.");
                return false;
            }
            // A shift can advance between loading the new round and the master's acknowledgement.
            var latest = LocalWorkerLink.ReadWorld(statePath);
            if (latest.WorldRevision == worldRevision) { throw new InvalidOperationException(completed.Error); }
            state = latest;
        }
        ApplyWorld(state);
        Guid complete = Guid.NewGuid();
        link.Send(new WorkerCommand(complete, WorkerAction.CompleteRoundMove, options.WorkerId,
            WorldRevision: worldRevision, TransferId: move.Id));
        nativeRoundMove = move with { Complete = complete };
        return true;
    }

    private void BeginNativeRoundMove(Guid id, CampaignMode.TransitionType expected,
        string[]? missions = null, string? missionCheckpoint = null)
    {
        if (!GameMain.Server.ConnectedClients.Any(client => client.InGame && client.Character is { IsDead: false }) ||
            campaign.GetAvailableTransition(out var level, out _) != expected || level is null)
        {
            throw new InvalidOperationException("Barotrauma no longer allows the selected round transition.");
        }
        ushort previous = campaign.RoundID;
        try
        {
            allowManagedLevelLoad = true;
            campaign.LoadNewLevel();
        }
        finally { allowManagedLevelLoad = false; }
        if (!CoroutineManager.IsCoroutineRunning("LevelTransition"))
        {
            throw new InvalidOperationException("Barotrauma did not start the selected round transition.");
        }
        nativeRoundMove = new NativeRoundMove(id, level, previous, Environment.TickCount64 + 90_000, StationSave: stationCity,
            MissionIds: missions, MissionCheckpoint: missionCheckpoint);
        Console.WriteLine($"Started same-server round move {id} to {level.Seed}.");
    }

    private bool ApplyWorld(Campaign state, bool liveUpdate = false)
    {
        if (worldRevision == state.WorldRevision) { return false; }
        string checkpoint = state.NativeCheckpoint ?? throw new InvalidDataException("Master has no native checkpoint.");
        if (appliedCheckpoint == checkpoint)
        {
            worldRevision = state.WorldRevision;
            return false;
        }
        string checkpoints = Path.Combine(world, "checkpoints");
        string? previous = liveUpdate && campaign.Map.WorldStepCount == state.Shift
            ? NativeWorldSimulation.ResolveCheckpoint(checkpoints, appliedCheckpoint) : null;
        LiveWorldReplica.Apply(session, NativeWorldSimulation.ResolveCheckpoint(checkpoints, checkpoint), state.Shift, stationView, previous);
        appliedCheckpoint = checkpoint;
        worldRevision = state.WorldRevision;
        return true;
    }
}
