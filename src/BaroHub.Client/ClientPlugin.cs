using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text.Json;
using Barotrauma;
using Barotrauma.Networking;
using Barotrauma.Plugins;
using BaroHub.Networking;
using HarmonyLib;

[assembly: AssemblyMetadata("GameVersion", "1.15.38.1")]

namespace BaroHub.Client;

public sealed partial class ClientPlugin : IBarotraumaPlugin
{
    private sealed record ClientOptions(string Host, int SourcePort, int DestinationPort, string Password,
        int[]? WorkerPorts, string? AdvertisedHost, bool CrewDepartures = false, bool ManualJoin = false,
        bool AutoJoinInitial = false, string? AlternateHost = null, bool LoginGateway = false);

    private static ClientPlugin? active;
    private IGameNetwork network = null!;
    private ClientHandoff? handoff;
    private IPEndPoint source = null!;
    private HashSet<IPEndPoint> workers = [];
    private string password = string.Empty;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private TimeSpan nextReady;
    private Harmony? harmony;
    private FieldInfo connectCommand = null!;
    private MethodInfo parseConnectCommand = null!;
    private PropertyInfo clientPeer = null!;
    private FieldInfo serverEndpoint = null!;
    private FieldInfo netEndpoint = null!;
    private FieldInfo automaticPassword = null!;
    private FieldInfo joinButton = null!;
    private object? previousPeer;
    private object? passwordPeer;
    private GameClient? roundToJoin;
    private GameClient? gatewayLobby;
    private GUIMessageBox? roundNotice;
    private bool initialConnectQueued;
    private bool initialJoinPending;
    private bool crewDepartures;
    private bool loginGateway;

