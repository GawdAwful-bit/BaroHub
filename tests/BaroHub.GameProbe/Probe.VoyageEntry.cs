using Barotrauma;
using BaroHub.GameIntegration;
using Microsoft.Xna.Framework;

namespace BaroHub.GameProbe;

public sealed partial class Probe
{
    private static object VerifyLiveVoyageEntry(GameSession session, string output)
    {
        var original = Submarine.MainSub!;
        var level = Level.Loaded!;
        var server = GameMain.Server;
        string archivePath = Path.Combine(output, $"{Guid.NewGuid():N}.sub");
        AddStoredMarker(original, "wrench", 32);
        NativeRoundCheckpoint.SaveVoyageHull(original, archivePath);
        using var info = NativeLiveHull.ReadArchive(File.ReadAllBytes(archivePath));
        var front = NativeVoyageEntry.FindClearSpawn(level, info.Dimensions, fromStart: true)
            ?? throw new InvalidOperationException("The native route had no clear spawn by its start.");
        var opposite = NativeVoyageEntry.FindClearSpawn(level, info.Dimensions, fromStart: false)
            ?? throw new InvalidOperationException("The native route had no clear spawn by its other end.");
        if (Vector2.DistanceSquared(front, level.StartPosition) >= Vector2.DistanceSquared(front, level.EndPosition) ||
            Vector2.DistanceSquared(opposite, level.EndPosition) >= Vector2.DistanceSquared(opposite, level.StartPosition))
        {
            throw new InvalidOperationException("Occupied voyage entry picked the wrong end of the route.");
        }
        var half = info.Dimensions * 0.5f + new Vector2(300f);
        var previous = original.WorldPosition;
        var docked = Barotrauma.Items.Components.DockingPort.List.FirstOrDefault(port =>
            port.Item.Submarine == original && port.Docked);
        var stationPort = docked?.DockingTarget;
        docked?.Undock(applyEffects: false);
        original.SetPosition(opposite);
        if (NativeVoyageEntry.IsClear(level, opposite, half))
        {
            throw new InvalidOperationException("An occupied voyage spawn accepted a colliding submarine.");
        }
        original.SetPosition(previous);
        if (!NativeVoyageEntry.IsClear(level, opposite, half))
        {
            throw new InvalidOperationException("The voyage spawn did not become clear after the blocking hull moved.");
        }

        var (id, offset) = NativeLiveHull.Allocate(info);
        var incoming = NativeLiveHull.Load(info, id, offset, opposite, flipped: true);
        RequireMarker(incoming, "wrench", 32, true);
        var originalHelm = FindHelm(original);
        var incomingHelm = FindHelm(incoming);
        originalHelm.TargetVelocity = new Vector2(42, 0);
        incomingHelm.TargetVelocity = new Vector2(-66, 0);
        if (incomingHelm.TargetVelocity.X != -66 || originalHelm.TargetVelocity.X != 42 ||
            Submarine.MainSub != original || session.Submarine != original || Level.Loaded != level || GameMain.Server != server)
        {
            throw new InvalidOperationException("The arrival replaced the live voyage or shared the resident crew's helm.");
        }
        var ids = MapEntity.MapEntityList.Where(entity => entity.Submarine == incoming).Select(entity => entity.ID).Order().ToArray();
        var station = level.StartOutpost ?? level.EndOutpost ?? throw new InvalidOperationException("The fixture requires an outpost.");
        Vector2 dockPosition = station.GetHulls(alsoFromConnectedSubs: false).First().WorldPosition;
        NativeLiveHull.Retire(session, incoming, original, dockPosition);
        if (!incoming.Removed || Entity.FindEntityByID(id) is not null || Submarine.MainSub != original)
        {
            throw new InvalidOperationException("Retiring the second submarine changed the resident crew's hull.");
        }
        incoming = NativeLiveHull.Load(info, id, offset, opposite, flipped: true);
        if (!ids.SequenceEqual(MapEntity.MapEntityList.Where(entity => entity.Submarine == incoming).Select(entity => entity.ID).Order()))
        {
            throw new InvalidOperationException("The replicated hull did not reconstruct the same native entity IDs.");
        }
        Submarine.MainSub = session.Submarine = incoming;
        NativeLiveHull.Retire(session, incoming, original, dockPosition);
        if (!incoming.Removed || Submarine.MainSub != original || session.Submarine != original ||
            Level.Loaded != level || GameMain.Server != server || original.Removed)
        {
            throw new InvalidOperationException("Retiring the primary hull restarted the voyage or lost the other hull.");
        }
        RequireMarker(original, "wrench", 32, true);
        if (docked is not null && stationPort is not null)
        {
            docked.Dock(stationPort);
            docked.Lock(isNetworkMessage: false, applyEffects: false);
        }
        return new { blockedEntryWaited = true, eitherEnd = true, matchedEntityIds = true, independentHelms = true,
            splitPrimaryAndSecondary = true, sameRound = true };
    }
}
