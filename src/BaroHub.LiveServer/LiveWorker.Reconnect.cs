using Barotrauma;
using Barotrauma.Networking;
using BaroHub.GameIntegration;
using Microsoft.Xna.Framework;

namespace BaroHub.LiveServer;

internal sealed partial class LiveWorker
{
    private sealed record DisconnectSave(WorkerCommand Request, Character? Body, bool Submitted = false,
        bool Retiring = false, Guid? Confirmation = null);
    private sealed record ReturnSpawn(Guid Operation, Guid Command, Character? Body);

    private readonly Dictionary<string, DisconnectSave> disconnects = new(StringComparer.Ordinal);
    private readonly Dictionary<Client, (Guid Command, long RetryAt)> returnRoutes = [];
    private readonly Dictionary<string, ReturnSpawn> returnSpawns = new(StringComparer.Ordinal);
    private readonly HashSet<(Client Client, Guid Operation, Guid Worker)> returnOffers = [];
    private readonly HashSet<Client> confirmedAssignments = [];

    private void BeginDisconnect(Client client, string account)
    {
        if (HostStopping || crewDeparture?.Release is not null ||
            disconnects.ContainsKey(account) || returnSpawns.ContainsKey(account) ||
            departure?.Originals.ContainsKey(account) == true || crewDeparture?.Passengers.ContainsKey(account) == true) { return; }
        try
        {
            var state = LocalWorkerLink.ReadWorld(statePath);
            if (!state.Players.TryGetValue(account, out var player) || player.WorkerId != options.WorkerId || player.Reconnect is not null ||
                state.Transfers.Values.Any(transfer => transfer.Status == TransferStatus.Prepared && transfer.Players.Contains(account)) ||
                submarineSwap is not null) { return; }
            if (client.Character is null && state.Transfers.Values.Any(transfer => transfer.Status == TransferStatus.Committed &&
                transfer.Destination == options.WorkerId && transfer.Players.Contains(account) && !attached.Contains((transfer.Id, account)))) { return; }

            Character? body = client.Character is { IsDead: false, Removed: false } live ? live : null;
            string? checkpoint = null;
            long life = player.CharacterLife;
            if (body is not null)
            {
                checkpoint = NativeCharacterTransfer.Capture(client);
                if (characterOwners.TryGetValue(body, out var owner)) { life = owner.Life; }
            }
            var request = new WorkerCommand(Guid.NewGuid(), WorkerAction.RecordDisconnect, options.WorkerId, TransferId: Guid.NewGuid(),
                Player: account, PlayerCheckpoint: checkpoint, BootGeneration: bootGeneration, CharacterLife: life);
            disconnects.Add(account, new DisconnectSave(request, body));
            if (body is not null) { body.Enabled = false; }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Console.Error.WriteLine($"Could not submit the disconnect checkpoint: {error.Message}");
        }
    }

    private void ProcessDisconnects()
    {
        foreach (var (account, saved) in disconnects.ToArray())
        {
            if (!saved.Submitted)
            {
                if (nativeRoundMove is not null || roundMoveRequest is not null) { continue; }
                link.Send(saved.Request);
                disconnects[account] = saved with { Submitted = true };
                continue;
            }
            if (!saved.Retiring)
            {
                if (link.Receive(saved.Request.Id) is not { } reply) { continue; }
                if (!reply.Accepted)
                {
                    if (saved.Body is { Removed: false } live) { live.Enabled = true; }
                    Console.Error.WriteLine($"Disconnect checkpoint rejected: {reply.Error}");
                    disconnects.Remove(account);
                    continue;
                }
                if (saved.Body is { Removed: false } retired)
                {
                    if (FindClient(account) is { } client && client.Character == retired) { GameMain.Server.SetClientCharacter(client, null); }
                    NativeCharacterTransfer.Retire(retired);
                }
                disconnects[account] = saved with { Retiring = true };
                continue;
            }
            if (saved.Body is { Removed: false }) { continue; }
            if (saved.Confirmation is Guid confirmation)
            {
                if (link.Receive(confirmation) is not { } reply) { continue; }
                if (!reply.Accepted) { Console.Error.WriteLine($"Could not confirm retirement of the disconnected character: {reply.Error}"); }
                disconnects.Remove(account);
                continue;
            }
            Guid command = Guid.NewGuid();
            link.Send(new WorkerCommand(command, WorkerAction.ConfirmDisconnectRetirement, options.WorkerId,
                TransferId: saved.Request.TransferId, Player: account, BootGeneration: bootGeneration));
            disconnects[account] = saved with { Confirmation = command };
        }
    }