    public void Init()
    {
        network = PluginServiceProvider.GetService<IGameNetwork>();
        network.RegisterNetworkHeaders<HandoffOpcode>();
        network.RegisterHandler<HandoffOpcode, HandoffOffer>(HandoffOpcode.Offer, OnOffer);
        network.RegisterHandler<HandoffOpcode, HandoffAttached>(HandoffOpcode.Attached, OnAttached);
        network.RegisterHandler<HandoffOpcode, ShipyardCatalog>(HandoffOpcode.ShipyardCatalog, OnShipyardCatalog);
        network.RegisterHandler<HandoffOpcode, SubSwapApproval>(HandoffOpcode.ApproveSubSwap, OnSubSwapApproval);
        network.RegisterHandler<HandoffOpcode, WreckedHull>(HandoffOpcode.WreckedHull, OnWreckedHull);
        network.RegisterHandler<HandoffOpcode, VoyageHullPart>(HandoffOpcode.VoyageHullPart, OnVoyageHullPart);
        network.RegisterHandler<HandoffOpcode, RetireVoyageHull>(HandoffOpcode.RetireVoyageHull, OnRetireVoyageHull);
        network.RegisterHandler<HandoffOpcode, NpcTrafficClock>(HandoffOpcode.NpcTrafficClock, OnNpcTrafficClock);
        network.RegisterHandler<HandoffOpcode, NpcTrafficBatch>(HandoffOpcode.NpcTrafficBatch, OnNpcTrafficBatch);
        network.RegisterHandler<HandoffOpcode, PersonalResearchSnapshot>(HandoffOpcode.PersonalResearch, OnPersonalResearch);

        var path = Environment.GetEnvironmentVariable("BAROHUB_CLIENT_OPTIONS") ??
            Path.Combine(AppContext.BaseDirectory, "LocalMods", "BaroHub", "barohub.client.json");
        if (!File.Exists(path)) { return; }
        var options = JsonSerializer.Deserialize<ClientOptions>(File.ReadAllBytes(path))
            ?? throw new InvalidDataException("BaroHub client settings are missing.");
        var address = IPAddress.Parse(options.Host);
        var advertisedAddress = IPAddress.Parse(options.AdvertisedHost ?? options.Host);
        source = new IPEndPoint(address, options.SourcePort);
        var ports = (options.WorkerPorts ?? [options.SourcePort, options.DestinationPort]).Distinct().ToArray();
        if (!ports.Contains(source.Port) || ports.Any(port => port is < 1 or > 65535) || ports.Length < 2 ||
            string.IsNullOrEmpty(options.Password))
        {
            throw new InvalidDataException("BaroHub client settings need two distinct ports and a playtest password.");
        }
        workers = ports.Select(port => new IPEndPoint(address, port)).ToHashSet();
        if (options.AlternateHost is { } alternateHost)
        {
            var alternate = IPAddress.Parse(alternateHost);
            workers.UnionWith(ports.Select(port => new IPEndPoint(alternate, port)));
        }
        password = options.Password;
        handoff = new ClientHandoff(workers, advertisedAddress);
        crewDepartures = options.CrewDepartures;
        initialConnectQueued = options.ManualJoin;
        initialJoinPending = options.AutoJoinInitial;
        loginGateway = options.LoginGateway;

        connectCommand = AccessTools.Field(typeof(GameMain), "ConnectCommand");
        Type commandType = connectCommand.FieldType.GenericTypeArguments.Single();
        parseConnectCommand = AccessTools.Method(commandType, "Parse", [typeof(IReadOnlyList<string>)]);
        clientPeer = AccessTools.Property(typeof(GameClient), "ClientPeer");
        serverEndpoint = AccessTools.Field(clientPeer.PropertyType, "ServerEndpoint");
        var lidgrenEndpoint = typeof(GameClient).Assembly.GetType("Barotrauma.Networking.LidgrenEndpoint", throwOnError: true)!;
        netEndpoint = AccessTools.Field(lidgrenEndpoint, "NetEndpoint");
        automaticPassword = AccessTools.Field(clientPeer.PropertyType, "AutomaticallyAttemptedPassword");
        joinButton = AccessTools.Field(typeof(NetLobbyScreen), "joinOnGoingRoundButton");
        var lidgrenPeer = typeof(GameClient).Assembly.GetType("Barotrauma.Networking.LidgrenClientPeer", throwOnError: true)!;
        var sendPassword = AccessTools.Method(lidgrenPeer, "SendPassword", [typeof(string)]);
        harmony = new Harmony("barohub.client.handoff");
        active = this;
        harmony.Patch(AccessTools.Method(typeof(GameClient), nameof(GameClient.Update)),
            prefix: new HarmonyMethod(typeof(ClientPlugin), nameof(BeforeClientUpdate)));
        harmony.Patch(sendPassword, postfix: new HarmonyMethod(typeof(ClientPlugin), nameof(AfterPasswordSent)));
        harmony.Patch(AccessTools.Method(typeof(GameClient), "ReadInitialUpdate", [typeof(IReadMessage)]),
            prefix: new HarmonyMethod(typeof(ClientPlugin), nameof(BeforeInitialLobby)),
            postfix: new HarmonyMethod(typeof(ClientPlugin), nameof(AfterInitialLobby)));
        harmony.Patch(AccessTools.Method(typeof(GameClient), "ReadStartGameFinalize", [typeof(IReadMessage)]),
            finalizer: new HarmonyMethod(typeof(ClientPlugin), nameof(LogRoundLoadError)));
        InstallNpcTrafficPatches(harmony);
        InstallNpcEncounterPlanPatches(harmony);
        if (crewDepartures)
        {
            InstallShipyardPatches(harmony);
            harmony.Patch(AccessTools.Method(typeof(GameClient), nameof(GameClient.RequestStartRound), [typeof(bool)]),
                prefix: new HarmonyMethod(typeof(ClientPlugin), nameof(BeforeRequestDeparture)));
            harmony.Patch(AccessTools.Method(typeof(CampaignMode), nameof(CampaignMode.AllowedToManageCampaign), [typeof(ClientPermissions)]),
                postfix: new HarmonyMethod(typeof(ClientPlugin), nameof(AllowLocalMapSelection)));
        }
        PluginServiceProvider.GetService<ISimpleHookService>().RegisterHook<PluginOnPreUpdateDelegate>(Update);
        Console.WriteLine("BaroHub automatic handoff client initialized.");
    }

    public void OnContentLoaded() => InstallResearchPatches();

    public void Dispose()
    {
        harmony?.UnpatchSelf();
        if (passwordPeer is not null) { automaticPassword.SetValue(passwordPeer, string.Empty); }
        if (active == this) { active = null; }
        shipyardNotice?.Close();
        handoff = null;
    }

