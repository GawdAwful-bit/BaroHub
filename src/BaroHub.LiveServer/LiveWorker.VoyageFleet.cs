using Barotrauma;
using Barotrauma.Networking;
using BaroHub.GameIntegration;
using Microsoft.Xna.Framework;

namespace BaroHub.LiveServer;

internal sealed partial class LiveWorker
{
    private readonly Dictionary<string, Submarine> restoredFleet = new(StringComparer.Ordinal);
    private readonly HashSet<string> fleetCharactersToRestore = new(StringComparer.Ordinal);
    private Level? fleetLevel;
    private Guid? fleetPublication;
    private long nextFleetSave;
    private bool fleetRestored;

    private void RestoreVoyageFleet()
    {
        if (recoveringFleet is not { Length: > 0 } fleet || fleetRestored || Level.Loaded is not { } level) { return; }
        UpdateVoyageScene();
        var primary = Submarine.MainSub ?? throw new InvalidOperationException("The recovered voyage has no primary submarine.");
        restoredFleet.Add(fleet[0].VesselId, primary);
        var savedPosition = new Vector2(fleet[0].X, fleet[0].Y);
        if (level.Type != LevelData.LevelType.Outpost && savedPosition != Vector2.Zero &&
            NativeVoyageEntry.IsClear(level, savedPosition, primary.Info.Dimensions * 0.5f))
        {
            foreach (var port in Barotrauma.Items.Components.DockingPort.List.Where(port => port.Item.Submarine == primary && port.Docked).ToArray())
            {
                port.Undock(applyEffects: false);
            }
            primary.SetPosition(savedPosition);
        }
        foreach (var saved in fleet.Skip(1))
        {
            string path = NativeRoundCheckpoint.Resolve(Path.Combine(world, "vessels"), saved.Archive, ".sub");
            if (new FileInfo(path).Length > NativeLiveHull.MaximumArchiveBytes) { throw new InvalidDataException("The saved voyage hull is too large."); }
            byte[] bytes = File.ReadAllBytes(path);
            using var info = NativeLiveHull.ReadArchive(bytes);
            info.FilePath = path;
            NativeVesselLoss.Stamp(info, saved.VesselId);
            var position = new Vector2(saved.X, saved.Y);
            var half = info.Dimensions * 0.5f + new Vector2(300f);
            if (!NativeVoyageEntry.IsClear(level, position, half))
            {
                bool start = Vector2.DistanceSquared(position, level.StartPosition) <= Vector2.DistanceSquared(position, level.EndPosition);
                position = NativeVoyageEntry.FindClearSpawn(level, info.Dimensions, start)
                    ?? NativeVoyageEntry.FindClearSpawn(level, info.Dimensions, !start)
                    ?? throw new InvalidOperationException("The recovered route has no clear place for another submarine.");
            }
            var (id, offset) = NativeLiveHull.Allocate(info, voyageEntityFloor);
            voyageEntityFloor = NativeLiveHull.EndOfRange(info, offset) + 1;
            var hull = NativeLiveHull.Load(info, id, offset, position, saved.Flipped);
            restoredFleet.Add(saved.VesselId, hull);
            var entry = voyageWorld?.Transfers.Values.FirstOrDefault(transfer => transfer.Destination == options.WorkerId &&
                transfer.VesselId == saved.VesselId && transfer.EntryRoute is not null && transfer.Status == TransferStatus.Committed);
            voyageHulls.Add(entry?.Id ?? Guid.NewGuid(), new LiveVoyageHull(hull, bytes, saved.Flipped, []));
        }
        fleetLevel = level;
        fleetRestored = true;
        Console.WriteLine($"Recovered {restoredFleet.Count} hulls on voyage {options.WorkerId} at generation {bootGeneration}.");
    }

    private bool NeedsRecoveredCharacter(Campaign state, Client client) => fleetLevel is not null && fleetLevel == Level.Loaded &&
        AccountKey(client) is { } id && fleetCharactersToRestore.Contains(id) && !IsReleasedOutbound(state, id) && !HoldingReturn(state, id) &&
        state.Players.TryGetValue(id, out var player) && player.WorkerId == options.WorkerId &&
        !string.IsNullOrWhiteSpace(player.Checkpoint);

    private Transfer? ReleasedLandingFor(Campaign state, string account) =>
        state.Transfers.Values.FirstOrDefault(transfer => transfer.Source == options.WorkerId &&
            transfer.LandingCity is not null && transfer.SourceReleased && transfer.Players.Contains(account) &&
            (transfer.Status == TransferStatus.Prepared && state.Players[account].WorkerId == options.WorkerId ||
                transfer.Status == TransferStatus.Committed && state.Players[account].WorkerId == transfer.Destination));

