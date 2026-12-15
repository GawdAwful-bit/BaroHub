using System.Xml.Linq;
using Barotrauma;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace BaroHub.GameIntegration;

public sealed class NativeStationCapture : IDisposable
{
    private readonly Harmony patches = new("barohub.station.capture");
    private static bool periodicCapture;
    private static bool movesPending;
    private static JoinLayout? joinLayout;

    private sealed record JoinLayout(int Location, XElement? Data);

    public NativeStationCapture()
    {
        var data = RequireDlcType("PersistentOutpostData");
        patches.Patch(AccessTools.DeclaredMethod(data, "SetPendingChangesInLatestSave"),
            prefix: new HarmonyMethod(typeof(NativeStationCapture), nameof(KeepRoundModuleSelection)));
        patches.Patch(AccessTools.DeclaredMethod(data, "SaveCurrentOutpost"),
            prefix: new HarmonyMethod(typeof(NativeStationCapture), nameof(KeepLiveGeometry)));
        patches.Patch(AccessTools.Method(typeof(MultiPlayerCampaign), nameof(MultiPlayerCampaign.Save), [typeof(XElement), typeof(bool)]),
            postfix: new HarmonyMethod(typeof(NativeStationCapture), nameof(KeepJoinLayout)));
    }

    public static Type RequireDlcType(string name) => AppDomain.CurrentDomain.GetAssemblies()
        .Single(assembly => assembly.GetName().Name == "HomeAndHarborServer").GetType($"HomeAndHarbor.{name}", throwOnError: true)!;

    public XElement Capture(Map map, Submarine outpost)
    {
        if (Level.Loaded is not { Type: LevelData.LevelType.Outpost } level || level.StartOutpost != outpost ||
            map.CurrentLocation != level.StartLocation)
        {
            throw new InvalidOperationException("The live station does not match the assigned campaign location.");
        }

        var moves = outpost.OutpostModules.Where(module => module.TemporaryMoveOffset != Vector2.Zero)
            .Select(module => new XElement("Module", new XAttribute("Index", module.Index),
                new XAttribute("X", module.TemporaryMoveOffset.X), new XAttribute("Y", module.TemporaryMoveOffset.Y))).ToArray();
        var data = OutpostData(map.CurrentLocation);
        var layoutField = AccessTools.Field(data.GetType(), "OutpostEntitiesElement");
        var roundLayout = layoutField.GetValue(data);
        try
        {
            periodicCapture = true;
            movesPending = moves.Length != 0;
            SyncResources(data, outpost);
            var location = map.CurrentLocation.Save(map, new XElement("map"));
            location.SetAttributeValue("i", map.CurrentLocationIndex);
            var previouslyKilled = map.CurrentLocation.KilledCharacters.Select(character => character.Identifier).ToHashSet();
            foreach (var dead in outpost.Info.OutpostNPCs.Values.SelectMany(characters => characters)
                .Where(character => (character.IsDead || character.Removed) && character.Info is not null))
            {
                int identifier = dead.Info.GetIdentifier();
                if (previouslyKilled.Add(identifier)) { new Location.KilledCharacter(identifier).Save(location); }
            }
            if (movesPending) { location.Add(new XElement(StationProgressXml.ModuleMoves, moves)); }
            return StationProgressXml.Project(location);
        }
        finally
        {
            layoutField.SetValue(data, roundLayout);
            periodicCapture = false;
            movesPending = false;
        }
    }

    public static void ApplyConstructionProgress(Location location, XElement master)
    {
        var data = OutpostData(location);
        var pending = data.GetType().GetProperty("PendingOutpostModules")?.GetValue(data) as System.Collections.IEnumerable;
        var saved = master.Element(StationProgressXml.OutpostData)?.Elements("PendingOutpostModule").ToArray() ?? [];
        bool changed = false;
        foreach (object module in pending ?? Array.Empty<object>())
        {
            var type = module.GetType();
            ushort gap = (ushort)AccessTools.Field(type, "GapId").GetValue(module)!;
            string? prefab = (AccessTools.Field(type, "ModulePrefab").GetValue(module) as Prefab)?.Identifier.Value;
            var timer = AccessTools.Field(type, "TimeStepsRemainingToBuild");
            var match = saved.FirstOrDefault(candidate => (int?)candidate.Attribute("GapId") == gap &&
                (string?)candidate.Attribute("ModulePrefab") == prefab);
            if ((int?)match?.Attribute("TimeStepsRemainingToBuild") is int remaining && remaining < (int)timer.GetValue(module)!)
            {
                timer.SetValue(module, remaining);
                changed = true;
            }
        }
        if (changed) { AccessTools.Method(data.GetType(), "ServerWriteState", Type.EmptyTypes).Invoke(data, null); }
    }