    private bool HoldingReturn(Campaign state, string account) => disconnects.ContainsKey(account) || returnSpawns.ContainsKey(account) ||
        state.Players.GetValueOrDefault(account)?.Reconnect is not null;

    private void TickReturningPlayers(Campaign state, Worker worker)
    {
        foreach (var (account, staged) in returnSpawns.ToArray())
        {
            if (link.Receive(staged.Command) is not { } reply) { continue; }
            returnSpawns.Remove(account);
            var client = FindClient(account);
            if (!reply.Accepted || client is null)
            {
                if (staged.Body is { Removed: false } abandoned) { NativeCharacterTransfer.Retire(abandoned); }
                if (reply.Accepted && state.Players.TryGetValue(account, out var absent))
                {
                    // The client vanished after staging. Keep the durable checkpoint and release the abandoned spawn.
                    var request = new WorkerCommand(Guid.NewGuid(), WorkerAction.RecordDisconnect, worker.Id, TransferId: Guid.NewGuid(),
                        Player: account, BootGeneration: bootGeneration, CharacterLife: absent.CharacterLife);
                    disconnects[account] = new DisconnectSave(request, staged.Body);
                }
                continue;
            }
            if (staged.Body is { } body)
            {
                body.Enabled = true;
                client.SpectateOnly = false;
                Attach(client, body);
            }
            else
            {
                if (state.Players[account].DeadCharacter is { } death)
                {
                    InstallNativeCharacter(account, NativeCharacterTransfer.ReadDeath(death, account));
                }
                client.SpectateOnly = false;
            }
            fleetCharactersToRestore.Remove(account);
            foreach (var transfer in state.Transfers.Values.Where(transfer => transfer.Destination == worker.Id &&
                transfer.Status == TransferStatus.Committed && transfer.Players.Contains(account)))
            {
                attached.Add((transfer.Id, account));
            }
            handoffs?.Attached(client, staged.Operation);
        }

        foreach (var client in returnRoutes.Keys.Where(client => !GameMain.Server.ConnectedClients.Contains(client)).ToArray())
        {
            Guid command = returnRoutes[client].Command;
            if (command != Guid.Empty && link.Receive(command) is null) { continue; }
            returnRoutes.Remove(client);
        }
        returnOffers.RemoveWhere(offer => !GameMain.Server.ConnectedClients.Contains(offer.Client));
        confirmedAssignments.RemoveWhere(client => !GameMain.Server.ConnectedClients.Contains(client));
        foreach (var client in GameMain.Server.ConnectedClients.Where(client => client.InGame && !client.NeedsMidRoundSync).ToArray())
        {
            if (AccountKey(client) is not { } account || !state.Players.TryGetValue(account, out var player) ||
                returnSpawns.ContainsKey(account) || handoffs?.IsReady(client) != true) { continue; }
            if (player.Reconnect is not { } returning)
            {
                RouteInterruptedHandoff(state, worker, client, player);
                continue;
            }
            if (!returning.Retired && state.Workers[returning.Source] is { Status: WorkerStatus.Ready, HostSuspended: false } source &&
                source.BootGeneration == returning.SourceGeneration) { continue; }

            // The authority revalidates the former crew and the destination, including on the target worker.
            var pending = returnRoutes.GetValueOrDefault(client);
            if (pending.Command != Guid.Empty)
            {
                if (link.Receive(pending.Command) is not { } reply) { continue; }
                returnRoutes[client] = (Guid.Empty, Environment.TickCount64 + 750);
                if (!reply.Accepted) { continue; }
                if (reply.WorkerId != worker.Id) { OfferReturn(state, client, returning.Id, reply.WorkerId); continue; }
                if (returning.Destination != worker.Id || !HasVoyageScene(client)) { continue; }
                StageReturningPlayer(state, worker, player, returning);
                continue;
            }
            if (Environment.TickCount64 < pending.RetryAt) { continue; }
            Guid command = Guid.NewGuid();
            link.Send(new WorkerCommand(command, WorkerAction.RouteReturn, worker.Id, TransferId: returning.Id,
                Player: account, BootGeneration: bootGeneration));
            returnRoutes[client] = (command, pending.RetryAt);
        }
    }

