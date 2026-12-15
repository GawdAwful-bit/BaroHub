using Barotrauma;
using System.Xml.Linq;

namespace BaroHub.GameIntegration;

public static class NativeDepartureMissions
{
    public static string? Capture(Map map, Location destination, IReadOnlyCollection<string> selected)
    {
        if (selected.Count == 0) { return null; }
        Resolve(map, destination, selected);
        int target = map.Locations.IndexOf(destination);
        var missions = ReadLocationMissions(map);
        var checkpoint = new XElement("missions", missions.Elements("mission").Where(element =>
            (int?)element.Attribute("destinationindex") == target &&
            selected.Contains((string?)element.Attribute("prefabid") ?? "", StringComparer.Ordinal)));
        if (checkpoint.Elements().Count() != selected.Count)
        {
            throw new InvalidOperationException("Barotrauma could not checkpoint the selected missions.");
        }
        return checkpoint.ToString(SaveOptions.DisableFormatting);
    }

    public static void Select(Map map, Location destination, IReadOnlyCollection<string> selected, string? checkpoint)
    {
        if (checkpoint is not null)
        {
            var available = ReadLocationMissions(map);
            int target = map.Locations.IndexOf(destination);
            var existing = available.Elements("mission").Where(element => (int?)element.Attribute("destinationindex") == target)
                .Select(element => (string?)element.Attribute("prefabid")).ToHashSet(StringComparer.Ordinal);
            var missing = XElement.Parse(checkpoint).Elements("mission").Where(element =>
                (int?)element.Attribute("destinationindex") == target &&
                (string?)element.Attribute("prefabid") is { } id && selected.Contains(id, StringComparer.Ordinal) &&
                !existing.Contains(id)).ToArray();
            if (missing.Length > 0)
            {
                available.Add(missing);
                map.CurrentLocation.LoadMissions(new XElement("location", available));
                map.CurrentLocation.InstantiateLoadedMissions(map);
            }
        }
        map.SelectMission(Resolve(map, destination, selected));
    }

    private static XElement ReadLocationMissions(Map map) =>
        map.CurrentLocation.Save(map, new XElement("map")).Element("missions") ?? new XElement("missions");

    private static int[] Resolve(Map map, Location destination, IReadOnlyCollection<string> selected)
    {
        var origin = map.CurrentLocation;
        var available = origin.AvailableMissions.ToArray();
        var indices = new List<int>();
        foreach (string identifier in selected.Distinct(StringComparer.Ordinal))
        {
            var matches = Enumerable.Range(0, available.Length).Where(index =>
                available[index].Prefab.Identifier.Value == identifier &&
                available[index].Locations[0] == origin && available[index].Locations[1] == destination).ToArray();
            if (matches.Length != 1)
            {
                throw new InvalidOperationException("A selected mission is no longer available on that route. Reopen the map and select again.");
            }
            indices.Add(matches[0]);
        }
        return indices.Order().ToArray();
    }
}
