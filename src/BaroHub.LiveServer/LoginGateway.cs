using Barotrauma;
using Barotrauma.Networking;
using BaroHub.Networking;

namespace BaroHub.LiveServer;

internal sealed class LoginGateway : IDisposable
{
    private readonly Master master;
    private readonly string world;
    private readonly HandoffNetwork handoffs;
    private readonly Dictionary<Client, long> pending = [];
    private readonly HashSet<Client> offered = [];

    public LoginGateway(Master master, string world, HandoffNetwork handoffs, ServerOptions options)
    {
        this.master = master;
        this.world = world;
        this.handoffs = handoffs;
        handoffs.RequestGatewayRoute = RequestRoute;
        if (options.GatewayWorkerPorts is { } ports)
        {
            var configuration = new GatewayConfiguration(GatewayReady.DiscoveryVersion, options.AdvertiseHost, ports);
            handoffs.RequestGatewayConfiguration = client =>
            {
                if (AccountKey(client) is not null) { handoffs.DescribeGateway(client, configuration); }
            };
        }
    }

    private void RequestRoute(Client client)
    {
        if (!offered.Contains(client) && AccountKey(client) is not null)
        {
            pending.TryAdd(client, 0);
        }
    }

    public void Tick()
    {
        var clients = GameMain.Server.ConnectedClients;
        offered.RemoveWhere(client => !clients.Contains(client));
        long now = Environment.TickCount64;
        foreach (var (client, retryAt) in pending.ToArray())
        {
            if (!clients.Contains(client) || AccountKey(client) is not { } account)
            {
                pending.Remove(client);
                continue;
            }
            if (now < retryAt) { continue; }
            pending[client] = now + 2_000;
            GatewayDestination? route;
            try { route = master.RouteGatewayPlayer(account); }
            catch (InvalidOperationException) { continue; } // The previous round may still be saving or handing off.
            if (route is not { } destination) { continue; }
            string path = Path.Combine(world, "workers", $"{destination.WorkerId:N}.json");
            if (!File.Exists(path)) { continue; }
            var report = LocalWorkerLink.Read<WorkerReport>(path);
            if (report.WorkerId != destination.WorkerId || report.BootGeneration != destination.Generation ||
                report.WorldRevision != destination.WorldRevision || report.RoundId == 0) { continue; }
            handoffs.Offer(client, destination.Operation, report);
            pending.Remove(client);
            offered.Add(client);
        }
    }

    private static string? AccountKey(Client client) =>
        client.AccountId.TryUnwrap(out var account) && account is not UnauthenticatedAccountId ? account.StringRepresentation : null;

    public void Dispose()
    {
        handoffs.RequestGatewayRoute = null;
        handoffs.RequestGatewayConfiguration = null;
    }
}