    private void RouteInterruptedHandoff(Campaign state, Worker worker, Client client, Player player)
    {
        var transfer = state.Transfers.Values.LastOrDefault(candidate => candidate.SourceReleased && candidate.Players.Contains(player.Id) &&
            (candidate.LandingCity is null || candidate.SourceHullRetired) && candidate.Destination != worker.Id &&
            (candidate.Status == TransferStatus.Prepared && player.WorkerId == candidate.Source ||
                candidate.Status == TransferStatus.Committed && candidate.Destination == player.WorkerId));
        if (transfer is not null)
        {
            OfferReturn(state, client, transfer.Id, transfer.Destination);
        }
        else if (player.WorkerId != worker.Id && player.IsLoaded == false)
        {
            // A clean host restart can preserve a saved assignment without a pending transfer.
            OfferReturn(state, client, player.WorkerId, player.WorkerId);
        }
        else if (player.WorkerId == worker.Id && client.Character is not null && confirmedAssignments.Add(client))
        {
            handoffs?.Attached(client, worker.Id);
        }
    }

    private void OfferReturn(Campaign state, Client client, Guid operation, Guid destination)
    {
        if (!state.Workers.TryGetValue(destination, out var worker) || worker.Status != WorkerStatus.Ready ||
            ReadWorkerReport(destination) is not { } report || report.WorldRevision != state.WorldRevision ||
            report.BootGeneration != worker.BootGeneration || !returnOffers.Add((client, operation, destination))) { return; }
        handoffs?.Offer(client, operation, report);
    }

    private void StageReturningPlayer(Campaign state, Worker worker, Player player, PlayerReconnect reconnect)
    {
        Character? body = null;
        if (!string.IsNullOrEmpty(player.Checkpoint))
        {
            var memberHull = state.Players.Values.Where(member => member.CrewId == reconnect.FormerCrew && member.IsLoaded &&
                member.WorkerId == worker.Id).Select(member => FindClient(member.Id)?.Character?.Submarine)
                .FirstOrDefault(hull => hull is { Info.IsPlayer: true, Removed: false });
            var savedHull = player.VesselId is { } vessel ? ByVesselId(vessel) : null;
            var crewHull = reconnect.WithCrew ? savedHull ?? memberHull : null;
            body = worker.CityId is not null && crewHull is null ? CreateArrivalBody(state, player.Id, TransferKind.Arrival)
                : CreateArrivalBody(state, player.Id, TransferKind.Departure, crewHull);
            body.Enabled = false;
        }
        Guid command = Guid.NewGuid();
        link.Send(new WorkerCommand(command, WorkerAction.CompleteReturn, worker.Id, TransferId: reconnect.Id,
            Player: player.Id, BootGeneration: bootGeneration));
        returnSpawns.Add(player.Id, new ReturnSpawn(reconnect.Id, command, body));

        Submarine? ByVesselId(string id) => Submarine.Loaded.FirstOrDefault(hull => hull.Info.IsPlayer &&
            !hull.Removed && BoundVessel(state.Vessels.Values.Where(vessel => vessel.WorkerId == worker.Id).ToArray(), hull)?.Id == id);
    }

    private bool MustHoldForReturn(Campaign state, Client client) => AccountKey(client) is { } account &&
        (HoldingReturn(state, account) || state.Players.TryGetValue(account, out var player) && player.WorkerId != options.WorkerId);
}
