using System.Net;
using System.Reflection;
using Barotrauma;
using Barotrauma.Networking;
using BaroHub.Networking;

namespace BaroHub.Client;

public sealed partial class ClientPlugin
{
    private PropertyInfo serverContentPackages = null!;
    private GameClient? discoveryLobby;
    private TimeSpan discoveryDeadline;
    private GameClient? enteredPasswordClient;
    private IPEndPoint? enteredPasswordEndpoint;
    private string? enteredPassword;
    private IPEndPoint? queuedWorker;
    private GameClient? managedWorkerClient;
    private bool discoveredGateway;

    private void ApplyLegacyProfile()
    {
        if (legacyProfile is not { } options)
        {
            source = null;
            handoff = null;
            password = string.Empty;
            loginGateway = false;
            crewDepartures = false;
            return;
        }

        var address = IPAddress.Parse(options.Host);
        var entry = new IPEndPoint(address, options.SourcePort);
        var ports = (options.WorkerPorts ?? [options.SourcePort, options.DestinationPort]).Distinct().ToArray();
        if (!ports.Contains(entry.Port) || ports.Any(port => port is < 1 or > 65535) || ports.Length < 2 ||
            string.IsNullOrEmpty(options.Password))
        {
            throw new InvalidDataException("BaroHub client settings need two distinct ports and a playtest password.");
        }
        var endpoints = ports.Select(port => new IPEndPoint(address, port)).ToList();
        if (options.AlternateHost is { } alternateHost)
        {
            var alternate = IPAddress.Parse(alternateHost);
            endpoints.AddRange(ports.Select(port => new IPEndPoint(alternate, port)));
        }

        source = entry;
        handoff = new ClientHandoff(endpoints, IPAddress.Parse(options.AdvertisedHost ?? options.Host));
        password = options.Password;
        loginGateway = options.LoginGateway;
        crewDepartures = options.CrewDepartures;
    }

    private void OnNewPeer(GameClient client, object peer)
    {
        previousPeer = peer;
        gatewayLobby = null;
        discoveryLobby = null;
        var endpoint = EndpointOfPeer(peer);
        if (!ReferenceEquals(client, enteredPasswordClient) || !Equals(endpoint, enteredPasswordEndpoint))
        {
            ForgetEnteredPassword();
        }
        if (passwordPeer is not null)
        {
            automaticPassword.SetValue(passwordPeer, string.Empty);
            passwordPeer = null;
        }

        bool managed = endpoint is not null && handoff is { IsPending: true } pending && endpoint.Equals(pending.Destination) &&
            (endpoint.Equals(queuedWorker) || ReferenceEquals(client, managedWorkerClient));
        queuedWorker = null;
        managedWorkerClient = managed ? client : null;
        if (discoveredGateway && !managed) { EndDiscoveredSession(); }
        if (endpoint is not null && (managed || !discoveredGateway && IsHubEndpoint(endpoint)) && password.Length > 0)
        {
            passwordPeer = peer;
            automaticPassword.SetValue(peer, password);
        }
    }

    private void ObservePassword(object peer, string attempt)
    {
        if (ReferenceEquals(peer, passwordPeer))
        {
            automaticPassword.SetValue(peer, string.Empty);
            passwordPeer = null;
            return;
        }

        if (!discoveredGateway && GameMain.Client is { } client && ReferenceEquals(peer, clientPeer.GetValue(client)) &&
            EndpointOfPeer(peer) is { } endpoint)
        {
            enteredPasswordClient = client;
            enteredPasswordEndpoint = endpoint;
            enteredPassword = attempt;
        }
    }

    private void ForgetEnteredPassword()
    {
        enteredPasswordClient = null;
        enteredPasswordEndpoint = null;
        enteredPassword = null;
    }

    private void ObserveLobby(GameClient client)
    {
        if (discoveredGateway || ReferenceEquals(gatewayLobby, client) || ReferenceEquals(discoveryLobby, client)) { return; }
        if (!client.GameStarted && Endpoint(client) is { } entry)
        {
            if (loginGateway && IsEntryEndpoint(entry))
            {
                ForgetEnteredPassword();
                handoff?.BeginGatewayLogin();
                gatewayLobby = client;
                nextReady = TimeSpan.Zero;
                return;
            }

            if (clientPeer.GetValue(client) is { } peer &&
                serverContentPackages.GetValue(peer) is IEnumerable<ServerContentPackage> packages &&
                packages.Any(package => string.Equals(package.Name, "BaroHub", StringComparison.OrdinalIgnoreCase)))
            {
                discoveryLobby = client;
                discoveryDeadline = clock.Elapsed + TimeSpan.FromSeconds(30);
                nextReady = TimeSpan.Zero;
                return;
            }
        }

        ForgetEnteredPassword();
    }

    private void UpdateGatewayDiscovery(TimeSpan now)
    {
        if (GameMain.Client is not { } client)
        {
            ForgetEnteredPassword();
            discoveryLobby = null;
            if (discoveredGateway && handoff?.IsPending != true) { EndDiscoveredSession(); }
            return;
        }

        // The first lobby update can arrive while Barotrauma is still enabling its packages.
        if (Screen.Selected == GameMain.NetLobbyScreen && client.MyClient is not null) { ObserveLobby(client); }
        if (!ReferenceEquals(discoveryLobby, client)) { return; }
        if (client.GameStarted || now >= discoveryDeadline)
        {
            ForgetEnteredPassword();
            return;
        }

        if (now >= nextReady)
        {
            network.Send(HandoffOpcode.GatewayReady, new GatewayReady(GatewayReady.DiscoveryVersion));
            nextReady = now + TimeSpan.FromSeconds(2);
        }
    }

    private void OnGatewayConfiguration(GatewayConfiguration configuration)
    {
        if (configuration.Version != GatewayReady.DiscoveryVersion || clock.Elapsed >= discoveryDeadline ||
            GameMain.Client is not { GameStarted: false } client || !ReferenceEquals(discoveryLobby, client) ||
            Endpoint(client) is not { } entry ||
            ClientHandoff.FromGateway(entry, configuration.AdvertisedHost, configuration.WorkerPorts) is not { } discovered)
        {
            return;
        }

        password = ReferenceEquals(client, enteredPasswordClient) && entry.Equals(enteredPasswordEndpoint) ?
            enteredPassword ?? string.Empty : string.Empty;
        ForgetEnteredPassword();
        source = entry;
        handoff = discovered;
        discoveredGateway = true;
        crewDepartures = true;
        discoveryLobby = null;
        gatewayLobby = client;
        nextReady = TimeSpan.Zero;
        Console.WriteLine("BaroHub received the lobby's worker endpoints.");
    }

    private void EndDiscoveredSession()
    {
        discoveredGateway = false;
        gatewayLobby = null;
        queuedWorker = null;
        managedWorkerClient = null;
        roundToJoin = null;
        roundNotice?.Close();
        roundNotice = null;
        trafficScene = null;
        ApplyLegacyProfile();
    }

    private static void PreferEnabledBaroHubPackage(ServerContentPackage __instance, ref RegularPackage? __result)
    {
        // Preserve the running plugin when the native resolver finds an equivalent local copy first.
        if (__result is null || __instance.Name != "BaroHub" || __result.Name != __instance.Name ||
            __result.ModVersion != __instance.Version || !__result.Hash.Equals(__instance.Hash)) { return; }

        var enabled = ContentPackageManager.EnabledPackages.Regular.FirstOrDefault(package =>
            package.Name == __instance.Name && package.ModVersion == __instance.Version && package.Hash.Equals(__instance.Hash));
        if (enabled is not null) { __result = enabled; }
    }
}
