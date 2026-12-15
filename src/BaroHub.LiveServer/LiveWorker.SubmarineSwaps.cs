using Barotrauma;
using Barotrauma.Networking;
using BaroHub.GameIntegration;
using BaroHub.Networking;

namespace BaroHub.LiveServer;

internal sealed partial class LiveWorker
{
    private sealed record SwapPreparation(Guid SwapId, string StationFile, string? OutgoingFile,
        Dictionary<string, string> Characters, Dictionary<string, SourceBody> Frozen, long Deadline, Guid? Commit = null);

    private readonly Dictionary<Guid, Client?> swapReplies = [];
    private Guid? promptedSwap;
    private SwapPreparation? submarineSwap;

    private void OpenShipyard(ShipyardOpen request, Client client)
    {
        if (!TryUseShipyard(client, request.Station, out var state, out var player, out var station)) { return; }
        var approval = state.SubmarineSwaps.Values.FirstOrDefault(swap => swap.WorkerId == station.Id &&
            swap.BootGeneration == bootGeneration && swap.OwnerId == player.Id && swap.Status == SubmarineSwapStatus.AwaitingApproval);
        if (approval is not null && FindClient(approval.RequestedBy) is { } requester)
        {
            handoffs?.AskSubSwapOwner(client, new SubSwapApproval(approval.Id.ToString("D"), requester.Name,
                ParkedName(state.Vessels[approval.IncomingId])));
        }
        var ships = state.Vessels.Values.Where(vessel => state.CanUseSharedVessel(player.Id, vessel))
            .OrderBy(vessel => vessel.Id, StringComparer.Ordinal).ToArray();
        var docked = ships.FirstOrDefault(vessel => vessel.WorkerId == station.Id && vessel.Berth == station.CityId);
        var batches = ships.Chunk(ShipyardCatalog.BatchSize).DefaultIfEmpty([]).ToArray();
        for (int i = 0; i < batches.Length; i++)
        {
            var batch = batches[i];
            handoffs?.ShowShipyardCatalog(client, new ShipyardCatalog(request.Station, docked?.Id ?? "",
                First: i == 0, Last: i == batches.Length - 1, batch.Select(ship => ship.Id).ToArray(),
                batch.Select(ship => ship.Id == docked?.Id && Submarine.MainSub?.Info is { } activeHull
                    ? (string?)activeHull.SubmarineElement.Attribute("barohubdisplayname") ?? activeHull.DisplayName.Value
                    : ParkedName(ship)).ToArray(),
                batch.Select(ship => ship.Berth is { } berth && (ship.WorkerId is null || berth != station.CityId)
                    ? Index(berth) : -1).ToArray()));
        }
    }

    private static bool AllowStockSubmarineVote(GameServer __instance)
    {
        if (Level.IsLoadedOutpost && Voting.ActiveVote is { VoteType: VoteType.SwitchSub or VoteType.PurchaseAndSwitchSub } vote)
        {
            __instance.SendDirectChatMessage("Use the station's Switch Submarine terminal to request a personal or posse submarine.", vote.VoteStarter);
            return false;
        }
        return true;
    }

    private void RequestSubSwap(SubSwapRequest request, Client client)
    {
        if (!TryUseShipyard(client, request.Station, out var state, out var player, out var worker))
        {
            GameMain.Server.SendDirectChatMessage("Join the station round before selecting a submarine.", client);
            return;
        }
        if (!state.Vessels.TryGetValue(request.VesselId, out var incoming) || !state.CanUseSharedVessel(player.Id, incoming) ||
            incoming.WorkerId is not null || incoming.Berth != worker.CityId)
        {
            GameMain.Server.SendDirectChatMessage("That submarine is unavailable at this station.", client);
            return;
        }
        if (BusyForSwap(state, worker) || swapReplies.Count != 0 ||
            state.SubmarineSwaps.Values.Any(swap => swap.WorkerId == worker.Id && swap.BootGeneration == bootGeneration &&
                swap.Status is SubmarineSwapStatus.AwaitingApproval or SubmarineSwapStatus.Approved))
        {
            GameMain.Server.SendDirectChatMessage("The station is handling another move or submarine request.", client);
            return;
        }
        if (!TryGetSwapBerth(state, worker, out _, out var outgoing))
        {
            GameMain.Server.SendDirectChatMessage("The station needs an empty berth or a docked submarine with a registered owner.", client);
            return;
        }
        if (outgoing is not null && (state.SubmarineSwapApprover(outgoing, worker.Id, player.Id) is not { } approver ||
            FindClient(approver) is not { } owner || handoffs?.IsReady(owner) != true))
        {
            GameMain.Server.SendDirectChatMessage("The docked submarine needs its owner or a posse member at the station to respond.", client);
            return;
        }
        var command = new WorkerCommand(Guid.NewGuid(), WorkerAction.RequestSubmarineSwap, worker.Id,
            TransferId: Guid.NewGuid(), VesselId: incoming.Id, Player: player.Id, BootGeneration: bootGeneration,
            OutgoingVesselId: outgoing?.Id);
        link.Send(command);
        swapReplies.Add(command.Id, client);
    }

