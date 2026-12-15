using System.Text.Json;
using System.Xml.Linq;
using BaroHub.GameIntegration;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Plugins;
using Microsoft.Xna.Framework;

[assembly: System.Reflection.AssemblyMetadata("GameVersion", "1.15.38.1")]

namespace BaroHub.GameProbe;

public sealed partial class Probe : IBarotraumaPlugin
{
    private const string ShipmentId = "coalitionplayerimportfood1";
    private const string SubFile = "Content/Submarines/Dugong.sub";
    private bool ran;
    private LocalServerBinding? localBinding;

    public void Init()
    {
        if (Environment.GetEnvironmentVariable("BAROHUB_LOOPBACK_ONLY") == "1")
        {
            localBinding = new LocalServerBinding();
        }
        PluginServiceProvider.GetService<ISimpleHookService>().RegisterHook<PluginOnPostUpdateDelegate>(Update);
    }

    public void OnContentLoaded() { }
    public void Dispose() => localBinding?.Dispose();

    private void Update(float deltaTime)
    {
        if (ran || GameMain.Server?.ModSender is { Ready: false }) { return; }
        ran = true;
        string? resultPath = Environment.GetEnvironmentVariable("BAROHUB_PROBE_RESULT");
        if (string.IsNullOrEmpty(resultPath)) { return; }
        try
        {
            string? expectedSaveRoot = Environment.GetEnvironmentVariable("BAROHUB_PROBE_SAVE_ROOT");
            if (expectedSaveRoot is null || !string.Equals(Path.GetFullPath(SaveUtil.GetSaveFolder(SaveUtil.SaveType.Singleplayer)),
                    Path.GetFullPath(expectedSaveRoot), StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Dedicated server did not use the probe's isolated save root.");
            }
            string? masterState = Environment.GetEnvironmentVariable("BAROHUB_PROBE_MASTER_STATE");
            if (masterState is null) { RunAuthority(resultPath); }
            else if (Environment.GetEnvironmentVariable("BAROHUB_PROBE_STATION_PROGRESS") == "1")
            {
                VerifyStationProgress(masterState, resultPath);
            }
            else if (Environment.GetEnvironmentVariable("BAROHUB_PROBE_STATION_RELOAD") == "1")
            {
                VerifyPublishedStationReload(masterState, expectedSaveRoot, resultPath);
            }
            else { RunWorker(masterState, expectedSaveRoot, resultPath); }
        }
        catch (Exception exception)
        {
            Write(resultPath, new { passed = false, error = exception.ToString() });
        }
        finally
        {
            GameMain.ShouldRun = false;
        }
    }

    private static void RunAuthority(string resultPath)
    {
        string output = Path.GetDirectoryName(resultPath)!;
        var path = CampaignDataPath.CreateRegular(Path.Combine(output, "probe.save"));
        var session = new GameSession(new SubmarineInfo(SubFile), path, GameModePreset.MultiPlayerCampaign,
            CampaignSettings.Empty, seed: "BaroHubSmoke");
        var map = session.Map ?? throw new InvalidOperationException("Campaign map is unavailable.");
        int before = map.WorldStepCount;
        if (Level.Loaded is not null || session.IsRunning)
        {
            throw new InvalidOperationException("World authority entered a playable level.");
        }
        var shipmentPrefab = MissionPrefab.Prefabs.Single(prefab => prefab.Identifier.Value == ShipmentId);
        var route = map.Connections.First(connection => connection.Locations.All(
            location => location.HasOutpost() && location != map.CurrentLocation));
        var cargo = shipmentPrefab.Instantiate(route.Locations, sub: null);
        cargo.WorldStepsSinceUnlocked = shipmentPrefab.TimeLimitWorldSteps - 2;
        route.Locations[0].AddMission(cargo);
        SaveCrewPlaytestFixture(map, output);
        int initialShipAge = cargo.WorldStepsSinceUnlocked;
        int[] routeIndices = route.Locations.Select(location => map.Locations.IndexOf(location)).ToArray();
        var simulator = new NativeWorldSimulation(Path.Combine(output, "native-checkpoints"));
        var clock = new ProbeClock();
        var fault = new ProbeSimulation(simulator);
        string masterStatePath = Path.Combine(output, "clock.json");
        using var master = new Master(masterStatePath, clock, fault, () => new Campaign
        {
            Shift = before,
            NativeCheckpoint = simulator.Capture()
        });
        master.InitializeNpcTraffic(simulator.ReadNpcTraffic);
        var seeded = master.Snapshot();
        var seededShip = seeded.NpcTraffic?.Ships.Single(ship => ship.Prefab == ShipmentId);
        if (seededShip is null || seededShip.From != routeIndices[0] || seededShip.To != routeIndices[1] ||
            seededShip.Age != initialShipAge || seededShip.Duration != shipmentPrefab.TimeLimitWorldSteps ||
            seededShip.Path.Length != 0)
        {
            throw new InvalidOperationException("The pre-existing checkpoint did not publish its native shipment.");
        }
        string settings = Path.Combine(output, "barohub.settings.json");
        File.WriteAllText(settings, """{"runWhileEmpty":false}""");
        master.ReloadHubSettings(settings);
        clock.Now += TimeSpan.FromMinutes(10);
        if (master.AdvanceDueShifts() != 0 || GameMain.GameSession.Map?.WorldStepCount != before)
        {
            throw new InvalidOperationException("The default master clock advanced the native map while empty.");
        }
        File.WriteAllText(settings, """{"runWhileEmpty":true}""");
        master.ReloadHubSettings(settings);
        clock.Now += TimeSpan.FromMinutes(10);
        if (master.AdvanceDueShifts() != 1)
        {
            throw new InvalidOperationException("The opted-in master clock did not advance one native shift.");
        }
        var savedMap = GameMain.GameSession.Map ?? throw new InvalidOperationException("The native step lost its map.");
        var savedMission = FindShipment(savedMap);
        int midShipAge = savedMission.WorldStepsSinceUnlocked;
        if (midShipAge != initialShipAge + 1 || savedMission.Completed)
        {
            throw new InvalidOperationException("The native shipment failed to advance one step.");
        }
        var saved = master.Snapshot();
        if (saved.NpcTraffic?.Ships.Single(ship => ship.Prefab == ShipmentId).Age != midShipAge)
        {
            throw new InvalidOperationException("The master catalog did not persist the shipment's updated age.");
        }
        File.Copy(masterStatePath, Path.Combine(output, "worker-world.json"));
        int after = savedMap.WorldStepCount;
        var dlc = AppDomain.CurrentDomain.GetAssemblies().Single(assembly =>
            assembly.GetName().Name == "HomeAndHarborServer");
        File.Copy(simulator.GetCheckpointPath(saved.NativeCheckpoint!), path.SavePath);
        var saveXml = SaveUtil.DecompressSaveAndLoadGameSessionDoc(path.SavePath);
        int outpostsWithResources = saveXml?.Descendants("ResourceManager").Count() ?? 0;
        if (outpostsWithResources == 0)
        {
            throw new InvalidOperationException("The save contains no Home & Harbor resource managers.");
        }
        SaveUtil.LoadGame(path);
        var reloaded = GameMain.GameSession;
        var reloadedMap = reloaded.Map ?? throw new InvalidOperationException("Campaign reload lost its map.");
        if (after != before + 1 || reloadedMap.WorldStepCount != after || Level.Loaded is not null)
        {
            throw new InvalidOperationException("The world steps failed to round-trip without a playable level.");
        }
        var reloadedMission = FindShipment(reloadedMap);
        if (reloadedMission.WorldStepsSinceUnlocked != midShipAge || reloadedMission.Completed)
        {
            throw new InvalidOperationException("The shipment's progress did not survive reload.");
        }
        int shiftAfterReload = reloadedMap.WorldStepCount;
        clock.Now += TimeSpan.FromMinutes(10);
        fault.FailAfterCheckpoint = true;
        try { master.AdvanceDueShifts(); }
        catch (InjectedCheckpointFailure) { }
        var failed = master.Snapshot();
        if (failed.NativeCheckpoint != saved.NativeCheckpoint || failed.Shift != saved.Shift ||
            failed.NpcTraffic?.Ships.Single(ship => ship.Prefab == ShipmentId).Age != midShipAge)
        {
            throw new InvalidOperationException("A failed shift published an uncommitted checkpoint.");
        }
        if (master.AdvanceDueShifts() != 1 || GameMain.GameSession.Map?.WorldStepCount != before + 2 ||
            Level.Loaded is not null)
        {
            throw new InvalidOperationException("The native map did not recover and reach the scheduled arrival shift.");
        }
        var arrived = master.Snapshot();
        if (arrived.NpcTraffic is null || arrived.NpcTraffic.Ships.Any(ship => ship.Prefab == ShipmentId &&
            ship.From == routeIndices[0] && ship.To == routeIndices[1]))
        {
            throw new InvalidOperationException("The master catalog retained the completed departure leg.");
        }
        var deliveredPath = CampaignDataPath.CreateRegular(
            Path.Combine(output, "arrival.save"));
        File.Copy(simulator.GetCheckpointPath(arrived.NativeCheckpoint!), deliveredPath.SavePath);
        var deliveredXml = SaveUtil.DecompressSaveAndLoadGameSessionDoc(deliveredPath.SavePath);
        int deliveries = FoodDeliveries(deliveredXml) - FoodDeliveries(saveXml);
        if (deliveries != 1)
        {
            throw new InvalidOperationException($"Expected one native food delivery, observed {deliveries}.");
        }
        var interceptions = VerifyNpcInterception(path.SavePath, output);
        var research = VerifyPersonalResearch(path.SavePath, output);

        Write(resultPath, new
        {
            passed = true,
            dlc = dlc.GetName().Version?.ToString(),
            before,
            checkpointShift = after,
            shiftAfterReload,
            arrivalShift = arrived.Shift,
            shipment = ShipmentId,
            initialShipAge,
            midShipAge,
            route = routeIndices,
            deliveries,
            outpostsWithResources,
            mapLocations = map.Locations.Count,
            checkpointRevision = saved.WorldRevision,
            interceptions,
            research,
            idleClockAndRetry = true
        });
    }

    private static void RunWorker(string masterState, string saveRoot, string resultPath)
    {
        var staged = NativeWorkerBootstrap.StageWorld(masterState,
            Path.Combine(Path.GetDirectoryName(masterState)!, "native-checkpoints"), Path.Combine(saveRoot, "replica.save"));
        SaveUtil.LoadGame(CampaignDataPath.CreateRegular(staged.SavePath));
        var session = GameMain.GameSession ?? throw new InvalidOperationException("The worker could not load the master checkpoint.");
        var map = session.Map ?? throw new InvalidOperationException("The worker checkpoint has no map.");
        var campaign = session.Campaign ?? throw new InvalidOperationException("The worker has no campaign.");
        var savedSettings = campaign.Settings;
        if (savedSettings.CrewVitalityMultiplier <= 0 || savedSettings.NonCrewVitalityMultiplier <= 0)
        {
            throw new InvalidOperationException("The native master checkpoint saved invalid campaign health settings.");
        }
        campaign.Settings = new CampaignSettings();
        NativeCampaignSettings.RestoreLegacyDefaults(campaign);
        if (campaign.Settings.CrewVitalityMultiplier <= 0 || campaign.Settings.NonCrewVitalityMultiplier <= 0)
        {
            throw new InvalidOperationException("The worker could not repair legacy campaign health settings.");
        }
        campaign.Settings = savedSettings;
        var shipment = FindShipment(map);
        var route = shipment.Locations.Select(location => map.Locations.IndexOf(location)).ToArray();
        int workerShift = map.WorldStepCount;
        if (staged.Shift != workerShift)
        {
            throw new InvalidOperationException("The worker loaded a different shift than the published master state.");
        }
        int shipAge = shipment.WorldStepsSinceUnlocked;
        int mapLocations = map.Locations.Count;

        session.StartRound(map.CurrentLocation.LevelData);
        if (NativePlayerPresence.Capture().Length != 0)
        {
            throw new InvalidOperationException("An empty native worker erroneously reported loaded players.");
        }
        var first = Submarine.MainSub;
        var second = Submarine.Load(new SubmarineInfo(SubFile), unloadPrevious: false);
        second.TeamID = first.TeamID;
        second.SetPosition(first.WorldPosition + new Vector2(4000, -4000));
        var firstHelm = FindHelm(first);
        var secondHelm = FindHelm(second);
        firstHelm.TargetVelocity = new Vector2(70, 0);
        secondHelm.TargetVelocity = new Vector2(-40, 0);
        if (first.ID == second.ID || firstHelm.TargetVelocity.X <= 0 || secondHelm.TargetVelocity.X >= 0)
        {
            throw new InvalidOperationException("The two player hulls did not retain distinct helm commands.");
        }

        VerifyPvp(first, second);
        var swap = VerifyStationSwap(session, first, second, Path.GetDirectoryName(resultPath)!);
        VerifyHandoffPackets();
        var characterTransfer = VerifyNativeCharacterTransfer();
        var crewReputation = VerifyCrewReputation((MultiPlayerCampaign)campaign, Path.GetDirectoryName(resultPath)!);
        var departure = VerifyRoundCheckpoints(session, Path.GetDirectoryName(resultPath)!);
        var sameWorker = VerifySameCampaignRoundPath(staged.SavePath);
        var stationSwapRestart = VerifyStationSwapRestart(Path.GetDirectoryName(resultPath)!);
        var salvage = VerifySunkHullRecovery(Path.GetDirectoryName(resultPath)!);
        var npcInterception = VerifyPhysicalNpcInterception(staged.SavePath);
        Write(resultPath, new
        {
            passed = true,
            worldRevision = staged.Revision,
            workerShift,
            shipAge,
            route,
            mapLocations,
            firstHull = first.ID,
            secondHull = second.ID,
            firstHelm = firstHelm.TargetVelocity.X,
            secondHelm = secondHelm.TargetVelocity.X,
            pvpToggle = true,
            swap,
            handoffPacketRoundTrip = true,
            characterTransfer,
            crewReputation,
            departure,
            sameWorker,
            stationSwapRestart,
            salvage,
            npcInterception
        });
    }

    private static void VerifyPvp(Submarine first, Submarine second)
    {
        using var pvp = new NativePvpRules();
        var settings = GameMain.Server.ServerSettings;
        bool previous = settings.AllowFriendlyFire;
        var job = JobPrefab.Prefabs.First(prefab => prefab.Identifier.Value == "mechanic");
        var info = new CharacterInfo(CharacterPrefab.HumanSpeciesName, "Combat probe", jobOrJobPrefab: job);
        var attacker = Character.Create(info, first.GetHulls(alsoFromConnectedSubs: false).First().WorldPosition, "pvp-probe",
            isRemotePlayer: true, hasAi: false, spawnInitialItems: false);
        var wall = Structure.WallList.First(wall => wall.Submarine == second && wall.SectionCount > 0);
        const float hit = 5f;
        float initial = wall.SectionDamage(0);
        try
        {
            settings.AllowFriendlyFire = false;
            wall.AddDamage(0, hit, attacker);
            if (wall.SectionDamage(0) != initial) { throw new InvalidOperationException("PvP damage breached the disabled rule."); }
            settings.AllowFriendlyFire = true;
            wall.AddDamage(0, hit, attacker);
            if (wall.SectionDamage(0) <= initial) { throw new InvalidOperationException("Enabling PvP did not allow native hull damage."); }
            wall.AddDamage(0, initial - wall.SectionDamage(0), attacker);
        }
        finally
        {
            settings.AllowFriendlyFire = previous;
            NativeCharacterTransfer.Retire(attacker);
            Entity.Spawner.Update(createNetworkEvents: false);
        }
    }

    private static Mission FindShipment(Map map) => map.Locations.SelectMany(location => location.AvailableMissions)
        .Single(mission => mission.Prefab.Identifier.Value == ShipmentId);

    private static Steering FindHelm(Submarine sub) => Item.ItemList
        .Where(item => item.Submarine == sub)
        .Select(item => item.GetComponent<Steering>()).OfType<Steering>().First();

    private static int FoodDeliveries(XDocument? save) => save?.Descendants().Count(element =>
        (string?)element.Attribute("type") == "CargoArrived" &&
        (string?)element.Attribute("resourceidentifier") == "food") ?? 0;

    private static void Write<T>(string path, T result) => File.WriteAllText(path, JsonSerializer.Serialize(result));

    private sealed class ProbeClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class InjectedCheckpointFailure : Exception;

    private sealed class ProbeSimulation(NativeWorldSimulation native) : IWorldSimulation
    {
        public bool FailAfterCheckpoint { get; set; }
        public void Advance(Campaign draft)
        {
            native.Advance(draft);
            if (!FailAfterCheckpoint) { return; }
            FailAfterCheckpoint = false;
            throw new InjectedCheckpointFailure();
        }
    }
}
