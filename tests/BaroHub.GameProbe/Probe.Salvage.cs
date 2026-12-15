using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using BaroHub.GameIntegration;
using Microsoft.Xna.Framework;

namespace BaroHub.GameProbe;

public sealed partial class Probe
{
    private static object VerifySunkHullRecovery(string output)
    {
        var directory = Directory.CreateDirectory(Path.Combine(output, "salvage")).FullName;
        var session = GameMain.GameSession!;
        var loser = Submarine.MainSub!;
        var winner = Submarine.Load(new SubmarineInfo(SubFile), unloadPrevious: false);
        winner.SetPosition(loser.WorldPosition + new Vector2(5000, -1500));
        const string sunkId = "sunk-hull";
        const string winnerId = "winning-hull";
        NativeVesselLoss.Stamp(loser.Info, sunkId);
        NativeVesselLoss.Stamp(winner.Info, winnerId);
        AddStoredMarker(loser, "wrench", 39);
        AddStoredMarker(loser, "screwdriver", 79);
        AddStoredMarker(winner, "crowbar", 51);
        string oldArchive = $"{Guid.NewGuid():N}.sub";
        string winnerArchive = $"{Guid.NewGuid():N}.sub";
        string oldHullFile = Path.Combine(directory, oldArchive);
        string winnerFile = Path.Combine(directory, winnerArchive);
        string oldSave = Path.Combine(directory, "pre-sink.save");
        NativeRoundCheckpoint.SaveVoyageHull(loser, oldHullFile);
        NativeRoundCheckpoint.SaveStationWithHull(session, oldSave, oldHullFile);

        using var master = new Master(Path.Combine(directory, "campaign.json"), new ProbeClock(),
            new NativeWorldSimulation(Path.Combine(directory, "checkpoints")), () => new Campaign
            {
                Cities = { ["site"] = new("site") }
            });
        var worker = master.OpenCity("site").Id;
        master.AcknowledgeWorld(worker, 0);
        master.RegisterPlayer("loser", worker, "loser");
        master.RegisterPlayer("winner", worker, "winner");
        master.LaunchVessel(sunkId, "loser", oldArchive);
        master.LaunchVessel(winnerId, "winner", winnerArchive);

        var level = Level.Loaded!;
        foreach (var port in DockingPort.List.Where(port => port.Item.Submarine == loser && port.Docked).ToArray())
        {
            port.Undock(applyEffects: false);
        }
        float x = loser.WorldPosition.X + 2000f;
        loser.SetPosition(new Vector2(x, level.GetBottomPosition(x).Y + loser.Borders.Height * 0.5f));
        loser.PhysicsBody.LinearVelocity = Vector2.Zero;
        var rooms = loser.GetHulls(alsoFromConnectedSubs: false);
        foreach (var room in rooms) { room.WaterVolume = 0.5f * room.Volume; }
        if (NativeVesselLoss.IsFloodedAndSunk(loser, level))
        {
            throw new InvalidOperationException("A partially flooded submarine was treated as a loss.");
        }
        foreach (var room in rooms) { room.WaterVolume = room.Volume; }
        if (!NativeVesselLoss.IsFloodedAndSunk(loser, level))
        {
            throw new InvalidOperationException("The fully flooded submarine resting at the seafloor was not detected.");
        }
        string recoveryArchive = $"{Guid.NewGuid():N}.sub";
        NativeVesselLoss.SaveRecoveryHull(loser, Path.Combine(directory, recoveryArchive));
        NativeVesselLoss.LeaveWreck(loser);
        master.RecordVesselLoss(worker, sunkId, 0, 0, loser.Info.Name);
        RequireMarker(loser, "screwdriver", 79, true);
        var salvage = loser.GetItems(alsoFromConnectedSubs: false).Single(item =>
            item.Prefab.Identifier.Value == "wrench" && Math.Abs(item.Condition - 39f) < 0.1f);
        var destination = winner.GetItems(alsoFromConnectedSubs: false)
            .Select(item => item.GetComponent<ItemContainer>()).OfType<ItemContainer>()
            .First(container => container.Inventory.TryPutItem(salvage, user: null, createNetworkEvent: false));
        if (!loser.Info.IsWreck || salvage.ParentInventory != destination.Inventory)
        {
            throw new InvalidOperationException("Wreck conversion removed the original cargo or prevented salvage.");
        }
        salvage.Submarine = winner;
        NativeRoundCheckpoint.SaveVoyageHull(winner, winnerFile);

