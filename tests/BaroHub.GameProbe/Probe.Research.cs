using System.Globalization;
using System.Xml.Linq;
using BaroHub.GameIntegration;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace BaroHub.GameProbe;

public sealed partial class Probe
{
    private static object VerifyPersonalResearch(string source, string output)
    {
        string world = Directory.CreateDirectory(Path.Combine(output, "research-world")).FullName;
        string checkpoints = Directory.CreateDirectory(Path.Combine(world, "checkpoints")).FullName;
        string stations = Directory.CreateDirectory(Path.Combine(world, "stations")).FullName;
        const string checkpoint = "world-research.save";
        using var stage = new ProbeArchive(source);
        var campaign = stage.Document.Root!.Element("MultiPlayerCampaign")!;
        var map = campaign.Element("map")!;
        var cities = map.Elements("location").Where(location => location.Element("PersistentOutpostData")?
            .Element("ResourceManager") is not null).Take(4).ToArray();
        if (cities.Length != 4) { throw new InvalidOperationException("Probe needs four native outposts with resources."); }
        var ids = cities.Select(city => (string)city.Attribute("i")!).ToArray();
        map.Element("discovered")!.SetAttributeValue("indices", string.Join(',', ids));
        campaign.SetAttributeValue("LastAssignedUniqueId", 7000);
        for (int i = 0; i < cities.Length; i++)
        {
            var data = cities[i].Element("PersistentOutpostData")!;
            data.Elements("ResourceGenerator").Remove();
            data.SetAttributeValue("IsPlayerOwned", true);
            if (i == 2) { continue; } // B has a selected project but no facilities of their own.
            data.Add(new XElement("ResourceGenerator", new XAttribute("UniqueId", 7001 + i),
                new XAttribute("IsActive", true), new XAttribute("ItemPrefabIdentifier", "outpostmanagerworkstation"),
                new XAttribute("ItemComponentName", "WorkstationComponent"), new XAttribute("ItemComponentIndex", 0)));
        }
        stage.Write(Path.Combine(checkpoints, checkpoint));
        var clock = new ProbeClock();
        var simulator = new NativeWorldSimulation(checkpoints, stations);
        string statePath = Path.Combine(world, "campaign.json");
        var empty = new XElement("ResearchManager");
        using (var master = new Master(statePath, clock, simulator, () =>
        {
            var draft = new Campaign
            {
                NativeCheckpoint = checkpoint, Shift = (int?)map.Attribute("worldstepcount") ?? 0, RunWhileEmpty = true
            };
            foreach (string id in ids) { draft.Cities[id] = new City(id); }
            Guid worker = Guid.NewGuid();
            Guid crew = Guid.NewGuid();
            draft.Workers[worker] = new Worker(worker, ids[0], null, WorkerStatus.Starting, -1);
            draft.Crews[crew] = new Crew(crew, "owner-a");
            draft.Players["owner-a"] = new Player("owner-a", crew, worker, "");
            draft.Cities[ids[3]] = new City(ids[3], OwnerId: "owner-a");
            return draft;
        }))
        {
            simulator.InitializeHomeAndHarbor(master.Snapshot(), world);
            Guid[] workers = ids.Select(id => master.OpenCity(id).Id).ToArray();
            master.AcceptWorkerPresence(workers[0], 0, ["owner-a"]);
            master.AcceptWorkerPresence(workers[1], 0, ["owner-c"]);
            master.AcceptWorkerPresence(workers[2], 0, ["owner-b"]);
            master.AcceptWorkerPresence(workers[3], 0, ["owner-d"]);
            master.RecordStationClaim(workers[0], ids[0], "owner-a");
            master.RecordStationClaim(workers[1], ids[1], "owner-c");
            master.RecordStationClaim(workers[2], ids[2], "owner-b");
            XElement selected = XElement.Parse("""
                <ResearchManager activeresearch="basicfarming">
                  <Research prefab="basicfarming" progress="0" isfinished="false" />
                </ResearchManager>
                """);
            Publish(0, "owner-a", empty, selected);
            Publish(2, "owner-b", empty, selected);
            string forged = CreatePublication(1, "owner-a", empty, selected);
            try
            {
                master.PublishStationProgress(workers[1], master.Snapshot().WorldRevision, forged, ids[1]);
                throw new Exception("A different station owner overwrote personal research.");
            }
            catch (InvalidDataException) { }
            clock.Now += TimeSpan.FromMinutes(10);
            if (master.AdvanceDueShifts() != 1) { throw new InvalidOperationException("Research shift did not advance."); }
            var advanced = master.Snapshot();
            var a = XElement.Parse(advanced.PlayerResearch["owner-a"]);
            var b = XElement.Parse(advanced.PlayerResearch["owner-b"]);
            if (Progress(a, "basicfarming") != 2 || (string?)a.Attribute("activeresearch") != "basicfarming" ||
                Progress(b, "basicfarming") != 0 || b.Attribute("activeresearch") is not null || advanced.PlayerResearch.Count != 2)
            {
                throw new InvalidOperationException($"The native research shift crossed station ownership: {a} / {b}");
            }
            var updated = new XElement(selected);
            updated.SetAttributeValue("activeresearch", "powergrid");
            updated.Add(new XElement("Research", new XAttribute("prefab", "powergrid"), new XAttribute("progress", 0),
                new XAttribute("isfinished", false)));
            string publication = Publish(0, "owner-a", selected, updated);
            var committed = master.Snapshot();
            master.PublishStationProgress(workers[0], committed.WorldRevision, publication, ids[0]);
            var merged = XElement.Parse(master.Snapshot().PlayerResearch["owner-a"]);
            if (Progress(merged, "basicfarming") != 2 || (string?)merged.Attribute("activeresearch") != "powergrid" ||
                master.Snapshot().WorldRevision != committed.WorldRevision)
            {
                throw new InvalidOperationException("Research publication lost newer shift points or was replayed.");
            }

            var beforeGift = master.Snapshot();
            master.AcceptWorkerPresence(workers[0], beforeGift.WorldRevision, ["owner-a"]);
            master.AcceptWorkerPresence(workers[1], beforeGift.WorldRevision, ["owner-c"]);
            var lateSelection = new XElement(merged);
            lateSelection.SetAttributeValue("activeresearch", "basicfarming");
            string late = CreatePublication(0, "owner-a", merged, lateSelection, beforeGift.WorldRevision);
            Guid gift = Guid.NewGuid();
            master.OfferAssetGift(gift, "owner-a", AssetKind.Station, ids[0], "owner-c", workers[0], 0);
            master.AnswerAssetGift("owner-c", gift, true, workers[1], 0);
            master.PublishStationProgress(workers[0], beforeGift.WorldRevision, late, ids[0],
                previousStationProgress: beforeGift.Cities[ids[0]].StationProgressCheckpoint);
            var afterGift = master.Snapshot();
            if (afterGift.Cities[ids[0]].OwnerId != "owner-c" || afterGift.PlayerResearch.ContainsKey("owner-c") ||
                (string?)XElement.Parse(afterGift.PlayerResearch["owner-a"]).Attribute("activeresearch") != "basicfarming")
            {
                throw new InvalidOperationException("A gift changed personal research or blocked a selection made before the transfer.");
            }

            string Publish(int station, string owner, XElement baseline, XElement proposed)
            {
                string file = CreatePublication(station, owner, baseline, proposed);
                var state = master.Snapshot();
                master.PublishStationProgress(workers[station], state.WorldRevision, file, ids[station],
                    previousStationProgress: state.Cities[ids[station]].StationProgressCheckpoint);
                return file;
            }

            string CreatePublication(int station, string owner, XElement baseline, XElement proposed, long? selectedAt = null)
            {
                var state = master.Snapshot();
                var published = SavedMap(simulator.GetCheckpointPath(state.NativeCheckpoint!));
                var current = StationProgressXml.Project(StationProgressXml.Location(published,
                    int.Parse(ids[station], CultureInfo.InvariantCulture)));
                string file = $"{Guid.NewGuid():N}.xml";
                NativeStationCapture.Write(Path.Combine(stations, file), (string)map.Attribute("seed")!, state.Shift,
                    true, current, new XElement(current), new XElement("playerResearch", new XAttribute("owner", owner),
                        selectedAt is long revision ? new XAttribute("selectedAtRevision", revision) : null,
                        new XElement("baseline", baseline), proposed));
                return file;
            }
        }
        using var reopened = new Master(statePath, clock, simulator, () => throw new InvalidOperationException("Lost personal research."));
        var restored = reopened.Snapshot();
        if (Progress(XElement.Parse(restored.PlayerResearch["owner-a"]), "basicfarming") != 2 ||
            Progress(XElement.Parse(restored.PlayerResearch["owner-b"]), "basicfarming") != 0)
        {
            throw new InvalidOperationException("Personal research did not survive master restart.");
        }
        int firstNativeId = CreateGenerator();
        var peer = new NativeGeneratorIds(world);
        int peerId = peer.Allocate(0);
        int secondNativeId = CreateGenerator();
        int restartId = new NativeGeneratorIds(world).Allocate(0);
        if (firstNativeId <= 7004 || secondNativeId != firstNativeId + 1 || peerId <= secondNativeId || restartId <= peerId)
        {
            throw new InvalidOperationException($"Native generator IDs reused a reservation: {firstNativeId}, {secondNativeId}, {peerId}, {restartId}.");
        }
        return new { isolatedResearch = true, shiftRace = true, stationGiftPreservedResearch = true, restarted = true,
            firstNativeId, secondNativeId, peerId, restartId };

