using Barotrauma;
using HarmonyLib;

namespace BaroHub.GameIntegration;

public static class NativeNpcTraffic
{
    // Read through IEnumerable because the dedicated server's immutable collection assembly
    // can differ from the plugin's target framework.
    private static readonly System.Reflection.PropertyInfo MissionPath =
        AccessTools.Property(typeof(Mission), "PathToDestination");

    private static Dictionary<Mission, Guid>? bindings;
    private static HashSet<Mission>? held;
    private static bool patched;

    public static NpcTrafficMap Capture(Map map, IReadOnlyDictionary<Mission, Guid>? identities = null)
    {
        var indexes = map.Locations.Select((location, index) => (location, index))
            .ToDictionary(entry => entry.location, entry => entry.index);
        var ships = Active(map).Select(mission => Describe(mission, indexes) with
            {
                EncounterId = identities?.GetValueOrDefault(mission) is Guid id && id != Guid.Empty ? id : Guid.NewGuid()
            })
            .OrderBy(ship => ship.From).ThenBy(ship => ship.To).ThenBy(ship => ship.Prefab, StringComparer.Ordinal)
            .ThenBy(ship => ship.Age).ToArray();
        return new(map.Seed, map.Locations.Count, ships);
    }

    public static Dictionary<Mission, Guid> Bind(Map map, NpcTrafficMap? traffic)
    {
        var result = new Dictionary<Mission, Guid>();
        if (traffic is null) { return result; }
        var indexes = map.Locations.Select((location, index) => (location, index))
            .ToDictionary(entry => entry.location, entry => entry.index);
        var ships = traffic.Ships.Where(ship => ship.EncounterId != Guid.Empty).ToList();
        foreach (var mission in Active(map))
        {
            var key = Describe(mission, indexes);
            int index = ships.FindIndex(ship => ship.Prefab == key.Prefab && ship.From == key.From && ship.To == key.To &&
                ship.Origin == key.Origin && ship.Age == key.Age && ship.Duration == key.Duration && ship.Path.SequenceEqual(key.Path));
            if (index < 0) { continue; }
            result.Add(mission, ships[index].EncounterId);
            ships.RemoveAt(index);
        }
        return result;
    }

    private static IEnumerable<Mission> Active(Map map) => map.Locations.SelectMany(location => location.AvailableMissions)
        .Where(mission => mission is SubmarineEncounterMission && mission.Prefab.TimeLimitWorldSteps > 0 &&
            !mission.Completed && !mission.Failed && !mission.TimeLimitReached && !mission.Expired).Distinct();

    private static NpcShipLeg Describe(Mission mission, Dictionary<Location, int> indexes) =>
        new(mission.Prefab.Identifier.Value, indexes[mission.Locations[0]], indexes[mission.Locations[1]],
            mission.WorldStepsSinceUnlocked, mission.Prefab.TimeLimitWorldSteps,
            mission.MorePathToDestinationRemaining ? Path(mission).Select(location => indexes[location]).ToArray() : [],
            Origin: indexes[mission.OriginLocation ?? mission.Locations[0]], Automatic: mission.Prefab.IsSelectedAutomatically);

    private static IEnumerable<Location> Path(Mission mission) => (IEnumerable<Location>)MissionPath.GetValue(mission)!;

    public static void TrackAdvance(Dictionary<Mission, Guid> ids, IReadOnlyDictionary<Guid, NpcEncounterClaim> claims, Action advance)
    {
        if (!patched)
        {
            var harmony = new Harmony("barohub.world.npc-encounters");
            var hold = new HarmonyMethod(typeof(NativeNpcTraffic), nameof(AllowProgress));
            harmony.Patch(AccessTools.Method(typeof(Mission), nameof(Mission.ProgressWorld)), prefix: hold);
            harmony.Patch(AccessTools.Method(typeof(Mission), nameof(Mission.CheckDestinationStillValid)), prefix: hold);
            harmony.Patch(AccessTools.DeclaredMethod(typeof(Mission), "ContinuePathTowardsDestination"),
                prefix: new HarmonyMethod(typeof(NativeNpcTraffic), nameof(BeforeContinuation)),
                postfix: new HarmonyMethod(typeof(NativeNpcTraffic), nameof(AfterContinuation)));
            patched = true;
        }
        bindings = ids;
        held = ids.Where(pair => claims.ContainsKey(pair.Value)).Select(pair => pair.Key).ToHashSet();
        try
        {
            advance();
            foreach (var mission in held.Where(mission => !mission.Locations[0].AvailableMissions.Contains(mission)))
            {
                mission.Locations[0].AddMission(mission);
            }
        }
        finally
        {
            held = null;
            bindings = null;
        }
    }

    private static bool AllowProgress(Mission __instance) => held?.Contains(__instance) != true;

    private sealed record Continuation(Guid Id, Location Next, Location Destination, HashSet<Mission> Before);

    private static void BeforeContinuation(Mission __instance, ref Continuation? __state)
    {
        if (bindings?.TryGetValue(__instance, out var id) != true || !__instance.MorePathToDestinationRemaining) { return; }
        var path = Path(__instance).Take(3).ToArray();
        __state = new Continuation(id, path[1], path[2], path[1].AvailableMissions.ToHashSet());
    }

    private static void AfterContinuation(Mission __instance, Continuation? __state)
    {
        if (__state is not { } next || bindings is null) { return; }
        var continued = next.Next.AvailableMissions.FirstOrDefault(candidate => !next.Before.Contains(candidate) &&
            candidate.Prefab == __instance.Prefab && candidate.Locations[1] == next.Destination);
        if (continued is not null) { bindings[continued] = next.Id; }
    }
}
