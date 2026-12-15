using System.Collections.Immutable;

namespace BaroHub;

public sealed record City(string Id, int Supplies = 0, int Research = 0, string? OwnerId = null,
    string? StationProgressCheckpoint = null, string? LocationType = null, string? Faction = null, Guid? PosseId = null);
public sealed record Route(string Id, string From, string To);
public sealed record Ship(string Id, string RouteId, long DepartureShift, int TravelShifts, int Cargo,
    ShipStatus Status = ShipStatus.Underway, Guid? EncounterWorker = null, long? InterceptShift = null)
{
    public double ProgressAt(long shift) => Status == ShipStatus.Arrived ? 1
        : Math.Clamp((Math.Min(shift, InterceptShift ?? shift) - DepartureShift) / (double)TravelShifts, 0, 1);
}

public enum ShipStatus { Underway, Intercepted, Arrived, Destroyed }
public enum WorkerStatus { Starting, Ready, Draining, Stopped }
public enum TransferStatus { Prepared, Committed, Cancelled }
public enum TransferKind { Arrival, Departure }
public enum SubmarineSwapStatus { AwaitingApproval, Approved, Denied, Applied, Cancelled }
public enum TravelDisposition { StayOnWorker, JoinOccupiedWorker, SplitSource, Wait }

public sealed record Worker(Guid Id, string? CityId, string? RouteId, WorkerStatus Status, long AppliedWorldRevision,
    string? BootstrapVessel = null, string? StationCheckpoint = null, string[]? MissionIds = null,
    string? MissionCheckpoint = null, long MissionWorldRevision = -1, bool StartWithEmptyBerth = false,
    long BootGeneration = 0, string? VoyageRecoveryHull = null, VoyageHullCheckpoint[]? VoyageFleet = null,
    bool RecoveringFleet = false, string? HostedStationCheckpoint = null, bool HostSuspended = false);
public sealed record VoyageHullCheckpoint(string VesselId, string Archive, long VesselRevision, float X, float Y, bool Flipped);
public sealed record StationResidentHull(string VesselId, string Archive, long VesselRevision);
public sealed record Crew(Guid Id, string Leader);
public sealed record Player(string Id, Guid CrewId, Guid WorkerId, string Checkpoint, string? VesselId = null,
    bool IsLoaded = false, Dictionary<string, float>? FactionReputation = null,
    long CharacterLife = 0, string? DeadCharacter = null, string? LastCityId = null,
    PlayerReconnect? Reconnect = null, string? DisplayName = null);
public sealed record FactionReputationRules(float Minimum, float Maximum, float Initial,
    float RecoveryThreshold = 0, float RecoveryPerShift = 0);
public sealed record CrewReputationChange(Guid WorkerId, long BootGeneration, string ActorId, Guid CrewId,
    string FactionId, float Delta, string[]? ParticipatingPlayers = null);
public sealed record VesselLoss(Guid WorkerId, string NativeName, string[] ArchivedHulls, long Shift, string? ReplacementId = null);
public sealed record Vessel(string Id, string OwnerId, Guid? WorkerId, string? Berth, string Checkpoint,
    long Revision = 0, VesselLoss? Loss = null, Guid? PosseId = null, Guid? OperatingCrewId = null);
public sealed record Invite(Guid Id, Guid CrewId, string Invitee);
public sealed record Transfer(Guid Id, Guid Source, Guid Destination, ImmutableArray<string> Players, TransferKind Kind,
    string VesselId, string VesselCheckpoint, TransferStatus Status, bool SourceReleased = false, Guid? DepartingCrew = null,
    bool RequiresOccupiedDestination = false, string? EntryRoute = null, long? EntryBootGeneration = null,
    bool EntryHullSpawned = false, string? LandingCity = null, bool DockAtDestination = false, bool SourceHullRetired = false);
public sealed record SubmarineSwap(Guid Id, Guid WorkerId, string CityId, string RequestedBy, string OwnerId,
    string? OutgoingId, long OutgoingRevision, string IncomingId, long IncomingRevision, SubmarineSwapStatus Status,
    long BootGeneration = 0);
public sealed record TravelDecision(TravelDisposition Disposition, Guid? DestinationWorker = null);
public sealed record RoundMove(Guid Id, Guid WorkerId, string? CityId, string? RouteId, string? Pilot,
    Guid? IdleDestination, bool Completed = false);

