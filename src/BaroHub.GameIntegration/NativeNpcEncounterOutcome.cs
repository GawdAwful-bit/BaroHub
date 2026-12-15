using System.Reflection;
using Barotrauma;
using HarmonyLib;

namespace BaroHub.GameIntegration;

public static class NativeNpcEncounterOutcome
{
    private static readonly FieldInfo MissionCrew = AccessTools.Field(typeof(Mission), "characters");
    private static readonly Func<Mission, Mission.MissionResultCondition, Submarine, IEnumerable<Character>, bool> CheckCondition =
        AccessTools.DeclaredMethod(typeof(Mission), "CheckMissionResultCondition",
            [typeof(Mission.MissionResultCondition), typeof(Submarine), typeof(IEnumerable<Character>)])
            .CreateDelegate<Func<Mission, Mission.MissionResultCondition, Submarine, IEnumerable<Character>, bool>>();

    public static IEnumerable<Character> Crew(SubmarineEncounterMission mission) => (IEnumerable<Character>)MissionCrew.GetValue(mission)!;

    public static NpcEncounterOutcome? Observe(SubmarineEncounterMission mission, bool ending = false, bool reachedPort = false)
    {
        if (mission.MissionSub is not { } hull) { return NpcEncounterOutcome.Resumed; }
        var crew = Crew(mission);
        bool crewPresent = crew.Any();
        bool Matches(Mission.MissionResultCondition condition) =>
            condition != Mission.MissionResultCondition.Always &&
            (crewPresent || condition != Mission.MissionResultCondition.CrewEliminated) &&
            CheckCondition(mission, condition, hull, crew);

        bool traveller = mission.EncounterType == EncounterType.Transport && mission.Prefab.CompleteWhenTimeLimitReached;
        if (mission.Failed || Matches(mission.FailureCondition) || traveller &&
            (Matches(Mission.MissionResultCondition.CrewEliminated) || NativeVesselLoss.IsBelowSalvageDepth(hull)))
        {
            return NpcEncounterOutcome.Failed;
        }
        if (!traveller && Matches(mission.WinCondition)) { return NpcEncounterOutcome.Completed; }
        if (!ending) { return null; }
        return traveller && reachedPort ? NpcEncounterOutcome.Completed : NpcEncounterOutcome.Resumed;
    }
}
