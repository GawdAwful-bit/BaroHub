using Barotrauma;
using BaroHub.GameIntegration;

namespace BaroHub.GameProbe;

public sealed partial class Probe
{
    private static object VerifyPhysicalNpcInterception(string save)
    {
        SaveUtil.LoadGame(CampaignDataPath.CreateRegular(save));
        var session = GameMain.GameSession!;
        var map = session.Map!;
        var ship = FindShipment(map);
        var connection = ship.Locations[0].GetConnection(ship.Locations[1]);
        map.SetLocation(map.Locations.IndexOf(ship.Locations[0]));
        map.SelectLocation(ship.Locations[1]);
        session.StartRound(connection.LevelData, mirrorLevel: connection.Locations[0] != ship.Locations[0]);
        var encounter = session.Missions.OfType<SubmarineEncounterMission>()
            .Single(mission => mission.Prefab.Identifier.Value == ShipmentId);
        var crew = NativeNpcEncounterOutcome.Crew(encounter).ToArray();
        if (encounter.MissionSub is null || crew.Length == 0 || NativeNpcEncounterOutcome.Observe(encounter) is not null ||
            NativeNpcEncounterOutcome.Observe(encounter, ending: true, reachedPort: true) != NpcEncounterOutcome.Completed)
        {
            throw new InvalidOperationException("The shipment probe could not observe a healthy vessel and its NPC crew.");
        }
        foreach (var character in crew) { character.Kill(CauseOfDeathType.Unknown, null, log: false); }
        if (NativeNpcEncounterOutcome.Observe(encounter) != NpcEncounterOutcome.Failed)
        {
            throw new InvalidOperationException("Eliminating the native NPC crew did not trigger a failed shipment.");
        }
        return new { hull = encounter.MissionSub.ID, crew = crew.Length, nativeDefeatObserved = true };
    }

