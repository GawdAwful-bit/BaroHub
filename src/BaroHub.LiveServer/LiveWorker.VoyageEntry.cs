using System.Xml;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;
using BaroHub.GameIntegration;
using BaroHub.Networking;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace BaroHub.LiveServer;

internal sealed partial class LiveWorker
{
    private sealed record VoyageArchive(byte[] Bytes, Vector2 Dimensions);
    private sealed record HullDelivery(Vector2 Position, int Sent, bool Acknowledged = false);
    private sealed record LiveVoyageHull(Submarine Hull, byte[] Bytes, bool Flipped, Dictionary<Client, HullDelivery> Recipients);
    private sealed record RetiredHull(Vector2 DockPosition, ushort? LastSentEvent, HashSet<Client> Acknowledged);
    private static LiveWorker? voyageWorker;
    private Campaign? voyageWorld;
    private Level? voyageLevel;
    private ushort voyageRound;
    private int voyageEntityFloor;
    private readonly Dictionary<Guid, VoyageArchive> voyageArchives = [];
    private readonly Dictionary<Guid, LiveVoyageHull> voyageHulls = [];
    private readonly Dictionary<ushort, RetiredHull> retiredVoyageHulls = [];
    private readonly HashSet<Entity> retiredHullEntities = [];
    private readonly Dictionary<Guid, Guid> voyageAcknowledgements = [];
    private readonly HashSet<Guid> rejectedVoyageEntries = [];

    private void InstallVoyageEntry()
    {
        voyageWorker = this;
        patches.Patch(AccessTools.DeclaredMethod(typeof(GameServer), "ClientWriteIngame"),
            prefix: new HarmonyMethod(typeof(LiveWorker), nameof(WaitForHullReplication)));
        patches.Patch(AccessTools.Method(typeof(Item), "CanClientAccess", [typeof(Client)]),
            postfix: new HarmonyMethod(typeof(LiveWorker), nameof(RestrictHelm)));
        InstallHullEventRetirement();
        if (handoffs is not null)
        {
            handoffs.ConfirmVoyageHull = ConfirmReplica;
            handoffs.ConfirmVoyageRetirement = ConfirmHullRetirement;
        }
    }

    private void UpdateVoyageEntries(Campaign state, Worker worker)
    {
        voyageWorld = state;
        UpdateVoyageScene();
        foreach (var (transfer, command) in voyageAcknowledgements.ToArray())
        {
            if (link.Receive(command) is not { } reply) { continue; }
            voyageAcknowledgements.Remove(transfer);
            if (!reply.Accepted) { Console.Error.WriteLine($"Voyage entry {transfer} is waiting: {reply.Error}"); }
        }
        if (worker.RouteId is not { } routeId || Level.Loaded is not { } level || handoffs is null) { return; }
        var clients = GameMain.Server.ConnectedClients.Where(client => client.InGame).ToArray();
        foreach (var hull in voyageHulls.Values)
        {
            foreach (var disconnected in hull.Recipients.Keys.Where(client => !clients.Contains(client)).ToArray())
            {
                hull.Recipients.Remove(disconnected);
            }
            foreach (var client in clients.Where(client => handoffs.IsSceneReady(client, campaign.RoundID)))
            {
                SendHullParts(hull, client);
            }
        }
        foreach (var (id, retired) in retiredVoyageHulls)
        {
            retired.Acknowledged.RemoveWhere(client => !clients.Contains(client));
            foreach (var client in clients.Where(client => !retired.Acknowledged.Contains(client) && !client.NeedsMidRoundSync &&
                (retired.LastSentEvent is not ushort last || unchecked((short)(last - client.LastRecvEntityEventID)) <= 0) &&
                handoffs.IsSceneReady(client, campaign.RoundID) && voyageHulls.Values.All(hull => HasReplica(client, hull))))
            {
                handoffs.RetireVoyageHull(client, new(campaign.RoundID, id, Submarine.MainSub?.ID ?? 0,
                    retired.DockPosition.X, retired.DockPosition.Y));
            }
        }
        if (!clients.All(client => handoffs.IsSceneReady(client, campaign.RoundID)) ||
            worker.Status != WorkerStatus.Ready || state.WorldRevision != worker.AppliedWorldRevision) { return; }

        // A second crew may be waiting at either end. Each load uses the current
        // physics state after any previous hull was added in this same tick.
        foreach (var transfer in state.Transfers.Values.Where(transfer => transfer.Destination == worker.Id &&
                     transfer.EntryRoute is not null && transfer.Status == TransferStatus.Prepared).OrderBy(transfer => transfer.Id))
        {
            if (voyageAcknowledgements.ContainsKey(transfer.Id) || rejectedVoyageEntries.Contains(transfer.Id)) { continue; }
            if (voyageHulls.TryGetValue(transfer.Id, out var spawned))
            {
                if ((!transfer.EntryHullSpawned || transfer.EntryBootGeneration != bootGeneration) &&
                    clients.All(client => HasReplica(client, spawned)))
                {
                    ConfirmEntry(transfer.Id, spawned: true);
                }
                continue;
            }
            if (TryPrepareVoyageArchive(transfer) is not { } archive) { continue; }
            bool fromStart = state.Routes[transfer.EntryRoute!].From == state.Routes[routeId].From;
            if (NativeVoyageEntry.FindClearSpawn(level, archive.Dimensions, fromStart) is not { } position) { continue; }
            if (!transfer.SourceReleased)
            {
                if (transfer.EntryBootGeneration != bootGeneration)
                {
                    var residents = state.Vessels.Values.Where(vessel => vessel.WorkerId == worker.Id).ToArray();
                    if (residents.Length == 1 && Submarine.MainSub is { Info.IsPlayer: true } primary &&
                        BoundVessel(residents, primary) is { } resident)
                    {
                        string checkpoint = $"{Guid.NewGuid():N}.sub";
                        NativeRoundCheckpoint.SaveVoyageHull(primary, Path.Combine(world, "vessels", checkpoint));
                        ConfirmEntry(transfer.Id, spawned: false, resident.Id, checkpoint);
                    }
                    else { ConfirmEntry(transfer.Id, spawned: false); }
                }
                continue;
            }
            if (!clients.All(HasVoyageScene)) { continue; }
            using var info = NativeLiveHull.ReadArchive(archive.Bytes);
            info.FilePath = NativeRoundCheckpoint.Resolve(Path.Combine(world, "vessels"), transfer.VesselCheckpoint, ".sub");
            NativeVesselLoss.Stamp(info, transfer.VesselId);
            var (id, offset) = NativeLiveHull.Allocate(info, voyageEntityFloor, retiredVoyageHulls.Keys.ToHashSet());
            voyageEntityFloor = NativeLiveHull.EndOfRange(info, offset) + 1;
            bool flipped = fromStart ? level.Mirrored : !level.Mirrored;
            var hull = NativeLiveHull.Load(info, id, offset, position, flipped);
            voyageHulls.Add(transfer.Id, new LiveVoyageHull(hull, archive.Bytes, flipped, []));
            voyageArchives.Remove(transfer.Id);
            Console.WriteLine($"Spawned incoming hull {transfer.VesselId} ({id}) in round {campaign.RoundID} at {position}.");
        }
    }

