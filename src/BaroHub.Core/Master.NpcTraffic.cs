namespace BaroHub;

public sealed partial class Master
{
    public void InitializeNpcTraffic(Func<Campaign, NpcTrafficMap> load)
    {
        lock (gate)
        {
            if (state.NpcTraffic is null || state.NpcTraffic.Ships.Any(ship => ship.EncounterId == Guid.Empty))
            {
                Change(draft => draft.NpcTraffic = load(draft));
            }
        }
    }

    public NpcEncounterPlan PlanNpcEncounters(Guid planId, Guid workerId, long bootGeneration, string routeId,
        IReadOnlyCollection<string> selected) => Change(draft =>
    {
        var worker = draft.Workers[workerId];
        Need(planId != Guid.Empty && worker.Status is WorkerStatus.Ready or WorkerStatus.Starting &&
            worker.BootGeneration == bootGeneration, "This worker cannot reserve NPC encounters.");
        Need(worker.RouteId == routeId || draft.RoundMoves.TryGetValue(workerId, out var move) &&
            !move.Completed && move.RouteId == routeId, "The route is not assigned to this worker.");
        var route = draft.Routes[routeId];
        int from = int.Parse(route.From, System.Globalization.CultureInfo.InvariantCulture);
        int to = int.Parse(route.To, System.Globalization.CultureInfo.InvariantCulture);
        var traffic = draft.NpcTraffic ?? throw new InvalidOperationException("The master has no native NPC traffic catalog.");
        var settled = draft.NpcEncounterReceipts.GetValueOrDefault(planId);
        var ships = traffic.Ships.Where(ship => ship.EncounterId != Guid.Empty && settled?.Contains(ship.EncounterId) != true &&
            (ship.From == from && ship.To == to && (ship.Automatic || selected.Contains(ship.Prefab)) ||
                ship.From == to && ship.To == from && ship.Automatic) &&
            (!draft.NpcEncounterClaims.TryGetValue(ship.EncounterId, out var owner) ||
                owner.WorkerId == workerId && owner.BootGeneration == bootGeneration && owner.PlanId == planId)).ToArray();
        float fraction = NpcTrafficTime.Sample(draft, clock.GetUtcNow()).Fraction;
        bool added = false;
        foreach (var ship in ships)
        {
            added |= draft.NpcEncounterClaims.TryAdd(ship.EncounterId, new(planId, workerId, bootGeneration, fraction));
        }
        if (added) { draft.WorldRevision++; }
        return new NpcEncounterPlan(planId, traffic.Seed, from, to, ships);
    });

    public void ResolveNpcEncounters(Guid planId, Guid workerId, long bootGeneration, NpcEncounterResult[] results)
    {
        lock (gate)
        {
            var worker = state.Workers[workerId];
            Need(worker.Status is WorkerStatus.Ready or WorkerStatus.Starting && worker.BootGeneration == bootGeneration,
                "The NPC report belongs to a retired worker.");
            Need(results.Select(result => result.EncounterId).Distinct().Count() == results.Length &&
                results.All(result => Enum.IsDefined(result.Outcome)), "Invalid NPC encounter outcomes.");
            var settled = state.NpcEncounterReceipts.GetValueOrDefault(planId);
            var unresolved = results.Where(result => settled?.Contains(result.EncounterId) != true).ToArray();
            foreach (var result in unresolved)
            {
                Need(state.NpcEncounterClaims.TryGetValue(result.EncounterId, out var claim) && claim.WorkerId == workerId &&
                    claim.PlanId == planId && claim.BootGeneration == bootGeneration,
                    "This worker does not own the NPC encounter.");
            }
            if (unresolved.Length == 0) { return; }
            Change(draft =>
            {
                if (!draft.NpcEncounterReceipts.TryGetValue(planId, out var receipts))
                {
                    draft.NpcEncounterReceipts.Add(planId, receipts = []);
                }
                foreach (var result in unresolved)
                {
                    if (result.Outcome != NpcEncounterOutcome.Resumed)
                    {
                        Need(simulation is INpcEncounterSimulation, "The authority has no native NPC simulation.");
                        ((INpcEncounterSimulation)simulation).ResolveNpcEncounter(draft, result.EncounterId, result.Outcome);
                    }
                    draft.NpcEncounterClaims.Remove(result.EncounterId);
                    receipts.Add(result.EncounterId);
                }
                draft.WorldRevision++;
                return true;
            });
        }
    }

    private static void ReleaseNpcEncounters(Campaign draft, Guid workerId)
    {
        var released = draft.NpcEncounterClaims.Where(pair => pair.Value.WorkerId == workerId).Select(pair => pair.Key).ToArray();
        foreach (Guid id in released) { draft.NpcEncounterClaims.Remove(id); }
        if (released.Length > 0) { draft.WorldRevision++; }
    }
}
