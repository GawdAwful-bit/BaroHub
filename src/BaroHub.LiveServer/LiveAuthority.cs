using System.Globalization;
using System.Text.Json;
using Barotrauma;
using BaroHub.GameIntegration;

namespace BaroHub.LiveServer;

internal sealed class LiveAuthority : IDisposable
{
    private readonly Master master;
    private readonly LocalWorkerLink link;
    private readonly string settingsPath;
    private readonly string? stopFile;
    private readonly LoginGateway? gateway;
    private readonly string? gatewayStopFile;
    private string? settingsError;

    public LiveAuthority(ServerOptions options, HandoffNetwork? handoffs = null)
    {
        if (options.ShiftSeconds <= 0) { throw new ArgumentOutOfRangeException(nameof(options)); }
        var world = Directory.CreateDirectory(options.WorldDirectory).FullName;
        link = new LocalWorkerLink(world);
        settingsPath = Path.Combine(world, "barohub.settings.json");
        stopFile = options.HostStopFile;
        gatewayStopFile = options.GatewayStopFile;
        var simulation = new NativeWorldSimulation(Path.Combine(world, "checkpoints"), Path.Combine(world, "stations"));
        master = new Master(Path.Combine(world, "campaign.json"), TimeProvider.System, simulation, () =>
        {
            string save = Path.Combine(SaveUtil.GetSaveFolder(SaveUtil.SaveType.Multiplayer), "master-seed.save");
            var path = CampaignDataPath.CreateRegular(save);
            if (options.InitialSave is { } initial)
            {
                File.Copy(initial, save, overwrite: true);
                SaveUtil.LoadGame(path);
            }
            else
            {
                _ = new GameSession(new SubmarineInfo("Content/Submarines/Dugong.sub"), path,
                    GameModePreset.MultiPlayerCampaign, CampaignSettings.Empty, seed: options.Seed);
            }
            var session = GameMain.GameSession;
            if (session?.Map is not { } map || session.Campaign is not { } nativeCampaign)
            {
                throw new InvalidOperationException("The authority has no native campaign map.");
            }
            NativeCampaignSettings.RestoreLegacyDefaults(nativeCampaign);
            var campaign = new Campaign
            {
                Shift = map.WorldStepCount,
                ShiftInterval = TimeSpan.FromSeconds(options.ShiftSeconds),
                NativeCheckpoint = simulation.Capture(),
                NpcTraffic = NativeNpcTraffic.Capture(map),
                StartCityId = Id(map, map.CurrentLocation)
            };
            foreach (var location in map.Locations.Where(location => location.HasOutpost()))
            {
                string cityId = Id(map, location);
                campaign.Cities.Add(cityId, new City(cityId, LocationType: location.Type.Identifier.Value,
                    Faction: location.Faction?.Prefab.Identifier.Value));
            }
            foreach (var connection in map.Connections.Where(connection => !connection.Locked))
            {
                string from = Id(map, connection.Locations[0]);
                string to = Id(map, connection.Locations[1]);
                if (!campaign.Cities.ContainsKey(from) || !campaign.Cities.ContainsKey(to)) { continue; }
                AddRoute(from, to);
                AddRoute(to, from);
            }
            return campaign;

            void AddRoute(string from, string to)
            {
                string routeId = $"{from}>{to}";
                campaign.Routes.TryAdd(routeId, new Route(routeId, from, to));
            }
        });
        try
        {
            simulation.InitializeHomeAndHarbor(master.Snapshot(), world);
            master.InitializeNpcTraffic(simulation.ReadNpcTraffic);
        }
        catch
        {
            master.Dispose();
            throw;
        }
        master.ConfigureFactionReputation(FactionPrefab.Prefabs.ToDictionary(faction => faction.Identifier.Value,
            faction => new FactionReputationRules(faction.MinReputation, faction.MaxReputation, faction.InitialReputation,
                faction.ReputationRecoveryThreshold, faction.ReputationRecoveryPerWorldStep), StringComparer.Ordinal));
        ReadSettings();
        if (handoffs is not null) { gateway = new LoginGateway(master, world, handoffs, options); }
    }

    public void Tick()
    {
        if (Level.Loaded is not null) { throw new InvalidOperationException("A playable round was opened on the master."); }
        link.Process(master);
        if (stopFile is not null && File.Exists(stopFile))
        {
            GameMain.ShouldRun = false;
            return;
        }
        ReadSettings();
        master.AdvanceDueShifts(batchLimit: 1);
        if (gatewayStopFile is null || !File.Exists(gatewayStopFile)) { gateway?.Tick(); }
    }

    private void ReadSettings()
    {
        if (!File.Exists(settingsPath)) { return; }
        HubSettings settings;
        try { settings = HubSettings.Read(settingsPath); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            if (settingsError != error.Message)
            {
                settingsError = error.Message;
                Console.Error.WriteLine($"Could not read hub settings. Keeping the current settings. {settingsError}");
            }
            return;
        }
        settingsError = null;
        master.ApplyHubSettings(settings);
    }

    public void Dispose()
    {
        gateway?.Dispose();
        master.Dispose();
    }

    private static string Id(Map map, Location location) => map.Locations.IndexOf(location).ToString(CultureInfo.InvariantCulture);
}