    private void DecideSubSwap(SubSwapDecision decision, Client client)
    {
        if (!Guid.TryParseExact(decision.Operation, "D", out var id) || AccountKey(client) is not { } owner || FindClient(owner) != client) { return; }
        var state = LocalWorkerLink.ReadWorld(statePath);
        if (!state.SubmarineSwaps.TryGetValue(id, out var swap) || swap.Status != SubmarineSwapStatus.AwaitingApproval ||
            swap.OwnerId != owner || swap.WorkerId != options.WorkerId || swap.BootGeneration != bootGeneration) { return; }
        var command = new WorkerCommand(Guid.NewGuid(), WorkerAction.RespondSubmarineSwap, options.WorkerId,
            TransferId: id, Player: owner, BootGeneration: bootGeneration, ApproveSwap: decision.Approved);
        link.Send(command);
        swapReplies.Add(command.Id, client);
    }

    private bool TickSubSwaps(Campaign state, Worker worker)
    {
        foreach (var (id, client) in swapReplies.ToArray())
        {
            if (link.Receive(id) is not { } reply) { continue; }
            swapReplies.Remove(id);
            if (!reply.Accepted && client is not null && GameMain.Server.ConnectedClients.Contains(client) && reply.Error is { } error)
            {
                GameMain.Server.SendDirectChatMessage(error, client);
            }
        }
        if (submarineSwap is { } preparation) { return CommitStationSwap(state, worker, preparation); }
        if (worker.CityId is null) { return false; }
        if (promptedSwap is Guid prompted && state.SubmarineSwaps.TryGetValue(prompted, out var decided) &&
            decided.Status is SubmarineSwapStatus.Denied or SubmarineSwapStatus.Cancelled)
        {
            if (FindClient(decided.RequestedBy) is { } requester)
            {
                GameMain.Server.SendDirectChatMessage(decided.Status == SubmarineSwapStatus.Denied
                    ? "The docked submarine's owner declined the swap." : "The submarine request was cancelled.", requester);
            }
            promptedSwap = null;
        }
        var swap = state.SubmarineSwaps.Values.FirstOrDefault(swap => swap.WorkerId == worker.Id &&
            swap.BootGeneration == bootGeneration && swap.Status is SubmarineSwapStatus.AwaitingApproval or SubmarineSwapStatus.Approved);
        if (swap is null) { return false; }
        if (FindClient(swap.RequestedBy) is not { Character.IsDead: false } requesterClient ||
            FindClient(swap.OwnerId) is not { Character.IsDead: false } owner || BusyForSwap(state, worker))
        {
            CancelSubSwap(swap.Id);
            return false;
        }
        if (swap.Status == SubmarineSwapStatus.AwaitingApproval)
        {
            if (promptedSwap != swap.Id)
            {
                handoffs?.AskSubSwapOwner(owner, new SubSwapApproval(swap.Id.ToString("D"), requesterClient.Name,
                    ParkedName(state.Vessels[swap.IncomingId])));
                GameMain.Server.SendDirectChatMessage("The docked submarine's owner has your request.", requesterClient);
                promptedSwap = swap.Id;
            }
            return false;
        }

        if (!TryGetSwapBerth(state, worker, out var hull, out var outgoing) || outgoing?.Id != swap.OutgoingId)
        {
            CancelSubSwap(swap.Id);
            return false;
        }
        if (StationHullSwitcher.IsOccupied(hull))
        {
            if (promptedSwap == swap.Id)
            {
                foreach (var client in new[] { requesterClient, owner }.Distinct())
                {
                    GameMain.Server.SendDirectChatMessage("Swap approved. Clear the docked submarine so it can be parked.", client);
                }
                promptedSwap = null;
            }
            return false;
        }
        return PrepareStationSwap(state, worker, swap, hull);
    }