    private void UpdateVoyageScene()
    {
        if (voyageLevel == Level.Loaded && voyageRound == campaign.RoundID) { return; }
        voyageLevel = Level.Loaded;
        voyageRound = campaign.RoundID;
        voyageHulls.Clear();
        retiredVoyageHulls.Clear();
        retiredHullEntities.Clear();
        voyageEntityFloor = 1;
        voyageArchives.Clear();
        rejectedVoyageEntries.Clear();
        awayFromStart.Clear();
    }

    private VoyageArchive? TryPrepareVoyageArchive(Transfer transfer)
    {
        if (voyageArchives.TryGetValue(transfer.Id, out var archive)) { return archive; }
        try
        {
            string path = NativeRoundCheckpoint.Resolve(Path.Combine(world, "vessels"), transfer.VesselCheckpoint, ".sub");
            if (new FileInfo(path).Length > NativeLiveHull.MaximumArchiveBytes)
            {
                throw new InvalidDataException("The submarine archive is too large for occupied-voyage entry.");
            }
            byte[] bytes = File.ReadAllBytes(path);
            using var info = NativeLiveHull.ReadArchive(bytes);
            archive = new VoyageArchive(bytes, info.Dimensions);
            voyageArchives.Add(transfer.Id, archive);
            return archive;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or XmlException)
        {
            Console.Error.WriteLine($"Could not prepare shared voyage entry {transfer.Id}: {error.Message}");
            rejectedVoyageEntries.Add(transfer.Id);
            if (!transfer.SourceReleased)
            {
                Guid command = Guid.NewGuid();
                link.Send(new WorkerCommand(command, WorkerAction.RejectHandoff, options.WorkerId, TransferId: transfer.Id));
                voyageAcknowledgements.Add(transfer.Id, command);
            }
            return null;
        }
    }

    private void ConfirmEntry(Guid transfer, bool spawned, string? resident = null, string? checkpoint = null)
    {
        var command = new WorkerCommand(Guid.NewGuid(), WorkerAction.ConfirmVoyageEntry, options.WorkerId,
            TransferId: transfer, BootGeneration: bootGeneration, EntryHullSpawned: spawned,
            OutgoingVesselId: resident, VesselCheckpoint: checkpoint);
        link.Send(command);
        voyageAcknowledgements.Add(transfer, command.Id);
    }

