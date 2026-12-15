using Barotrauma;
using Barotrauma.Networking;
using BaroHub.Networking;
using HarmonyLib;

namespace BaroHub.Client;

public sealed partial class ClientPlugin
{
    private sealed record ShipIcon(Map.MissionIcon Icon, NpcShipLeg Leg, float HeldFraction);

    private sealed class TrafficScene(GameClient client, Map map, Level level, ushort round)
    {
        public GameClient Client { get; } = client;
        public Map Map { get; } = map;
        public Level Level { get; } = level;
        public ushort Round { get; } = round;
        public int Request { get; set; }
        public TimeSpan RequestedAt { get; set; }
        public TimeSpan SampledAt { get; set; }
        public TimeSpan Latency { get; set; }
        public NpcTrafficTime Time { get; set; }
        public long Revision { get; set; } = -1;
        public long CatalogRevision { get; set; } = -1;
        public NpcShipWire[]?[] PendingBatches { get; set; } = [];
        public Dictionary<LocationConnection, List<ShipIcon>> Icons { get; set; } = [];
    }

    private sealed record TrafficDraw(LocationConnection Connection, Map.MissionIcon[] Stock,
        List<ShipIcon>? Projected, TrafficDraw? Previous);

    private static TrafficDraw? trafficDraw;
    private TrafficScene? trafficScene;
    private int trafficRequest;

    private static void InstallNpcTrafficPatches(Harmony harmony)
    {
        harmony.Patch(AccessTools.DeclaredMethod(typeof(Map), "DrawConnection"),
            prefix: new HarmonyMethod(typeof(ClientPlugin), nameof(BeginNpcTrafficDraw)),
            finalizer: new HarmonyMethod(typeof(ClientPlugin), nameof(EndNpcTrafficDraw)));
        harmony.Patch(AccessTools.PropertyGetter(typeof(LocationConnection), nameof(LocationConnection.AvailableMissions)),
            postfix: new HarmonyMethod(typeof(ClientPlugin), nameof(FilterStockTraffic)));
        harmony.Patch(AccessTools.Method(typeof(Mission), nameof(Mission.GetWorldStepsUntilDestinationReached)),
            postfix: new HarmonyMethod(typeof(ClientPlugin), nameof(UseMasterArrivalTime)));
    }

    private void UpdateNpcTrafficScene()
    {
        if (GameMain.Client is not { GameStarted: true } client || Level.Loaded is not { } level ||
            GameMain.GameSession?.Campaign is not MultiPlayerCampaign campaign)
        {
            trafficScene = null;
            return;
        }
        if (trafficScene is { } previous && previous.Client == client && previous.Map == campaign.Map &&
            previous.Level == level && previous.Round == campaign.RoundID) { return; }
        trafficScene = Endpoint(client) is { } endpoint && workers.Contains(endpoint)
            ? new TrafficScene(client, campaign.Map, level, campaign.RoundID)
            : null;
    }

    private void RequestNpcTraffic(TimeSpan now)
    {
        if (trafficScene is not { } scene) { return; }
        scene.Request = ++trafficRequest;
        scene.RequestedAt = now;
        network.Send(HandoffOpcode.NpcTrafficRequest, new NpcTrafficRequest(scene.Round, scene.Request, scene.CatalogRevision));
    }

    private void OnNpcTrafficClock(NpcTrafficClock sample)
    {
        UpdateNpcTrafficScene();
        if (trafficScene is not { } scene || sample.Round != scene.Round || sample.Request != scene.Request ||
            sample.Revision < 0 || sample.Revision < scene.Revision || sample.Seed != scene.Map.Seed ||
            sample.LocationCount != scene.Map.Locations.Count || sample.BatchCount is < 0 or > 4096 ||
            !float.IsFinite(sample.Fraction) || sample.Fraction is < 0f or > 1f ||
            !float.IsFinite(sample.ShiftSeconds) || sample.ShiftSeconds <= 0f) { return; }

        var now = clock.Elapsed;
        if (sample.Revision != scene.Revision)
        {
            scene.Revision = sample.Revision;
            scene.PendingBatches = new NpcShipWire[sample.BatchCount][];
        }
        scene.SampledAt = now;
        scene.Latency = (now - scene.RequestedAt) / 2;
        scene.Time = new(sample.Fraction, sample.ShiftSeconds, sample.Running);
        if (scene.PendingBatches.Length == 0 && scene.CatalogRevision != scene.Revision) { InstallNpcTrafficCatalog(scene); }
    }

    private void OnNpcTrafficBatch(NpcTrafficBatch batch)
    {
        UpdateNpcTrafficScene();
        if (trafficScene is not { } scene || scene.Round != batch.Round || scene.Revision != batch.Revision ||
            scene.CatalogRevision == batch.Revision || batch.Index < 0 || batch.Index >= scene.PendingBatches.Length) { return; }
        scene.PendingBatches[batch.Index] = batch.Ships;
        if (scene.PendingBatches.All(part => part is not null)) { InstallNpcTrafficCatalog(scene); }
    }