    private bool PrepareStationSwap(Campaign state, Worker worker, SubmarineSwap swap, Submarine hull)
    {
        string stationFile = $"{swap.Id:N}.save";
        string? outgoingFile = swap.OutgoingId is null ? null : $"{swap.Id:N}.sub";
        try
        {
            var roster = GameMain.Server.ConnectedClients.Where(client => client is { InGame: true, NeedsMidRoundSync: false,
                    Character.IsDead: false } && AccountKey(client) is { } id && state.Players.TryGetValue(id, out var player) &&
                player.WorkerId == worker.Id).ToArray();
            var characters = roster.ToDictionary(client => AccountKey(client)!, NativeCharacterTransfer.Capture, StringComparer.Ordinal);
            var frozen = roster.ToDictionary(client => AccountKey(client)!, client => new SourceBody(client.Character!, client.Character!.WorldPosition),
                StringComparer.Ordinal);
            var station = Level.Loaded!.StartOutpost!;
            NativeStationCapture.SyncResources(campaign.Map.CurrentLocation, station);
            if (outgoingFile is not null) { NativeRoundCheckpoint.SaveVoyageHull(hull, Path.Combine(world, "vessels", outgoingFile)); }
            Directory.CreateDirectory(Path.Combine(world, "stations"));
            NativeRoundCheckpoint.SaveStationWithHull(session, Path.Combine(world, "stations", stationFile),
                NativeRoundCheckpoint.Resolve(Path.Combine(world, "vessels"), state.Vessels[swap.IncomingId].Checkpoint, ".sub"));
            Freeze(roster);
            submarineSwap = new SwapPreparation(swap.Id, stationFile, outgoingFile, characters, frozen,
                Environment.TickCount64 + 90_000);
            return true;
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Could not prepare the station swap: {error.Message}");
            CancelSubSwap(swap.Id);
            return false;
        }
    }

    private bool CommitStationSwap(Campaign state, Worker worker, SwapPreparation pending)
    {
        if (pending.Commit is Guid command)
        {
            if (link.Receive(command) is not { } reply) { return true; }
            if (!reply.Accepted)
            {
                Console.Error.WriteLine($"Could not commit the station swap: {reply.Error}");
                CancelSubSwap(pending.SwapId);
                Resume(pending.Frozen);
                submarineSwap = null;
                return false;
            }
            return BeginApprovedNativeSwitch(pending);
        }
        if (Environment.TickCount64 >= pending.Deadline || !TryGetSwapBerth(state, worker, out var hull, out _) ||
            StationHullSwitcher.IsOccupied(hull))
        {
            CancelSubSwap(pending.SwapId);
            Resume(pending.Frozen);
            submarineSwap = null;
            return false;
        }
        if (!WriteStationProgress(state, worker, force: true,
            savedRound: Path.Combine(world, "stations", pending.StationFile))) { return true; }
        Guid commit = Guid.NewGuid();
        link.Send(new WorkerCommand(commit, WorkerAction.ApplySubmarineSwap, worker.Id, TransferId: pending.SwapId,
            VesselCheckpoint: pending.OutgoingFile, StationCheckpoint: pending.StationFile,
            StationCharacters: pending.Characters, BootGeneration: bootGeneration, CheckpointLives: CheckpointLives(pending.Frozen)));
        submarineSwap = pending with { Commit = commit };
        return true;
    }

