using Barotrauma;
using Barotrauma.Items.Components;
using HarmonyLib;

namespace BaroHub.GameIntegration;

public sealed record StationHullSwap(Submarine Incoming, SubmarineInfo OutgoingCheckpoint);

// Game-thread adapter for a station worker. Remote clients need the same hull and entity IDs
// before this operation is enabled in a player-facing session.
public static class StationHullSwitcher
{
    private static ushort nextDynamicId = Entity.ReservedIDStart;

    public static StationHullSwap Swap(GameSession session, Submarine outgoing, SubmarineInfo parked, DockingPort berth)
    {
        if (GameMain.GameSession != session || !session.IsRunning ||
            berth.Item.Submarine is not { } station || !station.Info.IsOutpost ||
            !outgoing.Info.IsPlayer || !parked.IsPlayer ||
            berth.DockingTarget is not { } oldPort || oldPort.Item.Submarine != outgoing ||
            outgoing.DockedTo.Any(sub => sub != station) || IsOccupied(outgoing))
        {
            throw new InvalidOperationException("Only an unoccupied player hull at this live berth can be swapped.");
        }

        var checkpoint = new SubmarineInfo(outgoing);
        var incoming = LoadInLiveLevel(parked);
        var position = outgoing.WorldPosition;
        try
        {
            incoming.TeamID = outgoing.TeamID;
            var incomingPort = DockingPort.List.Where(port => port.Item.Submarine == incoming && !port.IsHorizontal)
                .OrderByDescending(port => port.MainDockingPort).ThenByDescending(port => port.Item.WorldPosition.Y)
                .FirstOrDefault() ?? throw new InvalidOperationException("The parked hull has no compatible vertical docking port.");
            berth.Undock(applyEffects: false);
            incoming.SetPosition(DockingPort.GetSubPositionForDockingFromBelow(incomingPort, berth));
            incomingPort.Dock(berth);
            incomingPort.Lock(isNetworkMessage: false, applyEffects: false);
            if (berth.DockingTarget != incomingPort)
            {
                throw new InvalidOperationException("The replacement hull could not dock at the berth.");
            }
        }
        catch
        {
            if (berth.DockingTarget?.Item.Submarine == incoming) { berth.Undock(applyEffects: false); }
            RemoveUnoccupiedHull(incoming);
            if (!berth.Docked)
            {
                outgoing.SetPosition(position);
                oldPort.Dock(berth);
                oldPort.Lock(isNetworkMessage: false, applyEffects: false);
            }
            throw;
        }

        bool wasPrimary = Submarine.MainSub == outgoing;
        bool wasSecondary = Submarine.AnotherMainSub == outgoing;
        RemoveUnoccupiedHull(outgoing);
        if (wasPrimary) { Submarine.MainSub = incoming; }
        if (wasSecondary) { Submarine.AnotherMainSub = incoming; }
        if (session.Submarine == outgoing)
        {
            session.Submarine = incoming;
            session.SubmarineInfo = parked;
        }
        return new StationHullSwap(incoming, checkpoint);
    }

    public static void RemoveUnoccupiedHull(Submarine sub)
    {
        if (sub.DockedTo.Any() || IsOccupied(sub))
        {
            throw new InvalidOperationException("The hull must be undocked and unoccupied before removal.");
        }
        foreach (var entity in MapEntity.MapEntityList.Where(entity => entity.Submarine == sub).ToArray())
        {
            if (!entity.Removed) { entity.Remove(); }
        }
        sub.Remove();
    }

    public static bool IsOccupied(Submarine sub) => Character.CharacterList.Any(character =>
        character.Submarine == sub || character.CurrentHull?.Submarine == sub);

    private static Submarine LoadInLiveLevel(SubmarineInfo info)
    {
        // The stock constructor derives submarine IDs from the number of currently loaded
        // hulls. Removing a hull from the middle can make the next ID collide with a live hull.
        var method = AccessTools.Method(typeof(Submarine), "DetermineID");
        var harmony = new Harmony("barohub.station.dynamic-hulls");
        harmony.Patch(method, prefix: new HarmonyMethod(typeof(StationHullSwitcher), nameof(AllocateDynamicId)));
        try
        {
            return Submarine.Load(info, unloadPrevious: false);
        }
        finally
        {
            harmony.Unpatch(method, HarmonyPatchType.Prefix, harmony.Id);
        }
    }

    private static bool AllocateDynamicId(ref ushort __result)
    {
        while (nextDynamicId > Entity.NullEntityID && Entity.FindEntityByID(nextDynamicId) is not null)
        {
            nextDynamicId--;
        }
        if (nextDynamicId == Entity.NullEntityID) { throw new InvalidOperationException("No ID for the replacement hull."); }
        __result = nextDynamicId--;
        return false;
    }
}
