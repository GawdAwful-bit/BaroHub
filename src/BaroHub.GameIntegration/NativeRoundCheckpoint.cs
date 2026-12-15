using System.Xml.Linq;
using Barotrauma;
using HarmonyLib;

namespace BaroHub.GameIntegration;

public static class NativeRoundCheckpoint
{
    private static readonly System.Reflection.FieldInfo LastSaveId = AccessTools.Field(typeof(MultiPlayerCampaign), "lastSaveID");
    private static readonly System.Reflection.FieldInfo StoresChanged = AccessTools.Field(typeof(MultiPlayerCampaign), "storesChangedSinceSave");
    public const string EmptyBerthName = "BaroHub Empty Berth";

    public static string Resolve(string directory, string name, string extension)
    {
        if (!name.EndsWith(extension, StringComparison.Ordinal) ||
            !Guid.TryParseExact(Path.GetFileNameWithoutExtension(name), "N", out _) || name != Path.GetFileName(name))
        {
            throw new InvalidDataException("Invalid round checkpoint name.");
        }
        return Path.Combine(directory, name);
    }

    public static void SelectVoyageHull(GameSession session, string path)
        => SelectHull(session, ReadPlayerHull(path));

    public static SubmarineInfo ReadPlayerHull(string path)
    {
        var hull = new SubmarineInfo(path);
        if (hull.IsFileCorrupted || !hull.IsPlayer || !hull.SubmarineElement.Elements().Any())
        {
            throw new InvalidDataException("The departure checkpoint does not contain a playable submarine.");
        }
        return hull;
    }

    public static void SaveVoyageHull(Submarine vessel, string path, List<string>? deferredFlush = null)
    {
        if (!vessel.Info.IsPlayer) { throw new InvalidOperationException("Only an active player hull can be archived for travel."); }
        using var checkpoint = new SubmarineInfo(vessel)
        {
            Name = Path.GetFileNameWithoutExtension(path),
            FilePath = path
        };
        NativeVesselLoss.CarryIdentity(vessel, checkpoint.SubmarineElement);
        checkpoint.SubmarineElement.SetAttributeValue("barohubdisplayname",
            (string?)vessel.Info.SubmarineElement.Attribute("barohubdisplayname") ?? vessel.Info.DisplayName.Value);
        checkpoint.SaveAs(path);
        FlushOrDefer(path, deferredFlush);
    }

    public static void SelectEmptyBerth(GameSession session, string savePath)
    {
        var berth = CreateEmptyBerth(savePath);
        berth.SaveAs(berth.FilePath);
        SelectHull(session, berth);
    }

    private static SubmarineInfo CreateEmptyBerth(string savePath)
    {
        // A native campaign needs a primary file. The empty berth has no docked player hull,
        // controls or cargo.
        return new SubmarineInfo(Path.Combine(Path.GetDirectoryName(savePath)!, EmptyBerthName + ".sub"),
            element: new XElement("Submarine", new XAttribute("name", EmptyBerthName),
                new XAttribute("type", "OutpostModule"), new XAttribute("gameversion", GameMain.Version),
                new XElement("Hull", new XAttribute("ID", 1), new XAttribute("rect", "0,64,64,64"))));
    }

    public static void SaveVacatedStation(GameSession session, string path, XElement? stationLayout = null,
        List<string>? deferredFlush = null) =>
        SaveStation(session, path, CreateEmptyBerth(path), stationLayout, deferredFlush);

    public static void SaveStationWithHull(GameSession session, string path, string hullPath, XElement? stationLayout = null,
        List<string>? deferredFlush = null)
    {
        using var nextHull = ReadPlayerHull(hullPath);
        SaveStation(session, path, nextHull, stationLayout, deferredFlush);
    }

    private static void SaveStation(GameSession session, string path, SubmarineInfo nextHull, XElement? stationLayout,
        List<string>? deferredFlush)
    {
        if (GameMain.GameSession != session || !session.IsRunning || Level.Loaded?.StartOutpost is null)
        {
            throw new InvalidOperationException("An active station is required to save its restart checkpoint.");
        }
        var previous = session.SubmarineInfo;
        var knownHulls = session.OwnedSubmarines.ToArray();
        var gamePath = session.DataPath;
        var campaign = session.Campaign as MultiPlayerCampaign;
        var saveId = stationLayout is null ? null : LastSaveId.GetValue(campaign);
        var storesChanged = stationLayout is null ? null : StoresChanged.GetValue(campaign);
        try
        {
            SelectHull(session, nextHull);
            if (stationLayout is not null) { session.DataPath = CampaignDataPath.CreateRegular(path); }
            NativeStationCapture.SaveJoinArchive(CampaignDataPath.CreateRegular(path), stationLayout);
            if (new FileInfo(path).Length == 0) { throw new IOException("Barotrauma wrote an empty station checkpoint."); }
            FlushOrDefer(path, deferredFlush);
        }
        finally
        {
            session.SubmarineInfo = previous;
            session.OwnedSubmarines.Clear();
            session.OwnedSubmarines.AddRange(knownHulls);
            if (stationLayout is not null)
            {
                // A recovery copy is separate from the save being served to players in this round.
                session.DataPath = gamePath;
                LastSaveId.SetValue(campaign, saveId);
                StoresChanged.SetValue(campaign, storesChanged);
            }
        }
        var round = SaveUtil.DecompressSaveAndLoadGameSessionDoc(path)?.Root;
        if ((string?)round?.Attribute("submarine") != nextHull.Name ||
            (int?)round?.Element("MultiPlayerCampaign")?.Element("map")?.Attribute("currentlocation") != session.Map!.CurrentLocationIndex)
        {
            throw new IOException("The station checkpoint does not contain the selected hull and station.");
        }
    }

    private static void FlushOrDefer(string path, List<string>? deferredFlush)
    {
        if (deferredFlush is null) { FlushArchive(path); }
        else { deferredFlush.Add(path); }
    }

    public static void FlushArchive(string path)
    {
        using var saved = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        saved.Flush(flushToDisk: true);
    }

    private static void SelectHull(GameSession session, SubmarineInfo hull)
    {
        session.SubmarineInfo = hull;
        session.OwnedSubmarines.Clear();
        session.OwnedSubmarines.Add(hull);
    }
}
