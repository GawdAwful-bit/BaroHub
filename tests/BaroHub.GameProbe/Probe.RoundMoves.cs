using Barotrauma;

namespace BaroHub.GameProbe;

public sealed partial class Probe
{
    private static object VerifySameCampaignRoundPath(string save)
    {
        SaveUtil.LoadGame(CampaignDataPath.CreateRegular(save));
        var session = GameMain.GameSession;
        var server = GameMain.Server;
        var map = session.Map!;
        var origin = map.CurrentLocation;
        var route = origin.Connections.First(connection => !connection.Locked && connection.OtherLocation(origin).HasOutpost());
        var destination = route.OtherLocation(origin);
        int shift = map.WorldStepCount;
        int shipAge = FindShipment(map).WorldStepsSinceUnlocked;
        session.StartRound(origin.LevelData);
        var original = Submarine.MainSub;
        AddStoredMarker(original, "crowbar", 47);
        map.SelectLocation(destination);
        bool mirror = route.Locations[0] != origin;
        if (session.Campaign!.GetAvailableTransition() != CampaignMode.TransitionType.LeaveLocation)
        {
            throw new InvalidOperationException("The native campaign did not recognize the departure route.");
        }
        EndAndSave(CampaignMode.TransitionType.LeaveLocation);
        session.StartRound(route.LevelData, mirrorLevel: mirror);
        RequireMarker(Submarine.MainSub, "crowbar", 47, true);
        if (Level.Loaded?.EndLocation != destination)
        {
            throw new InvalidOperationException("The native voyage did not lead to its selected station.");
        }
        var occupiedVoyage = VerifyLiveVoyageEntry(session, Path.GetDirectoryName(save)!);
        EndAndSave(CampaignMode.TransitionType.ProgressToNextLocation);
        session.StartRound(destination.LevelData);
        var docked = Submarine.MainSub;
        RequireMarker(docked, "crowbar", 47, true);
        if (GameMain.Server != server || GameMain.GameSession != session || map.CurrentLocation != destination ||
            Level.Loaded?.StartOutpost is not { } station || !docked.DockedTo.Contains(station) ||
            docked.Info.Name != original.Info.Name || map.WorldStepCount != shift || FindShipment(map).WorldStepsSinceUnlocked != shipAge)
        {
            throw new InvalidOperationException("The native round cycle did not preserve the server, campaign, hull, or master shift.");
        }
        return new { sameCampaign = true, sameServer = true, docked = true, storedCargoCondition = 47, shift, occupiedVoyage,
            origin = map.Locations.IndexOf(origin), destination = map.CurrentLocationIndex };

        void EndAndSave(CampaignMode.TransitionType transition)
        {
            session.EndRound("", transition);
            if (transition == CampaignMode.TransitionType.ProgressToNextLocation) { map.MoveToNextLocation(); }
            session.SubmarineInfo = new SubmarineInfo(session.Submarine);
            SaveUtil.SaveGame(session.DataPath);
            Submarine.Unload();
        }
    }
}
