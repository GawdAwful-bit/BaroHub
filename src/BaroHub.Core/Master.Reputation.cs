namespace BaroHub;

public sealed partial class Master
{
    public void ConfigureFactionReputation(IReadOnlyDictionary<string, FactionReputationRules> rules)
    {
        lock (gate)
        {
            if (rules.All(pair => state.FactionReputation.GetValueOrDefault(pair.Key) == pair.Value)) { return; }
            Change(draft =>
            {
                foreach (var (id, faction) in rules)
                {
                    draft.FactionReputation[id] = faction;
                }
                return true;
            });
        }
    }

    public void ApplyCrewReputationChange(Guid operationId, CrewReputationChange change)
    {
        lock (gate)
        {
            Need(operationId != Guid.Empty, "The reputation change needs an operation ID.");
            if (state.ReputationChanges.TryGetValue(operationId, out var previous))
            {
                Need(previous with { ParticipatingPlayers = null } == change with { ParticipatingPlayers = null } &&
                    SameParticipants(previous.ParticipatingPlayers, change.ParticipatingPlayers),
                    "This operation ID belongs to a different reputation change.");
                return;
            }

            var captured = change.ParticipatingPlayers?.ToArray();
            Change(draft =>
            {
                var worker = draft.Workers[change.WorkerId];
                Need(worker.Status == WorkerStatus.Ready && worker.BootGeneration == change.BootGeneration,
                    "The reputation change belongs to a retired or unready worker.");
                var actor = AvailablePlayer(draft, change.ActorId);
                Need(actor.WorkerId == worker.Id && actor.CrewId == change.CrewId && (actor.IsLoaded || captured is not null),
                    "The actor is no longer assigned to that crew on this worker.");
                Need(float.IsFinite(change.Delta), "The reputation delta must be finite.");
                var rules = draft.FactionReputation[change.FactionId];
                if (captured is not null)
                {
                    Need(captured.Contains(actor.Id, StringComparer.Ordinal) &&
                        captured.Distinct(StringComparer.Ordinal).Count() == captured.Length,
                        "The captured reputation participants must include the actor exactly once.");
                }
                var participants = captured ?? draft.Players.Values.Where(player => player.IsLoaded && player.WorkerId == worker.Id &&
                    player.CrewId == actor.CrewId).Select(player => player.Id).ToArray();
                foreach (string id in participants)
                {
                    var player = AvailablePlayer(draft, id);
                    Need(player.WorkerId == worker.Id && player.CrewId == actor.CrewId,
                        "A reputation participant is no longer assigned to that crew on this worker.");
                    float value = draft.GetPersonalReputation(player.Id, change.FactionId);
                    var standings = player.FactionReputation ?? [];
                    standings[change.FactionId] = Math.Clamp(value + change.Delta, rules.Minimum, rules.Maximum);
                    draft.Players[player.Id] = player with { FactionReputation = standings };
                }

                draft.ReputationChanges.Add(operationId, change with { ParticipatingPlayers = captured });
                return true;
            });
        }
    }

    private static bool SameParticipants(string[]? a, string[]? b) =>
        a is null ? b is null : b is not null && a.SequenceEqual(b, StringComparer.Ordinal);

    private static void RecoverFactionReputation(Campaign draft)
    {
        foreach (var (faction, rules) in draft.FactionReputation.Where(pair => pair.Value.RecoveryPerShift > 0))
        {
            float threshold = Math.Clamp(rules.RecoveryThreshold, rules.Minimum, rules.Maximum);
            foreach (var player in draft.Players.Values.ToArray())
            {
                float value = draft.GetPersonalReputation(player.Id, faction);
                if (value >= threshold) { continue; }
                var standings = player.FactionReputation ?? [];
                standings[faction] = Math.Min(value + rules.RecoveryPerShift, threshold);
                draft.Players[player.Id] = player with { FactionReputation = standings };
            }
        }
    }
}
