using System.Text.Json;
using System.Text.Json.Serialization;

namespace BaroHub;

[JsonConverter(typeof(JsonStringEnumConverter<WorkerAction>))]
public enum WorkerAction
{
    OpenCity, OpenVoyage, Pulse, PrepareArrival, ReleaseHandoff, CommitHandoff, CancelHandoff, Exited, RejectHandoff,
    PrepareDeparture, RestartStation, RecoverManagedWorker, InviteCrew, AcceptCrewInvite, DeclineCrewInvite, LeaveCrew,
    SavePlayerCharacter, OpenArrivalCity, PublishStationProgress, ReserveRoundMove, CompleteRoundMove, CancelRoundMove,
    PublishCrewReputation, RequestSubmarineSwap, RespondSubmarineSwap, ApplySubmarineSwap, CancelSubmarineSwap,
    RecordPlayerDeath, RecordVesselLoss, ConfirmVoyageEntry, PrepareSharedLanding, ConfirmLandingRetirement, SaveVoyageFleet,
    PlanNpcEncounters, ResolveNpcEncounters, RecoverHostedWorker, SaveHostedStation, SuspendHostedWorker,
    RecordDisconnect, ConfirmDisconnectRetirement, RouteReturn, CompleteReturn,
    CreatePosse, InviteToPosse, AnswerPosseInvitation, LeavePosse, SetAssetPosse, OfferGift, AnswerGift
}

public sealed record WorkerCommand(Guid Id, WorkerAction Action, Guid WorkerId = default, string? Location = null,
    long WorldRevision = 0, string[]? Players = null, Guid TransferId = default, Guid DestinationId = default,
    string? VesselId = null, string? VesselCheckpoint = null, Dictionary<string, string>? CharacterCheckpoints = null,
    string? VesselOwner = null, string? Pilot = null, bool ProvisionVessel = false,
    string? StationCheckpoint = null, Dictionary<string, string>? StationCharacters = null,
    string[]? MissionIds = null, string? MissionCheckpoint = null, string? Player = null,
    string? Invitee = null, Guid InviteId = default, string? PlayerCheckpoint = null, bool RequireOccupiedDestination = false,
    bool RequireSourceSplit = false, long BootGeneration = 0, string? PreviousStationProgress = null, bool StationOwnershipLost = false,
    CrewReputationChange? ReputationChange = null, string? OutgoingVesselId = null, bool ApproveSwap = false,
    long CharacterLife = 0, Dictionary<string, long>? CheckpointLives = null, long VesselRevision = 0,
    bool EntryHullSpawned = false, VoyageHullCheckpoint[]? VoyageFleet = null,
    Dictionary<string, string>? VoyageCharacters = null, StationResidentHull? StationResident = null, string? LandingCity = null,
    NpcEncounterResult[]? NpcResults = null, Dictionary<string, string>? PlayerNames = null,
    AssetKind AssetKind = default, bool Accept = false, bool UnexpectedExit = false);

public sealed record WorkerReply(bool Accepted, Guid WorkerId = default, string? Error = null, Guid InviteId = default,
    TravelDecision? Travel = null, NpcEncounterPlan? NpcPlan = null);

// The spool is private to the local server OS account. Game clients never get access.
public sealed class LocalWorkerLink
{
    private readonly string inbox;
    private readonly string outbox;

    public LocalWorkerLink(string worldDirectory)
    {
        inbox = Directory.CreateDirectory(Path.Combine(worldDirectory, "requests")).FullName;
        outbox = Directory.CreateDirectory(Path.Combine(worldDirectory, "replies")).FullName;
    }

    public void Send(WorkerCommand command) => Publish(RequestPath(command.Id), command,
        flushToDisk: command.Action != WorkerAction.Pulse);

    public WorkerReply? Receive(Guid id)
    {
        var path = ReplyPath(id);
        if (!File.Exists(path)) { return null; }
        var reply = Read<WorkerReply>(path);
        File.Delete(path);
        return reply;
    }

