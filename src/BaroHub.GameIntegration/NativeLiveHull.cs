using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace BaroHub.GameIntegration;

// Compiled against each game's native assembly. Both sides run the same loader
// with the server's explicitly assigned submarine ID and map entity offset.
public static class NativeLiveHull
{
    public const int MaximumArchiveBytes = 2 * 1024 * 1024;

    public static SubmarineInfo ReadArchive(byte[] archive)
    {
        if (archive.Length == 0 || archive.Length > MaximumArchiveBytes)
        {
            throw new InvalidDataException("The submarine archive is outside the live entry size limit.");
        }
        using var bytes = new MemoryStream(archive, writable: false);
        using var gzip = new GZipStream(bytes, CompressionMode.Decompress);
        using var reader = XmlReader.Create(gzip, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            MaxCharactersInDocument = 16 * 1024 * 1024
        });
        var element = XDocument.Load(reader).Root;
        if (element is null || element.Name.LocalName != "Submarine" ||
            !element.Elements().Any(node => node.Name.LocalName.Equals("Hull", StringComparison.OrdinalIgnoreCase)) ||
            element.Descendants().Any(node => node.Name.LocalName.Equals("LinkedSubmarine", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException("Occupied voyages accept standalone player hulls. Linked submarines must travel separately.");
        }
        var info = new SubmarineInfo("BaroHub-Voyage.sub", element: element);
        if (!info.IsPlayer || !float.IsFinite(info.Dimensions.X) || !float.IsFinite(info.Dimensions.Y) ||
            info.Dimensions.X <= 0 || info.Dimensions.Y <= 0)
        {
            throw new InvalidDataException("The incoming submarine has invalid dimensions or type.");
        }
        return info;
    }

    public static (ushort HullId, ushort Offset) Allocate(SubmarineInfo info, int minimumOffset = 1,
        IReadOnlySet<ushort>? retiredIds = null)
    {
        int offset = Entity.GetEntities().Where(entity => entity is not Submarine && entity.ID <= Entity.ReservedIDStart)
            .Select(entity => (int)entity.ID)
            .DefaultIfEmpty().Max() + 1;
        offset = Math.Max(offset, minimumOffset);
        int lastMapId = EndOfRange(info, offset);
        int hullId = Entity.ReservedIDStart - 128;
        while (hullId > lastMapId && (Entity.FindEntityByID((ushort)hullId) is not null ||
            retiredIds?.Contains((ushort)hullId) == true)) { hullId--; }
        if (hullId <= lastMapId) { throw new InvalidOperationException("This round has no free entity IDs for another submarine."); }
        return ((ushort)hullId, (ushort)offset);
    }

    public static int EndOfRange(SubmarineInfo info, int offset) => offset + info.SubmarineElement.Elements().Count() + 16;

    public static void Retire(GameSession session, Submarine hull, Submarine? replacement, Vector2 dockPosition)
    {
        if (hull == Submarine.MainSub && replacement is null)
        {
            throw new InvalidOperationException("The resident hull must be loaded before removing the primary submarine.");
        }
        foreach (var port in DockingPort.List.Where(port => port.Item.Submarine == hull && port.Docked).ToArray())
        {
            port.Undock(applyEffects: false);
        }
        foreach (var character in Character.CharacterList.Where(character =>
            character.Submarine == hull || character.CurrentHull?.Submarine == hull).ToArray())
        {
            character.TeleportTo(dockPosition);
        }
        if (Submarine.MainSub == hull) { Submarine.MainSub = replacement; }
        if (session.Submarine == hull) { session.Submarine = replacement; }
        foreach (var entity in MapEntity.MapEntityList.Where(entity => entity.Submarine == hull).ToArray())
        {
            if (entity.Removed) { continue; }
            if (entity is Item item && item.GetRootInventoryOwner() is Character carrier)
            {
                item.Submarine = carrier.Submarine;
                continue;
            }
            entity.Remove();
        }
        hull.Remove();
    }

    public static Submarine Load(SubmarineInfo info, ushort hullId, ushort offset, Vector2 position, bool flipped)
    {
        int lastMapId = EndOfRange(info, offset);
        if (offset == 0 || hullId <= lastMapId || hullId > Entity.ReservedIDStart || Entity.FindEntityByID(hullId) is not null ||
            Entity.GetEntities().Any(entity => entity.ID >= offset && entity.ID <= lastMapId))
        {
            throw new InvalidOperationException("The incoming submarine's native entity IDs are already in use.");
        }
        if (!float.IsFinite(position.X) || !float.IsFinite(position.Y))
        {
            throw new InvalidDataException("The incoming submarine has an invalid position.");
        }
        var patches = new Harmony("barohub.voyage.entity-ids");
        var hullIdMethod = AccessTools.DeclaredMethod(typeof(Submarine), "DetermineID");
        var offsetMethod = AccessTools.DeclaredMethod(typeof(IdRemap), "DetermineNewOffset");
        assignedHull = hullId;
        assignedOffset = offset;
        try
        {
            patches.Patch(hullIdMethod, prefix: new HarmonyMethod(typeof(NativeLiveHull), nameof(SetHullId)));
            patches.Patch(offsetMethod, prefix: new HarmonyMethod(typeof(NativeLiveHull), nameof(SetOffset)));
            var hull = Submarine.Load(info, unloadPrevious: false);
            if (hull.ID != hullId || hull.IdOffset != offset)
            {
                throw new InvalidOperationException("Barotrauma assigned different IDs to the live hull.");
            }
            if (flipped) { hull.FlipX(); }
            hull.SetPosition(position);
            hull.TeamID = CharacterTeamType.Team1;
            foreach (var item in hull.GetItems(alsoFromConnectedSubs: false))
            {
                foreach (var wifi in item.GetComponents<WifiComponent>()) { wifi.TeamID = hull.TeamID; }
                if (item.GetComponent<Steering>() is not { } helm) { continue; }
                helm.AutoPilot = false;
                helm.TargetVelocity = Vector2.Zero;
            }
            return hull;
        }
        finally
        {
            patches.UnpatchSelf();
        }
    }

    private static ushort assignedHull;
    private static ushort assignedOffset;
    private static bool SetHullId(ref ushort __result) { __result = assignedHull; return false; }
    private static bool SetOffset(ref ushort __result) { __result = assignedOffset; return false; }
}