    private void Update(float _)
    {
        if (handoff is null) { return; }
        UpdateNpcTrafficScene();
        if (shipyardScreen is not null && !shipyardLoaded && HasShipyardContext(GameMain.Client)) { RequestShipyardCatalog(); }
        var now = clock.Elapsed;
        if (!initialConnectQueued && GameMain.Instance.HasLoaded)
        {
            initialConnectQueued = true;
            if (GameMain.Client is null) { QueueConnection(source, "BaroHub voyage"); }
        }
        if (handoff.Expire(now, GameMain.Client is null))
        {
            Console.WriteLine($"BaroHub could not finish reconnecting. Direct Join {handoff.Destination} to recover your arrival.");
        }
        if (handoff.TryConnect(now, GameMain.Client is null))
        {
            QueueConnection(handoff.Destination!, handoff.DestinationName);
            Console.WriteLine($"BaroHub connecting to {handoff.Destination}.");
            return;
        }
        if ((handoff.IsPending || initialJoinPending) && roundToJoin is { } joining && ReferenceEquals(joining, GameMain.Client) &&
            Screen.Selected == GameMain.NetLobbyScreen && joinButton.GetValue(GameMain.NetLobbyScreen) is GUIButton { Enabled: true, Visible: true } button)
        {
            roundToJoin = null;
            initialJoinPending = false;
            roundNotice?.Close();
            roundNotice = null;
            joining.SendJoinOngoingRequest(button);
            Console.WriteLine("BaroHub requested entry to the ongoing station round.");
        }
        if (now < nextReady || GameMain.Client is not { GameStarted: true } client ||
            Endpoint(client) is not { } endpoint || !workers.Contains(endpoint))
        {
            if (now >= nextReady && gatewayLobby is { } lobby && ReferenceEquals(lobby, GameMain.Client) && !lobby.GameStarted)
            {
                network.Send(HandoffOpcode.GatewayReady, new GatewayReady(GatewayReady.CurrentVersion));
                nextReady = now + TimeSpan.FromSeconds(2);
            }
            return;
        }
        ushort round = (GameMain.GameSession?.Campaign as MultiPlayerCampaign)?.RoundID ?? 0;
        network.Send(HandoffOpcode.Ready, new HandoffReady(HandoffReady.CurrentVersion, round));
        RequestNpcTraffic(now);
        nextReady = now + TimeSpan.FromSeconds(2);
    }

    private void QueueConnection(IPEndPoint endpoint, string name)
    {
        string[] args = ["-connect", name, endpoint.ToString()];
        connectCommand.SetValue(GameMain.Instance, parseConnectCommand.Invoke(null, [args]));
    }

    private void OnOffer(HandoffOffer offer)
    {
        if (handoff is null || GameMain.Client is not { } client || Endpoint(client) is not { } from ||
            !client.GameStarted && (!ReferenceEquals(gatewayLobby, client) || !IsEntryEndpoint(from) || offer.StationRestart) ||
            !Guid.TryParseExact(offer.Transfer, "D", out var id) || !IPAddress.TryParse(offer.Host, out var address) ||
            offer.Port is < 1 or > 65535) { return; }
        handoff.Accept(id, from, new IPEndPoint(address, offer.Port), clock.Elapsed, offer.StationRestart);
    }

    private void OnAttached(HandoffAttached receipt)
    {
        if (handoff is not null && GameMain.Client is { } client && Endpoint(client) is { } from &&
            Guid.TryParseExact(receipt.Transfer, "D", out var id) && handoff.Complete(id, from))
        {
            Console.WriteLine("BaroHub automatic arrival confirmed by station.");
        }
    }

    private IPEndPoint? Endpoint(GameClient client) => EndpointOfPeer(clientPeer.GetValue(client));

    private bool IsEntryEndpoint(IPEndPoint endpoint) => endpoint.Port == source.Port && workers.Contains(endpoint);

    private void OnWreckedHull(WreckedHull wreck)
    {
        if (GameMain.Client is { GameStarted: true } client && Endpoint(client) is { } endpoint && workers.Contains(endpoint) &&
            GameMain.GameSession?.Campaign is MultiPlayerCampaign campaign && campaign.RoundID == wreck.Round &&
            Entity.FindEntityByID(wreck.EntityId) is Submarine { Info.IsWreck: false } hull)
        {
            hull.MakeWreck();
        }
    }