    public void Process(Master master, int limit = 32)
    {
        foreach (var file in Directory.EnumerateFiles(inbox, "*.json").Take(limit))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out var id)) { continue; }
            var replyPath = ReplyPath(id);
            if (!File.Exists(replyPath))
            {
                WorkerReply reply;
                bool flushToDisk = true;
                try
                {
                    var command = Read<WorkerCommand>(file);
                    if (command.Id != id) { throw new InvalidDataException("Worker command ID does not match its envelope."); }
                    flushToDisk = command.Action != WorkerAction.Pulse;
                    reply = Execute(master, command);
                }
                catch (Exception error) when (error is InvalidOperationException or ArgumentException or
                    KeyNotFoundException or InvalidDataException or JsonException)
                {
                    reply = new WorkerReply(false, Error: error.Message);
                }
                Publish(replyPath, reply, flushToDisk);
            }
            File.Delete(file);
        }
    }

    public static Campaign ReadWorld(string path) => Read<Campaign>(path);

    private static WorkerReply Execute(Master master, WorkerCommand command)
    {
        switch (command.Action)
        {
            case WorkerAction.OpenCity:
                return new(true, master.OpenCity(Required(command.Location)).Id);
            case WorkerAction.OpenArrivalCity:
                return new(true, master.OpenArrivalCity(command.WorkerId).Id);
            case WorkerAction.ReserveRoundMove:
                var travel = master.ReserveRoundMove(command.TransferId, command.WorkerId, command.Pilot,
                    command.Location, command.ProvisionVessel, command.VesselId, command.LandingCity);
                return new(true, command.WorkerId, Travel: travel);
            case WorkerAction.CompleteRoundMove:
                master.CompleteRoundMove(command.TransferId, command.WorkerId, command.WorldRevision);
                break;
            case WorkerAction.CancelRoundMove:
                master.CancelRoundMove(command.TransferId, command.WorkerId);
                break;
            case WorkerAction.PublishStationProgress:
                try
                {
                    master.PublishStationProgress(command.WorkerId, command.WorldRevision, Required(command.StationCheckpoint),
                        command.Location, command.BootGeneration, command.PreviousStationProgress, command.Player, command.StationOwnershipLost);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    return new(false, Error: error.Message);
                }
                break;
            case WorkerAction.OpenVoyage:
                return new(true, master.OpenVoyage(command.Id, Required(command.Location)).Id);
            case WorkerAction.Pulse:
                master.AcceptWorkerPresence(command.WorkerId, command.WorldRevision, command.Players ?? [], command.BootGeneration, command.PlayerNames);
                break;
            case WorkerAction.RecordDisconnect:
                master.RecordPlayerDisconnect(command.TransferId, command.WorkerId, command.BootGeneration,
                    Required(command.Player), command.PlayerCheckpoint, command.CharacterLife);
                break;
            case WorkerAction.ConfirmDisconnectRetirement:
                master.ConfirmPlayerRetired(command.TransferId, command.WorkerId, command.BootGeneration, Required(command.Player));
                break;
            case WorkerAction.RouteReturn:
                return new(true, master.RouteReturningPlayer(command.WorkerId, command.BootGeneration, Required(command.Player), command.TransferId));
            case WorkerAction.CompleteReturn:
                master.CompletePlayerReconnect(command.WorkerId, command.BootGeneration, Required(command.Player), command.TransferId);
                break;
            case WorkerAction.CreatePosse:
                master.CreatePosse(command.Id, Required(command.Player), Required(command.Location), command.WorkerId, command.BootGeneration);
                break;
            case WorkerAction.InviteToPosse:
                master.InviteToPosse(command.Id, Required(command.Player), command.TransferId, Required(command.Invitee), command.WorkerId, command.BootGeneration);
                break;
            case WorkerAction.AnswerPosseInvitation:
                master.AnswerPosseInvitation(Required(command.Player), command.InviteId, command.Accept, command.WorkerId, command.BootGeneration);
                break;
            case WorkerAction.LeavePosse:
                master.LeavePosse(Required(command.Player), command.TransferId, command.WorkerId, command.BootGeneration);
                break;
            case WorkerAction.SetAssetPosse:
                master.SetAssetPosse(Required(command.Player), command.AssetKind, Required(command.Location),
                    command.TransferId == Guid.Empty ? null : command.TransferId, command.WorkerId, command.BootGeneration);
                break;
            case WorkerAction.OfferGift:
                master.OfferAssetGift(command.Id, Required(command.Player), command.AssetKind, Required(command.Location),
                    Required(command.Invitee), command.WorkerId, command.BootGeneration);
                break;
            case WorkerAction.AnswerGift:
                master.AnswerAssetGift(Required(command.Player), command.InviteId, command.Accept, command.WorkerId, command.BootGeneration);
                break;
            case WorkerAction.PlanNpcEncounters:
                var plan = master.PlanNpcEncounters(command.TransferId, command.WorkerId, command.BootGeneration,
                    Required(command.Location), command.MissionIds ?? []);
                return new(true, command.WorkerId, NpcPlan: plan);
            case WorkerAction.ResolveNpcEncounters:
                master.ResolveNpcEncounters(command.TransferId, command.WorkerId, command.BootGeneration,
                    command.NpcResults ?? throw new InvalidDataException("Missing NPC encounter outcomes."));
                break;
            case WorkerAction.PrepareArrival:
                master.PrepareWorkerArrival(command.TransferId, command.WorkerId, command.DestinationId,
                    Required(command.VesselId), Required(command.VesselOwner), Required(command.VesselCheckpoint),
                    command.CharacterCheckpoints ?? throw new InvalidDataException("Missing character checkpoints."),
                    command.RequireOccupiedDestination, command.CheckpointLives, command.Pilot);
                break;
            case WorkerAction.PrepareSharedLanding:
                var landing = master.PrepareSharedLanding(command.TransferId, command.WorkerId, Required(command.Location),
                    Required(command.VesselId), Required(command.VesselOwner), Required(command.VesselCheckpoint),
                    command.CharacterCheckpoints ?? throw new InvalidDataException("Missing crew checkpoints."),
                    command.BootGeneration, command.CheckpointLives, command.VoyageFleet, command.VoyageCharacters, command.Pilot);
                return new(true, landing.Destination);
            case WorkerAction.ConfirmLandingRetirement:
                master.ConfirmLandingRetirement(command.TransferId, command.WorkerId, command.BootGeneration);
                break;
            case WorkerAction.SaveVoyageFleet:
                master.SaveVoyageFleet(command.WorkerId, command.BootGeneration,
                    command.VoyageFleet ?? throw new InvalidDataException("Missing voyage hulls."),
                    command.CharacterCheckpoints ?? throw new InvalidDataException("Missing voyage characters."),
                    command.CheckpointLives, command.MissionIds, command.Location);
                break;
            case WorkerAction.RecoverHostedWorker:
                master.RecoverManagedWorker(command.WorkerId, persistentHost: true, unexpectedExit: command.UnexpectedExit);
                break;
            case WorkerAction.SaveHostedStation:
                master.SaveHostedStation(command.WorkerId, command.BootGeneration, Required(command.StationCheckpoint),
                    command.VoyageFleet ?? [], command.CharacterCheckpoints ?? [], command.CheckpointLives, command.Location);
                break;
            case WorkerAction.SuspendHostedWorker:
                master.SuspendHostedWorker(command.WorkerId, command.BootGeneration);
                break;
            case WorkerAction.PrepareDeparture:
                master.PrepareWorkerDeparture(command.TransferId, command.WorkerId, Required(command.Location),
                    Required(command.VesselId), Required(command.VesselOwner), Required(command.Pilot), Required(command.VesselCheckpoint),
                    command.CharacterCheckpoints ?? throw new InvalidDataException("Missing character checkpoints."),
                    command.ProvisionVessel, command.MissionIds, command.MissionCheckpoint, command.RequireSourceSplit,
                    command.CheckpointLives, command.DestinationId == Guid.Empty ? null : command.DestinationId);
                break;
            case WorkerAction.CommitHandoff:
                master.CommitWorkerHandoff(command.TransferId, command.WorkerId, command.Players ?? []);
                break;
            case WorkerAction.ConfirmVoyageEntry:
                master.ConfirmVoyageEntry(command.TransferId, command.WorkerId, command.BootGeneration,
                    command.EntryHullSpawned, command.OutgoingVesselId, command.VesselCheckpoint);
                break;
            case WorkerAction.ReleaseHandoff:
                master.ReleaseWorkerHandoff(command.TransferId, command.WorkerId, command.StationCheckpoint,
                    command.StationCharacters, command.CheckpointLives, command.StationResident);
                break;
            case WorkerAction.CancelHandoff:
                master.CancelTransfer(command.TransferId, command.WorkerId);
                break;
            case WorkerAction.RejectHandoff:
                master.RejectWorkerHandoff(command.TransferId, command.WorkerId);
                break;
            case WorkerAction.Exited:
                master.ReportWorkerExited(command.WorkerId);
                break;
            case WorkerAction.RestartStation:
                master.RestartStation(command.WorkerId);
                break;
            case WorkerAction.RecoverManagedWorker:
                master.RecoverManagedWorker(command.WorkerId);
                break;
            case WorkerAction.InviteCrew:
                var invite = master.InvitePlayer(Required(command.Player), Required(command.Invitee), command.WorkerId);
                return new(true, command.WorkerId, InviteId: invite.Id);
            case WorkerAction.AcceptCrewInvite:
                master.AcceptInvite(Required(command.Player), command.InviteId, command.WorkerId);
                break;
            case WorkerAction.DeclineCrewInvite:
                master.DeclineInvite(Required(command.Player), command.InviteId, command.WorkerId);
                break;
            case WorkerAction.LeaveCrew:
                master.LeaveCrew(Required(command.Player), command.WorkerId);
                break;
            case WorkerAction.SavePlayerCharacter:
                master.SaveWorkerCharacter(command.WorkerId, Required(command.Player), Required(command.PlayerCheckpoint),
                    command.CharacterLife, command.BootGeneration);
                break;
            case WorkerAction.RecordPlayerDeath:
                master.RecordWorkerDeath(command.WorkerId, Required(command.Player), Required(command.PlayerCheckpoint),
                    command.CharacterLife, command.BootGeneration);
                break;
            case WorkerAction.RecordVesselLoss:
                master.RecordVesselLoss(command.WorkerId, Required(command.VesselId), command.VesselRevision,
                    command.BootGeneration, Required(command.Location), command.VesselCheckpoint);
                break;
            case WorkerAction.PublishCrewReputation:
                var change = command.ReputationChange ?? throw new InvalidDataException("Missing crew reputation change.");
                if (change.WorkerId != command.WorkerId) { throw new InvalidDataException("Reputation worker does not match its envelope."); }
                master.ApplyCrewReputationChange(command.Id, change);
                break;
            case WorkerAction.RequestSubmarineSwap:
                master.RequestSubmarineSwap(command.TransferId, command.WorkerId, Required(command.Player),
                    command.OutgoingVesselId, Required(command.VesselId), command.BootGeneration);
                break;
            case WorkerAction.RespondSubmarineSwap:
                master.RespondToSubmarineSwap(command.TransferId, Required(command.Player), command.ApproveSwap,
                    command.WorkerId, command.BootGeneration);
                break;
            case WorkerAction.ApplySubmarineSwap:
                master.ApplySubmarineSwap(command.TransferId, command.WorkerId, command.VesselCheckpoint,
                    Required(command.StationCheckpoint), command.StationCharacters, command.BootGeneration, command.CheckpointLives);
                break;
            case WorkerAction.CancelSubmarineSwap:
                master.CancelSubmarineSwap(command.TransferId, command.WorkerId, command.BootGeneration);
                break;
            default:
                throw new InvalidDataException("Unknown worker action.");
        }
        return new(true, command.WorkerId);
    }

    private static string Required(string? value) => string.IsNullOrWhiteSpace(value)
        ? throw new InvalidDataException("Missing required worker command value.") : value;

    private string RequestPath(Guid id) => Path.Combine(inbox, $"{id:N}.json");
    private string ReplyPath(Guid id) => Path.Combine(outbox, $"{id:N}.json");

    public static T Read<T>(string path)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return JsonSerializer.Deserialize<T>(stream) ?? throw new InvalidDataException($"Empty record in {Path.GetFileName(path)}.");
            }
            catch (IOException error) when (attempt < 10 && AtomicJsonFile.IsPublicationConflict(error))
            {
                Thread.Sleep(10);
            }
        }
    }

    public static void Publish<T>(string path, T value, bool flushToDisk = true) => AtomicJsonFile.Write(path, value, flushToDisk);
}