    private static object OutpostData(Location location) =>
        AccessTools.Method(RequireDlcType("PersistentOutpostData"), "GetPersistentOutpostData").Invoke(null, [location])!;

    public static void SyncResources(Location location, Submarine outpost) => SyncResources(OutpostData(location), outpost);

    private static void SyncResources(object data, Submarine outpost)
    {
        var manager = data.GetType().GetProperty("ResourceManager")?.GetValue(data);
        if (manager?.GetType().GetProperty("Resources")?.GetValue(manager) is not System.Collections.IEnumerable resources) { return; }
        foreach (object resource in resources)
        {
            AccessTools.Method(resource.GetType(), "SyncWithLoadedOutpostItems", [typeof(Submarine)])?.Invoke(resource, [outpost]);
        }
    }

    public static void RestorePendingMoves(Submarine outpost, XElement projection)
    {
        var removals = (((string?)projection.Element(StationProgressXml.OutpostData)?.Attribute("pendingModuleRemovals")) ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries);
        foreach (var move in projection.Element(StationProgressXml.ModuleMoves)?.Elements("Module") ?? [])
        {
            int index = (int)move.Attribute("Index")!;
            var module = outpost.OutpostModules.SingleOrDefault(module => module.Index == index);
            if (module is null)
            {
                if (removals.Any(value => int.TryParse(value, out int removed) && removed == index)) { continue; }
                throw new InvalidDataException("A saved outpost move refers to a module that no longer exists.");
            }
            var offset = new Vector2((float)move.Attribute("X")!, (float)move.Attribute("Y")!);
            if (!float.IsFinite(offset.X) || !float.IsFinite(offset.Y)) { throw new InvalidDataException("Invalid saved module move."); }
            module.TemporaryMoveOffset = offset;
        }
    }

    public static void Write(string path, string seed, long shift, bool discovered, XElement baseline, XElement snapshot,
        XElement? research = null)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        new XElement("stationProgress", new XAttribute("seed", seed), new XAttribute("shift", shift),
            new XAttribute("discovered", discovered), new XElement("baseline", baseline), snapshot, research).Save(stream, SaveOptions.DisableFormatting);
        stream.Flush(flushToDisk: true);
    }

    public void Dispose() => patches.UnpatchSelf();

    public static IEnumerable<CoroutineStatus> StartWithJoinLayout(IEnumerable<CoroutineStatus> round, XElement location)
    {
        using var iterator = round.GetEnumerator();
        while (WithJoinLayout(location, iterator.MoveNext))
        {
            yield return iterator.Current;
        }
    }

    public static void SaveJoinArchive(CampaignDataPath path, XElement? location)
    {
        if (location is null) { SaveUtil.SaveGame(path, isSavingOnLoading: true); }
        else
        {
            WithJoinLayout(location, () =>
            {
                SaveUtil.SaveGame(path, isSavingOnLoading: true);
                return true;
            });
        }
    }

    private static T WithJoinLayout<T>(XElement location, Func<T> action)
    {
        var previous = joinLayout;
        joinLayout = new JoinLayout((int)location.Attribute("i")!, location.Element(StationProgressXml.OutpostData));
        try { return action(); }
        finally { joinLayout = previous; }
    }

    private static void KeepJoinLayout(XElement __0)
    {
        if (joinLayout is not { } layout || __0.Element("MultiPlayerCampaign")?.Element("map") is not { } map) { return; }
        var location = StationProgressXml.Location(map, layout.Location);
        location.Element(StationProgressXml.OutpostData)?.Remove();
        if (layout.Data is { } data) { location.Add(new XElement(data)); }
    }

    private static bool KeepRoundModuleSelection() => !periodicCapture;
    private static bool KeepLiveGeometry(object __instance, Submarine outpost)
    {
        if (joinLayout is not null && Level.Loaded?.StartOutpost == outpost) { return false; }
        if (!periodicCapture || !movesPending) { return true; }
        // Serialize the physical layout and inventories as they stand. Only the stock
        // round boundary should move entities and rebuild live hallways.
        AccessTools.Method(RequireDlcType("OutpostBuilder"), "RefreshEntitiesInModules")
            .Invoke(null, [outpost, outpost.OutpostModules]);
        var layout = new XElement("Outpost");
        foreach (var module in outpost.OutpostModules) { module.Save(layout); }
        outpost.SaveToXElement(layout);
        AccessTools.Field(__instance.GetType(), "OutpostEntitiesElement").SetValue(__instance, layout);
        return false;
    }
}