    private bool BeginApprovedNativeSwitch(SwapPreparation pending)
    {
        // The durable station checkpoint is also available if everybody disconnects
        // before the stock multiplayer transition can save its participants.
        if (!GameMain.Server.ConnectedClients.Any(client => client is { InGame: true, Character.IsDead: false }))
        {
            GameMain.ShouldRun = false;
            return true;
        }
        var state = LocalWorkerLink.ReadWorld(statePath);
        var swap = state.SubmarineSwaps[pending.SwapId];
        string path = NativeRoundCheckpoint.Resolve(Path.Combine(world, "vessels"), state.Vessels[swap.IncomingId].Checkpoint, ".sub");
        var incoming = NativeRoundCheckpoint.ReadPlayerHull(path);
        NativeVesselLoss.Stamp(incoming, swap.IncomingId);
        foreach (var original in pending.Frozen.Values) { original.Body.Enabled = true; }
        session.SwitchSubmarine(incoming, transferItems: false);
        submarineSwap = null;
        campaign.SaveAndReloadLevel();
        if (nativeRoundMove is not { } move)
        {
            throw new InvalidOperationException("The approved switch could not start the native station reload.");
        }
        nativeRoundMove = move with { SwappedHull = incoming.Name };
        Console.WriteLine($"Started the native station reload for submarine swap {swap.Id} with item transfer disabled.");
        return true;
    }

    private bool BusyForSwap(Campaign state, Worker worker) => roundMoveRequest is not null || nativeRoundMove is not null ||
        crewDeparture is not null || state.Transfers.Values.Any(transfer => transfer.Status == TransferStatus.Prepared &&
            (transfer.Source == worker.Id || transfer.Destination == worker.Id));

    private void CancelSubSwap(Guid id)
    {
        Guid command = Guid.NewGuid();
        link.Send(new WorkerCommand(command, WorkerAction.CancelSubmarineSwap, options.WorkerId,
            TransferId: id, BootGeneration: bootGeneration));
        var state = LocalWorkerLink.ReadWorld(statePath);
        swapReplies.Add(command, state.SubmarineSwaps.TryGetValue(id, out var swap) ? FindClient(swap.RequestedBy) : null);
    }

    private bool TryUseShipyard(Client client, int stationIndex, out Campaign state, out Player player, out Worker worker)
    {
        state = null!;
        player = null!;
        worker = null!;
        if (AccountKey(client) is not { } id || FindClient(id) != client ||
            client.Character is not { IsDead: false, IsIncapacitated: false } ||
            Level.Loaded is not { Type: LevelData.LevelType.Outpost, StartOutpost: not null } ||
            campaign.Map.CurrentLocationIndex != stationIndex)
        {
            return false;
        }
        state = LocalWorkerLink.ReadWorld(statePath);
        worker = state.Workers[options.WorkerId];
        return worker.CityId == stationCity && worker.Status == WorkerStatus.Ready &&
            state.Players.TryGetValue(id, out player!) && player is { IsLoaded: true } && player.WorkerId == worker.Id;
    }

    private static bool TryGetSwapBerth(Campaign state, Worker worker, out Submarine hull, out Vessel? outgoing)
    {
        hull = Submarine.MainSub!;
        var live = state.Vessels.Values.Where(vessel => vessel.WorkerId == worker.Id).Take(2).ToArray();
        outgoing = live.FirstOrDefault();
        if (hull is null || live.Length > 1 || Level.Loaded?.StartOutpost is not { } station) { return false; }
        return outgoing is null ? hull.Info.Name == NativeRoundCheckpoint.EmptyBerthName || hull.Info.IsWreck :
            outgoing.Berth == worker.CityId && hull.Info.IsPlayer && hull.DockedTo.Contains(station) && hull.DockedTo.All(sub => sub == station);
    }

    private string ParkedName(Vessel vessel)
    {
        try
        {
            using var hull = NativeRoundCheckpoint.ReadPlayerHull(NativeRoundCheckpoint.Resolve(
                Path.Combine(world, "vessels"), vessel.Checkpoint, ".sub"));
            return (string?)hull.SubmarineElement.Attribute("barohubdisplayname") ?? $"Parked submarine ({vessel.Checkpoint[..8]})";
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            return "Parked submarine";
        }
    }
}