    private void UpdateVoyageFleet(Campaign state, Worker worker)
    {
        if (fleetPublication is Guid request && link.Receive(request) is { } reply)
        {
            fleetPublication = null;
            if (!reply.Accepted) { Console.Error.WriteLine($"Voyage checkpoint was not published: {reply.Error}"); }
        }
        if (worker.RouteId is null || worker.Status != WorkerStatus.Ready) { return; }
        fleetCharactersToRestore.RemoveWhere(id => state.Players.GetValueOrDefault(id)?.WorkerId != worker.Id);
        foreach (var client in GameMain.Server.ConnectedClients.Where(client => client.InGame && !client.NeedsMidRoundSync).ToArray())
        {
            if (HasVoyageScene(client) && NeedsRecoveredCharacter(state, client)) { AttachRecoveredCharacter(state, client); }
            if (handoffs?.IsReady(client) != true || AccountKey(client) is not { } account) { continue; }
            var landing = ReleasedLandingFor(state, account);
            if (landing is { SourceHullRetired: true } && !routed.Contains((landing.Id, account)) &&
                ReadWorkerReport(landing.Destination) is { } report && report.WorldRevision == state.WorldRevision &&
                state.Workers[landing.Destination].Status == WorkerStatus.Ready)
            {
                handoffs.Offer(client, landing.Id, report);
                routed.Add((landing.Id, account));
            }
        }
        if (options.HostStopFile is not null) { return; }
        var active = state.Vessels.Values.Where(vessel => vessel.WorkerId == worker.Id && vessel.Loss is null)
            .Select(vessel => vessel.Id).ToHashSet(StringComparer.Ordinal);
        if (fleetPublication is not null || departure is not null ||
            Environment.TickCount64 < nextFleetSave && (worker.VoyageFleet is null ||
                active.SetEquals(worker.VoyageFleet.Select(hull => hull.VesselId))) ||
            state.Transfers.Values.Any(transfer => transfer.Status == TransferStatus.Prepared &&
                (transfer.Source == worker.Id || transfer.Destination == worker.Id)) ||
            active.Count == 0 || worker.VoyageFleet is null && active.Count < 2)
        {
            return;
        }
        nextFleetSave = Environment.TickCount64 + 30_000;
        try
        {
            var lives = new Dictionary<string, long>(StringComparer.Ordinal);
            var hulls = CaptureVoyageFleet(state, worker);
            var characters = CaptureVoyageCharacters(state, worker, lives);
            var command = new WorkerCommand(Guid.NewGuid(), WorkerAction.SaveVoyageFleet, worker.Id, BootGeneration: bootGeneration,
                CharacterCheckpoints: characters, CheckpointLives: lives, VoyageFleet: hulls);
            link.Send(command);
            fleetPublication = command.Id;
        }
        catch (Exception error) when (error is InvalidOperationException or IOException or System.Xml.XmlException)
        {
            Console.Error.WriteLine($"Could not capture the voyage fleet: {error.Message}");
        }
    }

    private void AttachRecoveredCharacter(Campaign state, Client client)
    {
        string id = AccountKey(client)!;
        var player = state.Players[id];
        var hull = restoredFleet.GetValueOrDefault(player.VesselId ?? string.Empty);
        hull ??= restoredFleet.FirstOrDefault(pair => state.Vessels.TryGetValue(pair.Key, out var vessel) &&
            state.MayPilotVessel(player, vessel) && !pair.Value.Removed).Value;
        if (hull is null || hull.Removed) { hull = Submarine.MainSub; }
        if (hull is null) { return; }
        var body = CreateArrivalBody(state, id, TransferKind.Departure, hull);
        client.SpectateOnly = false;
        Attach(client, body);
        fleetCharactersToRestore.Remove(id);
        foreach (var transfer in state.Transfers.Values.Where(transfer => transfer.Destination == options.WorkerId &&
            transfer.Status == TransferStatus.Committed && transfer.Players.Contains(id)))
        {
            attached.Add((transfer.Id, id));
        }
    }

    private VoyageHullCheckpoint[] CaptureVoyageFleet(Campaign state, Worker worker, string? dockedVessel = null,
        string? dockedArchive = null, List<string>? deferredFlush = null)
    {
        var vessels = state.Vessels.Values.Where(vessel => vessel.WorkerId == worker.Id && vessel.Loss is null).ToArray();
        string directory = Directory.CreateDirectory(Path.Combine(world, "vessels")).FullName;
        var hulls = new List<VoyageHullCheckpoint>(vessels.Length);
        foreach (var hull in Submarine.Loaded.Where(hull => hull.Info.IsPlayer && !hull.IsRespawnShuttle)
            .OrderByDescending(hull => hull == Submarine.MainSub))
        {
            if (BoundVessel(vessels, hull) is not { } vessel) { continue; }
            string archive = vessel.Id == dockedVessel ? dockedArchive! : $"{Guid.NewGuid():N}.sub";
            string path = Path.Combine(directory, archive);
            NativeRoundCheckpoint.SaveVoyageHull(hull, path, deferredFlush);
            if (new FileInfo(path).Length > NativeLiveHull.MaximumArchiveBytes)
            {
                throw new InvalidOperationException("The voyage submarine archive is too large to restore live.");
            }
            using var validated = NativeLiveHull.ReadArchive(File.ReadAllBytes(path));
            hulls.Add(new VoyageHullCheckpoint(vessel.Id, archive, vessel.Revision, hull.WorldPosition.X,
                hull.WorldPosition.Y, hull.FlippedX));
        }
        if (hulls.Count != vessels.Length || hulls.Count == 0 && worker.RouteId is not null)
        {
            throw new InvalidOperationException("The worker must load every active submarine before saving its fleet.");
        }
        return hulls.ToArray();
    }

    private static Dictionary<string, string> CaptureVoyageCharacters(Campaign state, Worker worker,
        Dictionary<string, long> lives, Dictionary<string, string>? exclude = null)
    {
        var characters = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var client in GameMain.Server.ConnectedClients)
        {
            if (!client.InGame || client.NeedsMidRoundSync || client.Character is not { IsDead: false } ||
                AccountKey(client) is not { } account || exclude?.ContainsKey(account) == true ||
                !state.Players.TryGetValue(account, out var player) || player.WorkerId != worker.Id) { continue; }
            characters.Add(account, NativeCharacterTransfer.Capture(client));
            lives[account] = player.CharacterLife;
        }
        return characters;
    }
}
