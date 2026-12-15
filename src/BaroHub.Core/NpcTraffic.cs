namespace BaroHub;

public sealed record NpcTrafficMap(string Seed, int LocationCount, NpcShipLeg[] Ships);

public sealed record NpcShipLeg(string Prefab, int From, int To, int Age, int Duration, int[] Path,
    Guid EncounterId = default, int Origin = -1, bool Automatic = true)
{
    public float Position(float shiftFraction) => Math.Clamp((Age + shiftFraction) / Duration, 0f, 1f);
}

public sealed record NpcEncounterPlan(Guid Id, string Seed, int From, int To, NpcShipLeg[] Ships);
public sealed record NpcEncounterClaim(Guid PlanId, Guid WorkerId, long BootGeneration, float Fraction);
public enum NpcEncounterOutcome { Resumed, Completed, Failed }
public sealed record NpcEncounterResult(Guid EncounterId, NpcEncounterOutcome Outcome);

public interface INpcEncounterSimulation
{
    void ResolveNpcEncounter(Campaign draft, Guid encounterId, NpcEncounterOutcome outcome);
}

public readonly record struct NpcTrafficTime(float Fraction, float ShiftSeconds, bool Running)
{
    public static NpcTrafficTime Sample(Campaign campaign, DateTimeOffset now)
    {
        var remaining = campaign.PausedShiftRemaining ?? (campaign.NextShiftAt - now);
        return new((float)Math.Clamp(1 - remaining / campaign.ShiftInterval, 0, 1),
            (float)campaign.ShiftInterval.TotalSeconds, campaign.PausedShiftRemaining is null);
    }

    public float At(TimeSpan elapsed) => Running
        ? Math.Clamp(Fraction + (float)(elapsed.TotalSeconds / ShiftSeconds), 0f, 1f)
        : Fraction;
}