        // A winning save can embed another boat through the stock linked-submarine
        // format. Emulate an old linked copy while retaining the freshly salvaged item.
        using (var winnerInfo = NativeRoundCheckpoint.ReadPlayerHull(winnerFile))
        using (var oldInfo = NativeRoundCheckpoint.ReadPlayerHull(oldHullFile))
        {
            var link = new XElement(oldInfo.SubmarineElement) { Name = "LinkedSubmarine" };
            winnerInfo.SubmarineElement.Add(link);
            winnerInfo.SaveAs(winnerFile);
        }
        var state = master.Snapshot();
        var recovered = ReopenOldSave(state);
        RequireMarker(recovered, "wrench", 39, true);
        RequireMarker(recovered, "crowbar", 51, true);
        RequireMarker(recovered, "screwdriver", 79, false);
        if (NativeVesselLoss.Identify(recovered.Info) != winnerId ||
            recovered.Info.SubmarineElement.Descendants("LinkedSubmarine").Any(element =>
                (string?)element.Attribute("barohubvesselid") == sunkId) ||
            Submarine.Loaded.Any(sub => NativeVesselLoss.Identify(sub.Info) == sunkId) ||
            Item.ItemList.Count(item => item.Prefab.Identifier.Value == "wrench" && Math.Abs(item.Condition - 39f) < 0.1f) != 1)
        {
            throw new InvalidOperationException("The old save restored a lost hull, a linked copy, or duplicate salvage.");
        }
        state.Vessels[winnerId] = state.Vessels[winnerId] with { WorkerId = null, Berth = "site" };
        LoadFilteredSave(state);
        if (session.SubmarineInfo.Name != NativeRoundCheckpoint.EmptyBerthName || session.OwnedSubmarines.Any(info => info.IsPlayer))
        {
            throw new InvalidOperationException("An old campaign save supplied a boat after the last playable hull was lost.");
        }
        string replacementId = $"recovered-{Path.GetFileNameWithoutExtension(recoveryArchive)}";
        state.Vessels[sunkId] = state.Vessels[sunkId] with { Loss = state.Vessels[sunkId].Loss! with { ReplacementId = replacementId } };
        state.Vessels.Add(replacementId, new Vessel(replacementId, "loser", worker, "site", recoveryArchive));
        var rebuilt = ReopenOldSave(state);
        if (NativeVesselLoss.Identify(rebuilt.Info) != replacementId || Submarine.Loaded.Any(sub => NativeVesselLoss.Identify(sub.Info) == sunkId))
        {
            throw new InvalidOperationException("Reloading the replacement failed to clear the previous wreck.");
        }
        RequireMarker(rebuilt, "wrench", 39, false);
        RequireMarker(rebuilt, "screwdriver", 79, false);
        _ = FindHelm(rebuilt);
        if (rebuilt.GetHulls(alsoFromConnectedSubs: false).Any(room => room.WaterVolume > 0f))
        {
            throw new InvalidOperationException("The replacement reopened with the wreck's flooding.");
        }
        return new { wreckStayedInRound = true, salvageKeptOnce = true, priorHullAndCargoBlocked = true, emptyBerth = true,
            recoveredHullClearedWreckAndOldCargo = true };

        Submarine ReopenOldSave(Campaign campaign)
        {
            LoadFilteredSave(campaign);
            session.StartRound(session.Map!.CurrentLocation.LevelData);
            return Submarine.MainSub!;
        }

        void LoadFilteredSave(Campaign campaign)
        {
            if (session.IsRunning) { session.EndRound("", CampaignMode.TransitionType.SaveAndReturnToSameLocation, endMissions: false); }
            Submarine.Unload();
            SaveUtil.LoadGame(CampaignDataPath.CreateRegular(oldSave));
            session = GameMain.GameSession!;
            if (!NativeVesselLoss.RemoveSunkHulls(session, campaign, worker, directory))
            {
                throw new InvalidOperationException("The old campaign was not filtered before the round opened.");
            }
        }
    }
}