    private bool UsesCrewDeparture(GameClient? client) => crewDepartures && Level.IsLoadedOutpost &&
        client is { GameStarted: true } && Endpoint(client) is { } endpoint && workers.Contains(endpoint);

    private static void AllowLocalMapSelection(ClientPermissions permissions, ref bool __result)
    {
        if (permissions == ClientPermissions.ManageMap && active?.UsesCrewDeparture(GameMain.Client) == true) { __result = true; }
    }

    private static bool BeforeRequestDeparture(GameClient __instance, bool continueCampaign)
    {
        if (continueCampaign || active is not { } plugin || !plugin.UsesCrewDeparture(__instance) ||
            GameMain.GameSession?.Campaign is not MultiPlayerCampaign campaign) { return true; }
        var map = campaign.Map;
        var missionIds = map.CurrentLocation.SelectedMissions.Where(mission => mission.Locations[1] == map.SelectedLocation)
            .Select(mission => mission.Prefab.Identifier).ToArray();
        if (missionIds.Length <= 32)
        {
            plugin.network.Send(HandoffOpcode.DepartCrew, new CrewDepartureRequest(map.CurrentLocationIndex,
                map.SelectedLocationIndex, missionIds));
        }
        return false;
    }

    private IPEndPoint? EndpointOfPeer(object? peer)
    {
        if (peer is null || serverEndpoint.GetValue(peer) is not { } nativeEndpoint ||
            !netEndpoint.DeclaringType!.IsInstanceOfType(nativeEndpoint) || netEndpoint.GetValue(nativeEndpoint) is not IPEndPoint endpoint)
        {
            return null;
        }
        var address = endpoint.Address;
        return new IPEndPoint(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address, endpoint.Port);
    }

    private static void BeforeClientUpdate(GameClient __instance)
    {
        if (active is not { } plugin || plugin.clientPeer.GetValue(__instance) is not { } peer ||
            ReferenceEquals(peer, plugin.previousPeer)) { return; }
        plugin.previousPeer = peer;
        var endpoint = plugin.EndpointOfPeer(peer);
        if (endpoint is not null && plugin.workers.Contains(endpoint))
        {
            plugin.passwordPeer = peer;
            plugin.automaticPassword.SetValue(peer, plugin.password);
        }
    }

    private static void AfterPasswordSent(object __instance)
    {
        if (active is not { } plugin || !ReferenceEquals(__instance, plugin.passwordPeer)) { return; }
        plugin.automaticPassword.SetValue(__instance, string.Empty);
        plugin.passwordPeer = null;
    }

    private static void BeforeInitialLobby(GameClient __instance, ref GUIComponent[]? __state)
    {
        if (active is { } plugin && plugin.Endpoint(__instance) is { } endpoint &&
            (plugin.handoff is { IsPending: true } pending && pending.Destination!.Equals(endpoint) ||
             plugin.initialJoinPending && plugin.IsEntryEndpoint(endpoint)))
        {
            __state = [.. GUIMessageBox.MessageBoxes];
        }
    }

    private static Exception? LogRoundLoadError(Exception? __exception)
    {
        if (__exception is not null && active is { } plugin && GameMain.Client is { } client &&
            plugin.Endpoint(client) is { } endpoint && plugin.workers.Contains(endpoint))
        {
            Console.Error.WriteLine($"BaroHub round load failed at {endpoint}: {__exception}");
        }
        return __exception;
    }

    private static void AfterInitialLobby(GameClient __instance, GUIComponent[]? __state)
    {
        if (active is not { } plugin) { return; }
        if (plugin.loginGateway && !__instance.GameStarted && !ReferenceEquals(plugin.gatewayLobby, __instance) &&
            plugin.Endpoint(__instance) is { } endpoint && plugin.IsEntryEndpoint(endpoint))
        {
            plugin.handoff?.BeginGatewayLogin();
            plugin.gatewayLobby = __instance;
            plugin.nextReady = TimeSpan.Zero;
        }
        if (__state is null || !__instance.GameStarted) { return; }
        plugin.roundToJoin = __instance;
        string waitTitle = TextManager.Get("PleaseWait").ToString();
        plugin.roundNotice = GUIMessageBox.MessageBoxes.Except(__state).OfType<GUIMessageBox>()
            .LastOrDefault(box => box.Header?.Text.ToString() == waitTitle);
    }
}
