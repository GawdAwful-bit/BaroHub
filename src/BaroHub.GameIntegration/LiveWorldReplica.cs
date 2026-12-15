using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Barotrauma;

namespace BaroHub.GameIntegration;

public static class LiveWorldReplica
{
    public static void Apply(GameSession session, string savePath, long expectedShift, XElement? liveStation = null,
        string? previousSavePath = null)
    {
        var map = session.Map ?? throw new InvalidOperationException("Worker has no campaign map.");
        var campaign = session.Campaign ?? throw new InvalidOperationException("Worker has no campaign.");
        var published = ReadMap(savePath);
        if ((string?)published.Attribute("seed") != map.Seed ||
            (long?)published.Attribute("worldstepcount") != expectedShift ||
            expectedShift < map.WorldStepCount)
        {
            throw new InvalidDataException("The published map does not match the worker campaign or shift.");
        }

        int location = map.CurrentLocationIndex;
        int destination = map.SelectedLocationIndex;
        var loadedLevel = Level.Loaded;
        if (liveStation is not null && (int?)liveStation.Attribute("i") == location && loadedLevel?.Type == LevelData.LevelType.Outpost)
        {
            var station = StationProgressXml.Location(published, location);
            NativeStationCapture.ApplyConstructionProgress(map.CurrentLocation, station);
            StationProgressXml.KeepActiveStation(station, liveStation);
        }
        if (previousSavePath is not null)
        {
            var previous = ReadMap(previousSavePath);
            if ((string?)previous.Attribute("seed") == map.Seed && (long?)previous.Attribute("worldstepcount") == expectedShift)
            {
                var oldOutposts = previous.Elements("location").ToDictionary(old => (int)old.Attribute("i")!,
                    old => old.Element(StationProgressXml.OutpostData));
                int start = map.Locations.IndexOf(loadedLevel?.StartLocation);
                int end = map.Locations.IndexOf(loadedLevel?.EndLocation);
                // The DLC keeps its existing outpost object when this payload is omitted.
                // Keep native location and mission data in the snapshot even for unchanged outposts.
                foreach (var remote in published.Elements("location"))
                {
                    int index = (int)remote.Attribute("i")!;
                    if (index == location || index == destination || index == start || index == end) { continue; }
                    var data = remote.Element(StationProgressXml.OutpostData);
                    if (data is not null && oldOutposts.TryGetValue(index, out var old) && XNode.DeepEquals(data, old)) { data.Remove(); }
                }
            }
        }
        published.SetAttributeValue("currentlocation", location);
        published.SetAttributeValue("currentlocationconnection", null);
        published.SetAttributeValue("selectedlocation", destination);
        map.LoadState(campaign, published, showNotifications: false);
        if (map.SelectedLocationIndex != destination) { map.SelectLocation(destination); }
        if (map.CurrentLocationIndex != location || map.WorldStepCount != expectedShift || Level.Loaded != loadedLevel)
        {
            throw new InvalidOperationException("Applying world state changed the worker's local round.");
        }
        if (campaign is MultiPlayerCampaign multiplayer)
        {
            multiplayer.IncrementLastUpdateIdForFlag(MultiPlayerCampaign.NetFlags.MapAndMissions);
        }
    }

    public static XElement ReadMap(string path)
    {
        using var file = File.OpenRead(path);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var reader = new BinaryReader(gzip, Encoding.Unicode);
        Span<byte> skipped = stackalloc byte[8192];
        while (true)
        {
            int nameLength = reader.ReadInt32();
            if (nameLength is < 1 or > 255) { throw new InvalidDataException("Invalid campaign archive entry name."); }
            string name = Encoding.Unicode.GetString(reader.ReadBytes(nameLength * sizeof(char)));
            int size = reader.ReadInt32();
            if (size is < 0 or > 128 * 1024 * 1024) { throw new InvalidDataException("Invalid campaign archive entry size."); }
            if (name.Equals("gamesession.xml", StringComparison.OrdinalIgnoreCase))
            {
                var bytes = reader.ReadBytes(size);
                if (bytes.Length != size) { throw new EndOfStreamException("Campaign XML is incomplete."); }
                using var xml = XmlReader.Create(new MemoryStream(bytes, writable: false), new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit
                });
                return XDocument.Load(xml).Root?.Element("MultiPlayerCampaign")?.Element("map")
                    ?? throw new InvalidDataException("Checkpoint has no multiplayer map.");
            }
            while (size > 0)
            {
                int count = Math.Min(size, skipped.Length);
                reader.BaseStream.ReadExactly(skipped[..count]);
                size -= count;
            }
        }
    }
}
