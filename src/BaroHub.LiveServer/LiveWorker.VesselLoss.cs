using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Networking;
using BaroHub.GameIntegration;
using HarmonyLib;

namespace BaroHub.LiveServer;

internal sealed partial class LiveWorker
{
    private static LiveWorker? vesselLossWorker;
    private static readonly TimeSpan SinkConfirmation = TimeSpan.FromSeconds(10);
    private readonly Dictionary<Submarine, long> floodedSince = [];
    private readonly HashSet<Submarine> salvageWrecks = [];
    private readonly Dictionary<Guid, string> pendingVesselLosses = [];

    private void InstallVesselLoss()
    {
        vesselLossWorker = this;
        patches.Patch(AccessTools.Method(typeof(Submarine), nameof(Submarine.SaveToXElement)),
            postfix: new HarmonyMethod(typeof(LiveWorker), nameof(SaveVesselIdentity)));
        patches.Patch(AccessTools.Method(typeof(SaveUtil), nameof(SaveUtil.SaveGame)),
            prefix: new HarmonyMethod(typeof(LiveWorker), nameof(ExcludeWrecksFromSave)));
        if (handoffs is not null) { handoffs.SyncWrecks = SyncWrecks; }
    }

    private static void SaveVesselIdentity(Submarine __instance, XElement element) => NativeVesselLoss.CarryIdentity(__instance, element);

    private static void ExcludeWrecksFromSave()
    {
        if (vesselLossWorker is not { } host || GameMain.GameSession != host.session) { return; }
        var state = LocalWorkerLink.ReadWorld(host.statePath);
        if (host.campaign.PendingSubmarineSwitch is { } pending && NativeVesselLoss.IsSunk(state, host.options.WorkerId, pending))
        {
            host.campaign.PendingSubmarineSwitch = null;
            host.campaign.TransferItemsOnSubSwitch = false;
        }
        if (host.session.IsRunning && NativeVesselLoss.IsSunk(state, host.options.WorkerId, host.session.SubmarineInfo))
        {
            var active = state.Vessels.Values.Where(vessel => vessel.WorkerId == host.options.WorkerId).ToArray();
            var survivor = Submarine.Loaded.FirstOrDefault(hull => hull.Info.IsPlayer && BoundVessel(active, hull) is not null);
            if (survivor is not null)
            {
                host.session.SubmarineInfo = new SubmarineInfo(survivor);
                host.session.OwnedSubmarines.RemoveAll(info => NativeVesselLoss.Identify(info) == NativeVesselLoss.Identify(survivor.Info));
                host.session.OwnedSubmarines.Add(host.session.SubmarineInfo);
            }
        }
        NativeVesselLoss.RemoveSunkHulls(host.session, state, host.options.WorkerId, Path.Combine(host.world, "vessels"));
    }

    private static void StampBootstrapVessel(Campaign state, Worker worker, SubmarineInfo info, string archive)
    {
        var vesselId = state.Transfers.Values.FirstOrDefault(transfer => transfer.Destination == worker.Id &&
            transfer.VesselCheckpoint == archive && transfer.Status != TransferStatus.Cancelled)?.VesselId;
        vesselId ??= state.Vessels.Values.FirstOrDefault(vessel => vessel.WorkerId == worker.Id && vessel.Checkpoint == archive)?.Id;
        if (vesselId is not null) { NativeVesselLoss.Stamp(info, vesselId); }
    }

    private bool TickVesselLoss(Campaign state)
    {
        foreach (var (request, vesselId) in pendingVesselLosses.ToArray())
        {
            if (link.Receive(request) is not { } reply) { continue; }
            pendingVesselLosses.Remove(request);
            if (!reply.Accepted && state.Vessels.GetValueOrDefault(vesselId)?.Loss is null)
            {
                throw new InvalidOperationException($"The hub could not retire sunk vessel {vesselId}: {reply.Error}");
            }
        }
        if (pendingVesselLosses.Count > 0) { return true; }
        if (nativeRoundMove is not null || state.Workers[options.WorkerId].Status != WorkerStatus.Ready ||
            !GameMain.Server.GameStarted || Level.Loaded is not { } level) { return false; }
        salvageWrecks.RemoveWhere(hull => hull.Removed);
        foreach (var hull in floodedSince.Keys.Where(hull => hull.Removed).ToArray()) { floodedSince.Remove(hull); }
        var vessels = state.Vessels.Values.Where(vessel => vessel.WorkerId == options.WorkerId).ToArray();
        foreach (var hull in Submarine.Loaded)
        {
            if ((!hull.Info.IsPlayer && !hull.Info.IsWreck) || hull.IsRespawnShuttle || salvageWrecks.Contains(hull) ||
                departure is { Split.Hull: var docking, ReleaseCommand: not null } && docking == hull) { continue; }
            var vessel = BoundVessel(vessels, hull);
            if (vessel is null) { continue; }
            long now = Environment.TickCount64;
            bool sunk = hull.Info.IsWreck || NativeVesselLoss.IsBelowSalvageDepth(hull);
            if (!sunk && NativeVesselLoss.IsFloodedAndSunk(hull, level))
            {
                if (floodedSince.TryAdd(hull, now) || now - floodedSince[hull] < SinkConfirmation.TotalMilliseconds) { continue; }
                sunk = true;
            }
            floodedSince.Remove(hull);
            if (!sunk) { continue; }

            Guid request = Guid.NewGuid();
            string? recovery = permadeath ? null : $"{request:N}.sub";
            if (recovery is not null)
            {
                string fleet = Directory.CreateDirectory(Path.Combine(world, "vessels")).FullName;
                NativeVesselLoss.SaveRecoveryHull(hull, Path.Combine(fleet, recovery));
            }
            var command = new WorkerCommand(request, WorkerAction.RecordVesselLoss, options.WorkerId, Location: hull.Info.Name,
                VesselId: vessel.Id, VesselCheckpoint: recovery, BootGeneration: bootGeneration, VesselRevision: vessel.Revision);
            link.Send(command);
            pendingVesselLosses.Add(command.Id, vessel.Id);
            NativeVesselLoss.LeaveWreck(hull);
            salvageWrecks.Add(hull);
            foreach (var client in GameMain.Server.ConnectedClients.Where(client => client.InGame && !client.NeedsMidRoundSync))
            {
                if (handoffs?.IsReady(client) == true) { handoffs.ReportWreck(client, campaign.RoundID, hull.ID); }
                GameMain.Server.SendDirectChatMessage($"{hull.Info.DisplayName} has sunk. Its remaining cargo is in the wreck.", client);
            }
        }
        return pendingVesselLosses.Count > 0;
    }

    private static Vessel? BoundVessel(Vessel[] vessels, Submarine hull)
    {
        if (NativeVesselLoss.Identify(hull.Info) is { } id) { return Array.Find(vessels, vessel => vessel.Id == id); }
        if (!hull.Info.IsPlayer) { return null; }
        var match = Array.Find(vessels, vessel => vessel.Checkpoint == $"{hull.Info.Name}.sub");
        if (match is null && vessels.Length == 1 && hull == Submarine.MainSub) { match = vessels[0]; }
        if (match is not null) { NativeVesselLoss.Stamp(hull.Info, match.Id); }
        return match;
    }

    private void SyncWrecks(Client client)
    {
        foreach (var hull in salvageWrecks.Where(hull => !hull.Removed))
        {
            handoffs?.ReportWreck(client, campaign.RoundID, hull.ID);
        }
    }
}