    private static object VerifyNpcInterception(string save, string output)
    {
        var categories = new[] { NpcEncounterOutcome.Failed, NpcEncounterOutcome.Completed };
        foreach (var outcome in categories)
        {
            SaveUtil.LoadGame(CampaignDataPath.CreateRegular(save));
            var map = GameMain.GameSession.Map!;
            var mission = FindShipment(map);
            var from = mission.Locations[0];
            var to = mission.Locations[1];
            var final = to.Connections.Select(connection => connection.OtherLocation(to))
                .First(location => location != from && location.HasOutpost());
            if (outcome == NpcEncounterOutcome.Completed) { mission.SetPathToDestination([from, to, final]); }

            var time = new ProbeClock();
            var simulator = new NativeWorldSimulation(Path.Combine(output, $"npc-{outcome}-checkpoints"));
            var traffic = NativeNpcTraffic.Capture(map);
            var ship = traffic.Ships.Single(candidate => candidate.Prefab == ShipmentId);
            if (ship.Age != ship.Duration - 1 || ship.EncounterId == Guid.Empty)
            {
                throw new InvalidOperationException("The NPC probe needs a shipment one shift from delivery.");
            }
            string route = $"{ship.From}>{ship.To}";
            var fixture = new Campaign { Shift = map.WorldStepCount, NativeCheckpoint = simulator.Capture(), NpcTraffic = traffic };
            fixture.Routes.Add(route, new Route(route, ship.From.ToString(), ship.To.ToString()));
            if (ship.Path.Length > 2)
            {
                string next = $"{ship.To}>{ship.Path[2]}";
                fixture.Routes.Add(next, new Route(next, ship.To.ToString(), ship.Path[2].ToString()));
            }
            using var routed = new Master(Path.Combine(output, $"npc-{outcome}.json"), time, simulator, () => fixture);
            Guid first = routed.OpenVoyage(Guid.NewGuid(), route).Id;
            Guid second = routed.OpenVoyage(Guid.NewGuid(), route).Id;
            Guid firstPlan = Guid.NewGuid();
            Guid secondPlan = Guid.NewGuid();
            var plans = new[] { (Worker: first, Plan: firstPlan), (Worker: second, Plan: secondPlan) }.AsParallel()
                .Select(request => (request.Worker, Plan: routed.PlanNpcEncounters(request.Plan, request.Worker, 0, route, [ShipmentId])))
                .ToArray();
            var owner = plans.Single(request => request.Plan.Ships.Any(item => item.EncounterId == ship.EncounterId));
            var rival = plans.Single(request => request.Worker != owner.Worker);
            bool rejected = false;
            try { routed.ResolveNpcEncounters(rival.Plan.Id, rival.Worker, 0, [new(ship.EncounterId, outcome)]); }
            catch (InvalidOperationException) { rejected = true; }
            if (!rejected) { throw new InvalidOperationException("A second worker resolved another worker's NPC."); }

            int food = Deliveries(fixture);
            routed.SetRunWhileEmpty(true);
            time.Now += TimeSpan.FromMinutes(10);
            if (routed.AdvanceDueShifts() != 1) { throw new InvalidOperationException("The master clock did not advance."); }
            var held = routed.Snapshot();
            if (Deliveries(held) != food || held.NpcTraffic!.Ships.Single(item => item.EncounterId == ship.EncounterId).Age != ship.Age)
            {
                throw new InvalidOperationException("A reserved shipment arrived while a worker held its physical encounter.");
            }
            routed.ResolveNpcEncounters(owner.Plan.Id, owner.Worker, 0, [new(ship.EncounterId, outcome)]);
            routed.ResolveNpcEncounters(owner.Plan.Id, owner.Worker, 0, [new(ship.EncounterId, outcome)]);
            var resolved = routed.Snapshot();
            if (Deliveries(resolved) != food || resolved.NpcEncounterClaims.ContainsKey(ship.EncounterId))
            {
                throw new InvalidOperationException("Resolving the active NPC leg produced a premature delivery.");
            }
            if (outcome == NpcEncounterOutcome.Failed)
            {
                if (resolved.NpcTraffic!.Ships.Any(item => item.EncounterId == ship.EncounterId))
                {
                    throw new InvalidOperationException("The destroyed shipment returned to the roster.");
                }
                continue;
            }
            var nextLeg = resolved.NpcTraffic!.Ships.Single(item => item.EncounterId == ship.EncounterId);
            if (nextLeg.From != ship.To || nextLeg.To != ship.Path[2])
            {
                throw new InvalidOperationException("The continued shipment did not keep its identity on the next leg.");
            }
            string nextRoute = $"{nextLeg.From}>{nextLeg.To}";
            Guid nextWorker = routed.OpenVoyage(Guid.NewGuid(), nextRoute).Id;
            var nextPlan = routed.PlanNpcEncounters(Guid.NewGuid(), nextWorker, 0, nextRoute, [ShipmentId]);
            if (!nextPlan.Ships.Any(candidate => candidate.EncounterId == ship.EncounterId))
            {
                throw new InvalidOperationException("The continued shipment could not be held by its next worker.");
            }
            routed.ResolveNpcEncounters(owner.Plan.Id, owner.Worker, 0, [new(ship.EncounterId, outcome)]);
            routed.ResolveNpcEncounters(nextPlan.Id, nextWorker, 0, [new(ship.EncounterId, outcome)]);
            routed.ResolveNpcEncounters(nextPlan.Id, nextWorker, 0, [new(ship.EncounterId, outcome)]);
            if (Deliveries(routed.Snapshot()) != food + 1)
            {
                throw new InvalidOperationException("Physical arrival did not deliver the shipment exactly once.");
            }

            int Deliveries(Campaign state) => FoodDeliveries(SaveUtil.DecompressSaveAndLoadGameSessionDoc(
                simulator.GetCheckpointPath(state.NativeCheckpoint!)));
        }
        return new { exclusiveWorker = true, shiftHeld = true, failedDeliverySuppressed = true,
            continuedWithSameId = true, deliveredOnce = true };
    }
}