    private void SendHullParts(LiveVoyageHull hull, Client client)
    {
        if (!hull.Recipients.TryGetValue(client, out var delivery))
        {
            delivery = new HullDelivery(hull.Hull.WorldPosition, 0);
        }
        int count = (hull.Bytes.Length + VoyageHullPart.PartSize - 1) / VoyageHullPart.PartSize;
        // Small, indexed messages avoid a large burst and can be assembled in any order.
        int target = Math.Min(count, delivery.Sent + 24);
        for (int index = delivery.Sent; index < target; index++)
        {
            int start = index * VoyageHullPart.PartSize;
            var bytes = hull.Bytes.AsSpan(start, Math.Min(VoyageHullPart.PartSize, hull.Bytes.Length - start)).ToArray();
            handoffs?.SendVoyageHull(client, new VoyageHullPart(campaign.RoundID, hull.Hull.ID, hull.Hull.IdOffset,
                delivery.Position.X, delivery.Position.Y, hull.Flipped, index, count, bytes));
        }
        hull.Recipients[client] = delivery with { Sent = target };
    }

    private void ConfirmReplica(VoyageHullReady receipt, Client client)
    {
        if (receipt.Round != campaign.RoundID || handoffs?.IsSceneReady(client, receipt.Round) != true) { return; }
        var hull = voyageHulls.Values.FirstOrDefault(voyage => voyage.Hull.ID == receipt.EntityId);
        if (hull is null || !hull.Recipients.TryGetValue(client, out var delivery) ||
            delivery.Sent * VoyageHullPart.PartSize < hull.Bytes.Length) { return; }
        hull.Recipients[client] = delivery with { Acknowledged = true };
    }

    private static bool HasReplica(Client client, LiveVoyageHull hull) =>
        hull.Recipients.TryGetValue(client, out var delivery) && delivery.Acknowledged;

    private bool HasVoyageHullReplicas(Client client) => voyageLevel != Level.Loaded || voyageRound != campaign.RoundID ||
        voyageHulls.Values.All(hull => HasReplica(client, hull));

    private bool HasVoyageScene(Client client) => HasVoyageHullReplicas(client) &&
        (voyageLevel != Level.Loaded || voyageRound != campaign.RoundID ||
            retiredVoyageHulls.Values.All(hull => hull.Acknowledged.Contains(client)));

    private void ConfirmHullRetirement(VoyageHullRetired receipt, Client client)
    {
        if (receipt.Round == campaign.RoundID && handoffs?.IsSceneReady(client, receipt.Round) == true &&
            retiredVoyageHulls.TryGetValue(receipt.EntityId, out var retired))
        {
            retired.Acknowledged.Add(client);
        }
    }

    private static bool WaitForHullReplication(Client c)
    {
        if (voyageWorker is not { } worker) { return true; }
        if (worker.voyageWorld is { } state && (worker.options.CrewSessions && worker.MustHoldForReturn(state, c) ||
            worker.NeedsRecoveredCharacter(state, c) ||
            AccountKey(c) is { } account && worker.ReleasedLandingFor(state, account) is not null ||
            state.Transfers.Values.Any(transfer => transfer.Destination == worker.options.WorkerId &&
            (transfer.DockAtDestination && transfer.Status == TransferStatus.Prepared ||
                transfer.LandingCity is not null && transfer.Status == TransferStatus.Prepared && transfer.SourceReleased &&
                AccountKey(c) is { } traveller && transfer.Players.Contains(traveller) ||
                transfer.EntryRoute is not null && transfer.Status != TransferStatus.Cancelled && transfer.SourceReleased &&
                AccountKey(c) is { } id && transfer.Players.Contains(id) && !worker.attached.Contains((transfer.Id, id)) &&
                (transfer.Status == TransferStatus.Prepared || state.Players[id].WorkerId == worker.options.WorkerId &&
                    state.Players[id].VesselId == transfer.VesselId)))))
        {
            c.SpectateOnly = true;
            c.SpectatePos ??= Submarine.MainSub?.WorldPosition ?? Vector2.Zero;
            if (c.Character is { } temporary)
            {
                GameMain.Server.SetClientCharacter(c, null);
                if (AccountKey(c) is { } owner && worker.disconnects.GetValueOrDefault(owner)?.Body == temporary)
                {
                    temporary.Enabled = false;
                }
                else { NativeCharacterTransfer.Retire(temporary); }
            }
        }
        // Keep the native stream moving so it can acknowledge updates already sent before the hull was retired.
        return worker.HasVoyageHullReplicas(c);
    }

    private static void RestrictHelm(Item __instance, Client __0, ref bool __result)
    {
        if (!__result || voyageWorker is not { voyageWorld: { } state } worker || __instance.Submarine is not { } hull ||
            __instance.GetComponent<Steering>() is null && worker.departure?.Split?.Hull != hull) { return; }
        if (worker.departure?.Split?.Hull == hull)
        {
            __result = false;
            return;
        }
        var registered = state.Vessels.Values.Where(vessel => vessel.WorkerId == worker.options.WorkerId).ToArray();
        if (BoundVessel(registered, hull) is not { } vessel)
        {
            // A staged arrival has a native hull already, but control belongs to
            // the source crew until the master commits the transfer.
            if (worker.voyageHulls.Values.Any(entry => entry.Hull == hull)) { __result = false; }
            return;
        }
        __result = AccountKey(__0) is { } account && state.HasHelmAccess(account, worker.options.WorkerId, vessel.Id);
    }
}
