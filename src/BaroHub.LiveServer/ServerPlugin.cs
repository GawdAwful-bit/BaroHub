using System.Text.Json;
using Barotrauma;
using Barotrauma.Plugins;
using BaroHub.GameIntegration;
using Barotrauma.Networking;
using HarmonyLib;

[assembly: System.Reflection.AssemblyMetadata("GameVersion", "1.15.38.1")]

namespace BaroHub.LiveServer;

public sealed record ServerOptions(string WorldDirectory, string Role, Guid WorkerId = default,
    string? InitialSave = null, string Seed = "BaroHub", int ShiftSeconds = 600,
    string? VesselOwner = null, string AdvertiseHost = "127.0.0.1", bool DockSinglePilotPlaytest = false,
    bool WaitForDockSignal = false, bool AutomaticHandoff = false, bool StationDeparturePlaytest = false,
    bool CrewSessions = false, string? RoundRecoverySave = null, string[]? RoundRecoveryMissions = null,
    string? HostStopFile = null, bool AllowStarterHull = false, bool LoginGateway = false, string? GatewayStopFile = null,
    int[]? GatewayWorkerPorts = null);

public sealed class ServerPlugin : IBarotraumaPlugin
{
    private IDisposable? runtime;
    private Action? tick;
    private long nextPoll;
    private bool initialized;
    private LocalServerBinding? localBinding;
    private Harmony? startupPatch;
    private HandoffNetwork? handoffs;

    public void Init()
    {
        if (Environment.GetEnvironmentVariable("BAROHUB_LOOPBACK_ONLY") == "1" ||
            Environment.GetEnvironmentVariable("BAROHUB_LOCAL_BIND_ADDRESS") is not null)
        {
            localBinding = new LocalServerBinding();
        }
        if (Environment.GetEnvironmentVariable("BAROHUB_SERVER_OPTIONS") is not null)
        {
            handoffs = new HandoffNetwork();
            // Reserve startup for the assigned campaign before the first stock server update.
            startupPatch = new Harmony("barohub.live.startup");
            startupPatch.Patch(AccessTools.Method(typeof(GameServer), nameof(GameServer.TryStartGame)),
                prefix: new HarmonyMethod(typeof(ServerPlugin), nameof(SkipUnassignedStart)));
        }
        PluginServiceProvider.GetService<ISimpleHookService>().RegisterHook<PluginOnPostUpdateDelegate>(Update);
    }

    public void OnContentLoaded() { }

    public void Dispose()
    {
        localBinding?.Dispose();
        startupPatch?.UnpatchSelf();
        runtime?.Dispose();
    }

    private void Update(float _)
    {
        long now = Environment.TickCount64;
        if (now < nextPoll) { return; }
        nextPoll = now + 500;
        try
        {
            if (!initialized)
            {
                initialized = true;
                string? path = Environment.GetEnvironmentVariable("BAROHUB_SERVER_OPTIONS");
                if (path is null) { return; }
                var options = JsonSerializer.Deserialize<ServerOptions>(File.ReadAllBytes(path))
                    ?? throw new InvalidDataException("BaroHub server options are missing.");
                GameMain.Server.ServerSettings.AutoRestart = false;
                GameMain.Server.ServerSettings.StartWhenClientsReady = false;
                switch (options.Role)
                {
                    case "master":
                        var authority = new LiveAuthority(options, options.LoginGateway ? handoffs : null);
                        runtime = authority;
                        tick = authority.Tick;
                        break;
                    case "worker":
                        var worker = new LiveWorker(options, options.AutomaticHandoff ? handoffs : null);
                        runtime = worker;
                        tick = worker.Tick;
                        break;
                    default:
                        throw new InvalidDataException($"Unknown BaroHub server role '{options.Role}'.");
                }
                if (options.HostStopFile is { } stopFile)
                {
                    LocalWorkerLink.Publish(stopFile + ".ready", new { ProcessId = Environment.ProcessId });
                }
            }
            tick?.Invoke();
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"BaroHub server stopped: {error}");
            GameMain.ShouldRun = false;
        }
    }

    private static bool SkipUnassignedStart(ref GameServer.TryStartGameResult __result)
    {
        __result = GameServer.TryStartGameResult.CannotStartMultiplayerCampaign;
        return false;
    }
}