    private static void InstallNpcTrafficCatalog(TrafficScene scene)
    {
        var map = scene.Map;
        var indexes = map.Locations.Select((location, index) => (location, index))
            .ToDictionary(entry => entry.location, entry => entry.index);
        var connections = map.Connections.ToLookup(connection =>
            Route(indexes[connection.Locations[0]], indexes[connection.Locations[1]]));
        var icons = new Dictionary<LocationConnection, List<ShipIcon>>();
        foreach (var ship in scene.PendingBatches.SelectMany(part => part!))
        {
            if (!ValidIndex(ship.From) || !ValidIndex(ship.To) || ship.From == ship.To ||
                ship.Duration <= 0 || ship.Age < 0 || ship.Age >= ship.Duration ||
                !float.IsFinite(ship.HeldFraction) || ship.HeldFraction > 1f ||
                !ship.Path.All(ValidIndex) ||
                !MissionPrefab.Prefabs.TryGet(ship.Prefab.ToIdentifier(), out var prefab) ||
                prefab.TimeLimitWorldSteps != ship.Duration) { continue; }

            var from = map.Locations[ship.From];
            var to = map.Locations[ship.To];
            var connection = connections[Route(ship.From, ship.To)].FirstOrDefault();
            if (connection is null) { continue; }
            if (prefab.Instantiate([from, to], Submarine.MainSub) is not SubmarineEncounterMission mission) { continue; }
            mission.WorldStepsSinceUnlocked = ship.Age;
            if (ship.Path.Contains(ship.From) && ship.Path.Contains(ship.To))
            {
                mission.SetPathToDestination(ship.Path.Select(index => map.Locations[index]));
            }
            if (!icons.TryGetValue(connection, out var list)) { icons.Add(connection, list = []); }
            list.Add(new(new Map.MissionIcon(mission, 0f),
                new(ship.Prefab, ship.From, ship.To, ship.Age, ship.Duration, ship.Path), ship.HeldFraction));
        }
        scene.Icons = icons;
        scene.CatalogRevision = scene.Revision;
        scene.PendingBatches = [];

        bool ValidIndex(int index) => index >= 0 && index < map.Locations.Count;
        static (int, int) Route(int from, int to) => (Math.Min(from, to), Math.Max(from, to));
    }

    private static bool IsTimedNpcShip(Mission mission) =>
        mission is SubmarineEncounterMission && mission.Prefab.TimeLimitWorldSteps > 0;

    private static void BeginNpcTrafficDraw(Map __instance, LocationConnection connection, ref TrafficDraw? __state)
    {
        if (active is not { trafficScene: { } scene } plugin || scene.Map != __instance ||
            scene.Client != GameMain.Client || scene.Level != Level.Loaded) { return; }

        var stock = connection.MissionIcons.Where(icon => IsTimedNpcShip(icon.Mission)).ToArray();
        var projected = scene.CatalogRevision == scene.Revision ? scene.Icons.GetValueOrDefault(connection) : null;
        if (stock.Length == 0 && projected is null && !connection.AvailableMissions.Any(IsTimedNpcShip)) { return; }
        __state = trafficDraw = new(connection, stock, projected, trafficDraw);
        connection.MissionIcons.RemoveAll(icon => IsTimedNpcShip(icon.Mission));
        if (projected is null) { return; }
        float fraction = scene.Time.At(plugin.clock.Elapsed - scene.SampledAt + scene.Latency);
        foreach (var ship in projected)
        {
            if (!ship.Icon.Mission.Prefab.ShowOnMap && !GameMain.DebugDraw) { continue; }
            ship.Icon.PositionBetweenLocations = ship.Leg.Position(ship.HeldFraction >= 0f ? ship.HeldFraction : fraction);
            connection.MissionIcons.Add(ship.Icon);
        }
    }

    private static Exception? EndNpcTrafficDraw(Exception? __exception, TrafficDraw? __state)
    {
        if (__state is null) { return __exception; }
        var icons = __state.Connection.MissionIcons;
        if (__state.Projected is { } projected)
        {
            foreach (var ship in projected) { icons.Remove(ship.Icon); }
        }
        icons.AddRange(__state.Stock);
        trafficDraw = __state.Previous;
        return __exception;
    }

    private static void FilterStockTraffic(LocationConnection __instance, ref IEnumerable<Mission> __result)
    {
        if (trafficDraw?.Connection == __instance) { __result = __result.Where(mission => !IsTimedNpcShip(mission)); }
    }

    private static void UseMasterArrivalTime(Mission __instance, ref int? __result)
    {
        if (__result is int steps && trafficDraw?.Projected?.Any(ship => ship.Icon.Mission == __instance) == true)
        {
            // DrawConnection subtracts local elapsed steps when formatting the tooltip.
            __result = steps + CampaignMode.GetElapsedWholeWorldStepsInCurrentRound();
        }
    }
}
