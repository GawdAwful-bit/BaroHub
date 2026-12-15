using Barotrauma;
using Barotrauma.Networking;
using Barotrauma.Plugins;
using BaroHub.Networking;

namespace BaroHub.LiveServer;

internal sealed class HandoffNetwork
{
    private readonly IGameNetwork network = PluginServiceProvider.GetService<IGameNetwork>();
    private readonly HashSet<Client> ready = [];
    private readonly Dictionary<Client, ushort> scenes = [];
    public Action<CrewDepartureRequest, Client>? DepartCrew { get; set; }
    public Action<ShipyardOpen, Client>? OpenShipyard { get; set; }
    public Action<SubSwapRequest, Client>? RequestSubSwap { get; set; }
    public Action<SubSwapDecision, Client>? DecideSubSwap { get; set; }
    public Action<Client>? SyncWrecks { get; set; }
    public Action<VoyageHullReady, Client>? ConfirmVoyageHull { get; set; }
    public Action<VoyageHullRetired, Client>? ConfirmVoyageRetirement { get; set; }
    public Action<NpcTrafficRequest, Client>? RequestNpcTraffic { get; set; }
    public Action<Client>? RequestGatewayRoute { get; set; }
    public Action<Client>? RequestGatewayConfiguration { get; set; }

    public HandoffNetwork()
    {
        network.RegisterNetworkHeaders<HandoffOpcode>();
        network.RegisterHandler<HandoffOpcode, HandoffReady>(HandoffOpcode.Ready, OnReady);
        network.RegisterHandler<HandoffOpcode, CrewDepartureRequest>(HandoffOpcode.DepartCrew, OnDepartCrew);
        network.RegisterHandler<HandoffOpcode, ShipyardOpen>(HandoffOpcode.OpenShipyard, (message, client) => OpenShipyard?.Invoke(message, client));
        network.RegisterHandler<HandoffOpcode, SubSwapRequest>(HandoffOpcode.RequestSubSwap, (message, client) => RequestSubSwap?.Invoke(message, client));
        network.RegisterHandler<HandoffOpcode, SubSwapDecision>(HandoffOpcode.DecideSubSwap, (message, client) => DecideSubSwap?.Invoke(message, client));
        network.RegisterHandler<HandoffOpcode, VoyageHullReady>(HandoffOpcode.VoyageHullReady,
            (message, client) => ConfirmVoyageHull?.Invoke(message, client));
        network.RegisterHandler<HandoffOpcode, VoyageHullRetired>(HandoffOpcode.VoyageHullRetired,
            (message, client) => ConfirmVoyageRetirement?.Invoke(message, client));
        network.RegisterHandler<HandoffOpcode, NpcTrafficRequest>(HandoffOpcode.NpcTrafficRequest,
            (message, client) => RequestNpcTraffic?.Invoke(message, client));
        network.RegisterHandler<HandoffOpcode, GatewayReady>(HandoffOpcode.GatewayReady, (message, client) =>
        {
            if (client.InGame) { return; }
            if (message.Version == GatewayReady.CurrentVersion) { RequestGatewayRoute?.Invoke(client); }
            if (message.Version == GatewayReady.DiscoveryVersion) { RequestGatewayConfiguration?.Invoke(client); }
        });
    }

    private void OnReady(HandoffReady message, Client client)
    {
        if (message.Version != HandoffReady.CurrentVersion || !client.InGame ||
            !client.AccountId.TryUnwrap(out var account) || account is UnauthenticatedAccountId) { return; }
        if ((GameMain.GameSession?.Campaign as MultiPlayerCampaign)?.RoundID == message.Round) { scenes[client] = message.Round; }
        foreach (var stale in scenes.Keys.Where(candidate => !GameMain.Server.ConnectedClients.Contains(candidate)).ToArray())
        {
            scenes.Remove(stale);
        }
        if (client.NeedsMidRoundSync) { return; }
        ready.RemoveWhere(candidate => !GameMain.Server.ConnectedClients.Contains(candidate));
        if (ready.Add(client)) { Console.WriteLine("BaroHub client ready for automatic handoff."); }
        SyncWrecks?.Invoke(client);
    }

    public bool IsReady(Client client) => ready.Contains(client);
    public bool IsSceneReady(Client client, ushort round) => scenes.TryGetValue(client, out ushort readyRound) && readyRound == round;

    public void DescribeGateway(Client client, GatewayConfiguration configuration) =>
        network.SendToClient(client, HandoffOpcode.GatewayConfiguration, configuration);

    private void OnDepartCrew(CrewDepartureRequest request, Client client)
    {
        if (IsReady(client) && client.InGame && !client.NeedsMidRoundSync) { DepartCrew?.Invoke(request, client); }
    }

    public void Offer(Client client, Guid transfer, WorkerReport destination) => network.SendToClient(client,
        HandoffOpcode.Offer, new HandoffOffer(transfer.ToString("D"), destination.Host, destination.Port));

    public void ReopenStation(Client client, Guid transfer, string host, int port) => network.SendToClient(client,
        HandoffOpcode.Offer, new HandoffOffer(transfer.ToString("D"), host, port, StationRestart: true));

    public void Attached(Client client, Guid transfer) => network.SendToClient(client,
        HandoffOpcode.Attached, new HandoffAttached(transfer.ToString("D")));

    public void ShowShipyardCatalog(Client client, ShipyardCatalog catalog) => network.SendToClient(client, HandoffOpcode.ShipyardCatalog, catalog);

    public void AskSubSwapOwner(Client client, SubSwapApproval approval) => network.SendToClient(client, HandoffOpcode.ApproveSubSwap, approval);

    public void ReportWreck(Client client, ushort roundId, ushort hullId) => network.SendToClient(client,
        HandoffOpcode.WreckedHull, new WreckedHull(roundId, hullId));

    public void SendPersonalResearch(Client client, PersonalResearchSnapshot snapshot) =>
        network.SendToClient(client, HandoffOpcode.PersonalResearch, snapshot);

    public void SendVoyageHull(Client client, VoyageHullPart part) => network.SendToClient(client, HandoffOpcode.VoyageHullPart, part);

    public void RetireVoyageHull(Client client, RetireVoyageHull notice) => network.SendToClient(client, HandoffOpcode.RetireVoyageHull, notice);

    public void SendNpcTrafficClock(Client client, NpcTrafficClock sample) =>
        network.SendToClient(client, HandoffOpcode.NpcTrafficClock, sample);

    public void SendNpcTrafficBatch(Client client, NpcTrafficBatch batch) =>
        network.SendToClient(client, HandoffOpcode.NpcTrafficBatch, batch);
}