        static int Progress(XElement profile, string id) => (int?)profile.Elements("Research").Single(entry =>
            (string?)entry.Attribute("prefab") == id).Attribute("progress") ?? -1;

        static int CreateGenerator()
        {
            var item = new Item(ItemPrefab.Prefabs.Single(prefab => prefab.Identifier.Value == "outpostmanagerworkstation"),
                Vector2.Zero, null);
            var type = NativeStationCapture.RequireDlcType("ResourceGeneratorBaseComponent");
            var component = item.GetComponents<ItemComponent>().Single(type.IsInstanceOfType);
            var id = type.GetProperty("UniqueId")!;
            if ((int)id.GetValue(component)! == 0) { component.OnItemLoaded(); }
            int result = (int)id.GetValue(component)!;
            item.Remove();
            return result;
        }
    }

    private sealed class ProbeArchive : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("barohub-research-probe-");
        private readonly string path;
        public XDocument Document { get; }

        public ProbeArchive(string source)
        {
            SaveUtil.DecompressToDirectory(source, directory.FullName);
            path = Path.Combine(directory.FullName, "gamesession.xml");
            Document = XDocument.Load(path);
        }

        public void Write(string destination)
        {
            Document.Save(path);
            SaveUtil.CompressDirectory(directory.FullName, destination);
        }

        public void Dispose() => directory.Delete(recursive: true);
    }
}
