using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Voronoi2;

namespace BaroHub.GameIntegration;

public static class NativeVesselLoss
{
    private const string VesselAttribute = "barohubvesselid";

    public static string? Identify(SubmarineInfo? info) => (string?)info?.SubmarineElement?.Attribute(VesselAttribute);

    public static void Stamp(SubmarineInfo info, string vesselId) => info.SubmarineElement.SetAttributeValue(VesselAttribute, vesselId);

    public static void CarryIdentity(Submarine hull, XElement element)
    {
        if (Identify(hull.Info) is { } id) { element.SetAttributeValue(VesselAttribute, id); }
    }

    public static bool IsSunk(Campaign state, Guid workerId, SubmarineInfo info)
        => info.IsWreck || FindLoss(state, workerId, info.SubmarineElement, info.Name, info.FilePath) is not null;

    private static VesselLoss? FindLoss(Campaign state, Guid workerId, XElement? element, string? name, string? path)
    {
        if ((string?)element?.Attribute(VesselAttribute) is { } id) { return state.Vessels.GetValueOrDefault(id)?.Loss; }
        return state.Vessels.Values.Select(vessel => vessel.Loss).FirstOrDefault(loss => loss is not null &&
            (loss.ArchivedHulls.Contains(name + ".sub", StringComparer.OrdinalIgnoreCase) ||
                loss.ArchivedHulls.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase) ||
                loss.WorkerId == workerId && string.Equals(loss.NativeName, name, StringComparison.OrdinalIgnoreCase)));
    }

    public static bool IsBelowSalvageDepth(Submarine hull) => hull.WorldPosition.Y < Level.MaxEntityDepth;

    public static bool IsFloodedAndSunk(Submarine hull, Level level)
    {
        if (hull.DockedTo.Any(other => other.Info.IsOutpost || other.Info.IsOutpostModule)) { return false; }
        float distanceAboveSeafloor = hull.WorldPosition.Y - level.GetBottomPosition(hull.WorldPosition.X).Y;
        bool onSeafloor = Math.Abs(hull.PhysicsBody.LinearVelocity.Y) <= 0.25f &&
            (distanceAboveSeafloor <= hull.Borders.Height || RestsOnTerrain(hull));
        if (!hull.AtDamageDepth && !onSeafloor) { return false; }
        var compartments = hull.GetHulls(alsoFromConnectedSubs: false);
        float capacity = compartments.Sum(room => room.Volume);
        return capacity > 0 && compartments.Sum(room => Math.Min(room.WaterVolume, room.Volume)) >= capacity * 0.9f;
    }

    private static bool RestsOnTerrain(Submarine hull)
    {
        var body = hull.PhysicsBody;
        for (var edge = body.FarseerBody.ContactList; edge is not null; edge = edge.Next)
        {
            if (edge.Other?.UserData is not VoronoiCell || edge.Contact is not { Enabled: true, IsTouching: true } contact) { continue; }
            contact.GetWorldManifold(out _, out var points);
            if (points[0].Y < body.SimPosition.Y) { return true; }
        }
        return false;
    }

    public static void LeaveWreck(Submarine hull)
    {
        foreach (var port in DockingPort.List.Where(port => port.Item.Submarine == hull && port.Docked).ToArray())
        {
            port.Undock(applyEffects: true);
        }
        hull.MakeWreck();
    }

    public static void SaveRecoveryHull(Submarine hull, string path)
    {
        using var info = new SubmarineInfo(hull);
        var element = info.SubmarineElement;
        var salvage = hull.GetItems(alsoFromConnectedSubs: false).Where(item =>
            item.ParentInventory is not null || item.GetComponent<Pickable>() is not null).Select(item => (int)item.ID).ToHashSet();
        element.Elements().Where(entity => entity.Name.LocalName.Equals("Item", StringComparison.OrdinalIgnoreCase) &&
            salvage.Contains((int?)entity.Attribute("ID") ?? -1)).Remove();
        element.Elements("LinkedSubmarine").Remove();
        foreach (var container in element.Descendants().Where(entity => entity.Name.LocalName.Equals("ItemContainer", StringComparison.OrdinalIgnoreCase)))
        {
            container.Attribute("contained")?.Remove();
        }
        foreach (var room in element.Elements("Hull")) { room.Attribute("water")?.Remove(); }
        foreach (var wall in element.Elements("Structure")) { wall.Elements("Section").Remove(); }
        Stamp(info, $"recovered-{Path.GetFileNameWithoutExtension(path)}");
        info.Type = SubmarineType.Player;
        element.SetAttributeValue("type", nameof(SubmarineType.Player));
        element.SetAttributeValue("class", hull.Info.SubmarineClass.ToString());
        info.InitialSuppliesSpawned = true;
        element.SetAttributeValue("initialsuppliesspawned", true);
        info.SaveAs(path);
        using var saved = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        saved.Flush(flushToDisk: true);
    }

    public static bool RemoveSunkHulls(GameSession session, Campaign state, Guid workerId, string? fleetDirectory = null,
        bool replacePrimary = false)
    {
        bool changed = session.OwnedSubmarines.RemoveAll(hull => IsSunk(state, workerId, hull)) != 0;
        for (int i = 0; i < session.OwnedSubmarines.Count; i++)
        {
            var before = session.OwnedSubmarines[i];
            var after = WithoutSunkLinks(before, session, state, workerId);
            if (before == after) { continue; }
            if (session.SubmarineInfo == before) { session.SubmarineInfo = after; }
            session.OwnedSubmarines[i] = after;
            changed = true;
        }
        if (!IsSunk(state, workerId, session.SubmarineInfo))
        {
            var before = session.SubmarineInfo;
            session.SubmarineInfo = WithoutSunkLinks(before, session, state, workerId);
            changed |= before != session.SubmarineInfo;
        }
        if (!replacePrimary && !IsSunk(state, workerId, session.SubmarineInfo)) { return changed; }

        var primary = session.SubmarineInfo;
        var replacementId = FindLoss(state, workerId, primary.SubmarineElement, primary.Name, primary.FilePath)?.ReplacementId;
        session.OwnedSubmarines.Remove(session.SubmarineInfo);

        // Prefer a surviving hull that this worker actually hosts. A legacy archive
        // can refer to the losing primary hull even when another player survived.
        var survivors = state.Vessels.Values.Where(vessel => vessel.WorkerId == workerId && vessel.Loss is null)
            .OrderByDescending(vessel => vessel.Id == replacementId).ThenBy(vessel => vessel.Id, StringComparer.Ordinal);
        foreach (var vessel in survivors)
        {
            if (session.OwnedSubmarines.FirstOrDefault(info => Identify(info) == vessel.Id) is { } owned)
            {
                session.SubmarineInfo = owned;
                return true;
            }
            if (fleetDirectory is null || string.IsNullOrWhiteSpace(vessel.Checkpoint)) { continue; }
            string path = NativeRoundCheckpoint.Resolve(fleetDirectory, vessel.Checkpoint, ".sub");
            if (!File.Exists(path)) { continue; }
            var recovered = NativeRoundCheckpoint.ReadPlayerHull(path);
            if (IsSunk(state, workerId, recovered)) { continue; }
            Stamp(recovered, vessel.Id);
            recovered = WithoutSunkLinks(recovered, session, state, workerId);
            session.SubmarineInfo = recovered;
            session.OwnedSubmarines.Add(recovered);
            return true;
        }
        NativeRoundCheckpoint.SelectEmptyBerth(session, session.DataPath.SavePath);
        return true;
    }

    private static SubmarineInfo WithoutSunkLinks(SubmarineInfo info, GameSession session, Campaign state, Guid workerId)
    {
        if (info.SubmarineElement is not { } source) { return info; }
        var links = source.Descendants("LinkedSubmarine");
        if (!links.Any(IsSunkLink)) { return info; }
        var content = new XElement(source);
        content.Descendants("LinkedSubmarine").Where(IsSunkLink).Remove();
        string file = Path.Combine(Path.GetDirectoryName(session.DataPath.SavePath)!, $"{Guid.NewGuid():N}.sub");
        using var filtered = new SubmarineInfo(file, element: content);
        filtered.SaveAs(file);
        return new SubmarineInfo(file);

        bool IsSunkLink(XElement element) =>
            string.Equals((string?)element.Attribute("type"), nameof(SubmarineType.Wreck), StringComparison.OrdinalIgnoreCase) ||
            FindLoss(state, workerId, element, (string?)element.Attribute("name"), (string?)element.Attribute("filepath")) is not null;
    }
}