public sealed class Campaign
{
    public long Revision { get; set; }
    public long WorldRevision { get; set; }
    public long Shift { get; set; }
    public DateTimeOffset NextShiftAt { get; set; }
    public TimeSpan ShiftInterval { get; set; } = TimeSpan.FromMinutes(10);
    public bool RunWhileEmpty { get; set; }
    public bool PvpEnabled { get; set; }
    public bool Permadeath { get; set; }
    public TimeSpan? PausedShiftRemaining { get; set; }
    public DateTimeOffset? ClockObservedAt { get; set; }
    public string? NativeCheckpoint { get; set; }
    public NpcTrafficMap? NpcTraffic { get; set; }
    public Dictionary<Guid, NpcEncounterClaim> NpcEncounterClaims { get; init; } = [];
    public Dictionary<Guid, HashSet<Guid>> NpcEncounterReceipts { get; init; } = [];
    public string? StartCityId { get; init; }
    public Dictionary<string, City> Cities { get; init; } = [];
    public Dictionary<string, Route> Routes { get; init; } = [];
    public Dictionary<string, Ship> Ships { get; init; } = [];
    public Dictionary<Guid, Worker> Workers { get; init; } = [];
    public Dictionary<Guid, Crew> Crews { get; init; } = [];
    public Dictionary<string, Player> Players { get; init; } = [];
    public Dictionary<string, string> PlayerResearch { get; init; } = [];
    public Dictionary<string, Vessel> Vessels { get; init; } = [];
    public Dictionary<Guid, Invite> Invites { get; init; } = [];
    public Dictionary<Guid, Posse> Posses { get; init; } = [];
    public Dictionary<Guid, PosseInvitation> PosseInvitations { get; init; } = [];
    public Dictionary<Guid, AssetGift> AssetGifts { get; init; } = [];
    public Dictionary<Guid, Transfer> Transfers { get; init; } = [];
    public Dictionary<Guid, SubmarineSwap> SubmarineSwaps { get; init; } = [];
    public Dictionary<Guid, RoundMove> RoundMoves { get; init; } = [];
    public Dictionary<string, FactionReputationRules> FactionReputation { get; init; } = [];
    public Dictionary<Guid, CrewReputationChange> ReputationChanges { get; init; } = [];

    public float GetPersonalReputation(string playerId, string factionId) =>
        Players[playerId].FactionReputation?.GetValueOrDefault(factionId, FactionReputation[factionId].Initial)
        ?? FactionReputation[factionId].Initial;

    public float GetEffectiveReputation(string playerId, string factionId) =>
        GetPersonalReputation(Crews[Players[playerId].CrewId].Leader, factionId);

    public bool HasHelmAccess(string playerId, Guid workerId, string vesselId) =>
        Players.TryGetValue(playerId, out var player) && player.WorkerId == workerId &&
        Vessels.TryGetValue(vesselId, out var vessel) && vessel.WorkerId == workerId && vessel.Loss is null &&
        MayPilotVessel(player, vessel) && player.Reconnect is null &&
        !Transfers.Values.Any(transfer => transfer.Status == TransferStatus.Prepared && transfer.Players.Contains(playerId));

    public bool IsPosseMember(Guid? posseId, string playerId) => posseId is Guid id &&
        Posses.TryGetValue(id, out var posse) && posse.Members.Contains(playerId, StringComparer.Ordinal);

    public bool CanUseSharedVessel(string playerId, Vessel vessel) => vessel.Loss is null &&
        (vessel.OwnerId == playerId || IsPosseMember(vessel.PosseId, playerId));

    public bool MayPilotVessel(Player player, Vessel vessel)
    {
        if (vessel.Loss is not null) { return false; }
        if (vessel.OperatingCrewId is Guid operating && Players.Values.Any(member => member.CrewId == operating &&
            member.IsLoaded && member.WorkerId == vessel.WorkerId)) { return player.CrewId == operating; }
        return CanUseSharedVessel(player.Id, vessel) || Players.TryGetValue(vessel.OwnerId, out var owner) && owner.CrewId == player.CrewId;
    }

    public bool CanManageStation(string playerId, City station) => station.OwnerId is not null &&
        (station.OwnerId == playerId || IsPosseMember(station.PosseId, playerId));

    public string? SubmarineSwapApprover(Vessel vessel, Guid workerId, string requester) =>
        Players.Values.Where(player => player.WorkerId == workerId && player.IsLoaded && player.Reconnect is null &&
            CanUseSharedVessel(player.Id, vessel))
            .OrderByDescending(player => player.Id == vessel.OwnerId).ThenByDescending(player => player.Id == requester)
            .ThenBy(player => player.Id, StringComparer.Ordinal).FirstOrDefault()?.Id;
}

// The adapter updates the supplied draft synchronously. Durable external effects belong in the commit.
public interface IWorldSimulation
{
    void Advance(Campaign draft);
}

public interface IStationProgressSimulation : IWorldSimulation
{
    void MergeStationProgress(Campaign draft, string cityId, string stationCheckpoint);
}
