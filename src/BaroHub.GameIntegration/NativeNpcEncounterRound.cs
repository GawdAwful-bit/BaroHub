using System.Reflection;
using Barotrauma;
using HarmonyLib;

namespace BaroHub.GameIntegration;

// Both peers use the accepted plan instead of independently picking a timed ship from a live map.
public static class NativeNpcEncounterRound
{
    private static readonly FieldInfo ExtraMissions = AccessTools.Field(typeof(CampaignMode), "extraMissions");

    public static bool IsManaged(Mission mission) => mission is SubmarineEncounterMission &&
        mission.Prefab.TimeLimitWorldSteps > 0 && mission.Locations[0] != mission.Locations[1];

    public static Dictionary<Guid, SubmarineEncounterMission> Apply(CampaignMode campaign, LevelData level, NpcEncounterPlan plan)
    {
        var map = campaign.Map;
        var result = new Dictionary<Guid, SubmarineEncounterMission>();
        if (level.Type != LevelData.LevelType.LocationConnection || plan.Seed != map.Seed ||
            plan.From != map.CurrentLocationIndex || plan.To != map.SelectedLocationIndex)
        {
            throw new InvalidDataException("The NPC encounter plan belongs to a different campaign route.");
        }
        var extra = (List<Mission>)ExtraMissions.GetValue(campaign)!;
        var mapShips = map.CurrentLocation.AvailableMissions.Concat(map.SelectedLocation!.AvailableMissions)
            .Where(IsManaged).ToHashSet();
        extra.RemoveAll(mapShips.Contains);
        foreach (var mission in map.CurrentLocation.SelectedMissions.Where(IsManaged).ToArray())
        {
            map.CurrentLocation.DeselectMission(mission);
        }
        foreach (var ship in plan.Ships)
        {
            if (!MissionPrefab.Prefabs.TryGet(ship.Prefab.ToIdentifier(), out var prefab) ||
                prefab.TimeLimitWorldSteps != ship.Duration ||
                !(ship.From == plan.From && ship.To == plan.To || ship.From == plan.To && ship.To == plan.From) ||
                ship.Origin < 0 || ship.Origin >= map.Locations.Count ||
                ship.Path.Any(index => index < 0 || index >= map.Locations.Count) ||
                ship.Age < 0 || ship.Age >= ship.Duration ||
                prefab.Instantiate([map.Locations[ship.From], map.Locations[ship.To]], Submarine.MainSub)
                    is not SubmarineEncounterMission mission || !IsManaged(mission))
            {
                throw new InvalidDataException("The NPC encounter plan does not match the campaign content.");
            }
            mission.OriginLocation = map.Locations[ship.Origin];
            mission.WorldStepsSinceUnlocked = ship.Age;
            if (ship.Path.Length > 0) { mission.SetPathToDestination(ship.Path.Select(index => map.Locations[index])); }
            result.Add(ship.EncounterId, mission);
            extra.Add(mission);
        }
        return result;
    }
}
