using Barotrauma;

namespace BaroHub.Networking;

internal enum HandoffOpcode { Ready, Offer, Attached, DepartCrew, OpenShipyard, ShipyardCatalog, RequestSubSwap, ApproveSubSwap, DecideSubSwap,
    WreckedHull, VoyageHullPart, VoyageHullReady, NpcTrafficRequest, NpcTrafficClock, NpcTrafficBatch,
    RetireVoyageHull, VoyageHullRetired, PersonalResearch, GatewayReady, GatewayConfiguration }

[NetworkSerialize]
internal readonly record struct GatewayReady(int Version) : INetSerializableStruct
{
    public const int CurrentVersion = 1;
    public const int DiscoveryVersion = 2;
}

[NetworkSerialize]
internal readonly record struct GatewayConfiguration(int Version, string AdvertisedHost,
    [property: NetworkSerialize(ArrayMaxSize = ClientHandoff.MaximumWorkerPorts)] int[] WorkerPorts) : INetSerializableStruct;

[NetworkSerialize]
internal readonly record struct HandoffReady(int Version, ushort Round = 0) : INetSerializableStruct
{
    public const int CurrentVersion = 10;
}

[NetworkSerialize]
internal readonly record struct HandoffOffer(string Transfer, string Host, int Port, bool StationRestart = false) : INetSerializableStruct;

[NetworkSerialize]
internal readonly record struct HandoffAttached(string Transfer) : INetSerializableStruct;

[NetworkSerialize]
internal readonly record struct CrewDepartureRequest(int Station, int Destination,
    [property: NetworkSerialize(ArrayMaxSize = 32)] Identifier[] MissionIds) : INetSerializableStruct;

[NetworkSerialize]
internal readonly record struct ShipyardOpen(int Station) : INetSerializableStruct;

[NetworkSerialize]
internal readonly record struct ShipyardCatalog(int Station, string DockedVesselId, bool First, bool Last,
    [property: NetworkSerialize(ArrayMaxSize = 32)] string[] VesselIds,
    [property: NetworkSerialize(ArrayMaxSize = 32)] string[] Names,
    [property: NetworkSerialize(ArrayMaxSize = 32)] int[] Berths) : INetSerializableStruct
{
    public const int BatchSize = 32;
}

[NetworkSerialize]
internal readonly record struct SubSwapRequest(int Station, string VesselId) : INetSerializableStruct;

[NetworkSerialize]
internal readonly record struct SubSwapApproval(string Operation, string Requester, string IncomingName) : INetSerializableStruct;

[NetworkSerialize]
internal readonly record struct SubSwapDecision(string Operation, bool Approved) : INetSerializableStruct;

[NetworkSerialize]
internal readonly record struct WreckedHull(ushort Round, ushort EntityId) : INetSerializableStruct;

[NetworkSerialize]
internal readonly record struct VoyageHullPart(ushort Round, ushort EntityId, ushort Offset, float X, float Y, bool Flipped,
    int Part, int Count, [property: NetworkSerialize(ArrayMaxSize = 1024)] byte[] Bytes) : INetSerializableStruct
{
    public const int PartSize = 1024;
}

[NetworkSerialize]
internal readonly record struct VoyageHullReady(ushort Round, ushort EntityId) : INetSerializableStruct;

[NetworkSerialize]
internal readonly record struct RetireVoyageHull(ushort Round, ushort EntityId, ushort Replacement, float DockX, float DockY)
    : INetSerializableStruct;

[NetworkSerialize]
internal readonly record struct VoyageHullRetired(ushort Round, ushort EntityId) : INetSerializableStruct;

[NetworkSerialize]
internal readonly record struct NpcTrafficRequest(ushort Round, int Request, long CatalogRevision) : INetSerializableStruct;

[NetworkSerialize]
internal readonly record struct NpcTrafficClock(ushort Round, int Request, long Revision, string Seed, int LocationCount,
    int BatchCount, float Fraction, float ShiftSeconds, bool Running) : INetSerializableStruct;

[NetworkSerialize]
internal readonly record struct NpcShipWire(string Prefab, int From, int To, int Age, int Duration,
    [property: NetworkSerialize(ArrayMaxSize = 4096)] int[] Path, float HeldFraction = -1f) : INetSerializableStruct;

[NetworkSerialize]
internal readonly record struct NpcTrafficBatch(ushort Round, long Revision, int Index,
    [property: NetworkSerialize(ArrayMaxSize = 16)] NpcShipWire[] Ships) : INetSerializableStruct
{
    public const int BatchSize = 16;
}

[NetworkSerialize]
internal readonly record struct PersonalResearchSnapshot(ushort Round, bool CanSelect, string Projects,
    [property: NetworkSerialize(ArrayMaxSize = 256)] Identifier[] Tiers, bool ManagedStation, bool CanManageStation) : INetSerializableStruct;
