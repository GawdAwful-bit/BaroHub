using BaroHub;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

var tests = new (string Name, Action<Fixture> Run)[]
{
    ("Headless clock, catch-up, and one shipment delivery", ClockAndShipment),
    ("Background clock wakes with no players or game servers", BackgroundClock),
    ("Default clock counts loaded players and preserves partial shifts", IdleClock),
    ("Changing the configured work shift preserves running and paused progress through restart", WorkShiftSettings),
    ("Overdue shifts keep their previous cadence when a new duration is requested", OverdueShiftSettings),
    ("NPC positions use master shift progress and hold at an uncommitted boundary", NpcPositions),
    ("A planned native voyage reserves its NPC before moving and a stopped worker loses the claim", NpcRoundReservation),
    ("PvP and permadeath settings persist and old character saves cannot restore loot", CombatSettingsAndPermadeath),
    ("A sunk vessel stays lost and cannot arrive from an old checkpoint", PermanentVesselLoss),
    ("Worker loss and master restart clear unconfirmed presence", ClockPresenceRecovery),
    ("A failed shift leaves the prior state and deadline intact", FailedShift),
    ("Concurrent crews get one city and the same world view", SharedCityAndMap),
    ("An arrival opens an empty berth once and leaves an existing city worker intact", ArrivalCityBootstrap),
    ("Empty dock and departure keep the same worker, crew, and hull", SameWorkerTravel),
    ("Only loaded crews trigger a join, including ships crossing in opposite directions", OccupiedTravel),
    ("An occupied voyage waits for clearance and a replicated hull before attaching its incoming crew", OccupiedVoyageEntry),
    ("Crews land separately from a shared voyage at both empty and occupied stations", SharedVoyageLanding),
    ("A crashed voyage restores its saved fleet and excludes a released hull", SharedVoyageRecovery),
    ("A crew can depart a station that preserves a second active hull", MultiHullStationDeparture),
    ("Concurrent arrivals reserve an empty area once and reconsider its occupancy", CompetingRoundMoves),
    ("Station checkpoints publish atomically and reject a stale worker or voyage", StationProgressPublication),
    ("An NPC encounter has one owner and one outcome", Encounter),
    ("Docking transfers players to the existing city and parks the sub", Arrival),
    ("Two independently assigned vessels and a station split", Departure),
    ("A lost handoff rolls back or replays without cloning characters", TransferRecovery),
    ("Inviting, declining and leaving crews preserve physical placement", CrewMembership),
    ("A returning crewmate restores their own checkpoint after source retirement", ReturnToLiveCrew),
    ("A returning player reroutes to their last station if the original crew leaves", ReturnToLastStation),
    ("An unexpected worker exit returns its players to port with their latest committed saves", ReturnAfterWorkerCrash),
    ("Persistent posses share assets across crews and accepted gifts keep the original checkpoint", PossesAndGifts),
    ("An authorized posse crew can depart and land an offline owner's submarine", PosseVesselVoyage),
    ("Crew actions change personal faction standings and interactions use the leader", CrewReputation),
    ("A recorded reputation action survives a disconnect and excludes later arrivals", ReputationDisconnect),
    ("Docked vessel owner can deny or approve a swap without moving inventories", OwnerApprovedSwap),
    ("A staged swap survives retry and excludes conflicting actions", SwapRecovery),
    ("An approved station swap atomically records the restart and both characters", SwapStationRestart),
    ("A parked owner can fill an empty station berth without another owner's approval", SwapEmptyBerth),
    ("A personal submarine follows its owner through crew changes", PersonalVessel),
    ("A claimed station belongs to a player across crew changes and restart", PersonalStation),
    ("A hosted station suspends and recovers its own durable checkpoint", HostedStationRecovery),
    ("Legacy vessel saves retain their recorded player owner", LegacyAssetOwners),
    ("The worker link requires source retirement before committing a city arrival", LiveWorkerHandoff),
    ("A live departure moves the selected crew, preserves other crews and boots their missions", LiveStationDeparture),
    ("Offline crew with a saved character are assigned to the voyage without blocking the first join", LateCrewJoin),
    ("A failed voyage boot cancels before release and remains recoverable after release", LiveDepartureRecovery),
    ("Publishing a campaign preserves both snapshots with a concurrent reader", ConcurrentCampaignRead),
    ("Windows campaign publication survives a reader briefly blocking replacement", TemporarilyLockedCampaign),
    ("Windows readers wait for a campaign name that is briefly unavailable", TemporarilyMissingCampaign),
    ("Automatic handoffs reject unrelated servers and duplicate instructions", AutomaticHandoffReceipts),
    ("Automatic reconnect retries a failed destination without repeating an in-progress join", AutomaticHandoffRetry),
    ("The assigned worker can reroute the same reconnect if its crew leaves before attachment", ReconnectOfferReroute),
    ("Station restart waits for disconnect and retries at the original endpoint", AutomaticStationRestart),
    ("Local and guest clients validate the same offer and connect to their respective addresses", MixedAddressHandoff),
    ("Password-only gateway discovery pins handoffs to the lobby address and configured ports", DiscoveredGatewayHandoff),
    ("The campaign login routes only current, ready sessions and preserves reconnect checkpoints", GatewayRouting),
    ("The login rejoins the last visited station when it already has a worker", f => GatewayLastVisitedStation(f, stationOpen: true)),
    ("The login opens the last visited station and leaves the disconnected pilot's submarine at sea", f => GatewayLastVisitedStation(f, stationOpen: false))
};

int failures = 0;
foreach (var test in tests)
{
    using var fixture = new Fixture();
    try
    {
        test.Run(fixture);
        Console.WriteLine($"PASS {test.Name}");
    }
    catch (Exception exception)
    {
        failures++;
        Console.Error.WriteLine($"FAIL {test.Name}{Environment.NewLine}{exception}");
        Console.Error.WriteLine($"Fixture: {fixture.DirectoryPath}");
        fixture.KeepArtifacts = true;
    }
}
Console.WriteLine($"{tests.Length - failures}/{tests.Length} scenarios passed.");
return failures > 0 ? 1 : 0;

static void NpcPositions(Fixture _)
{
    var now = DateTimeOffset.Parse("2026-12-10T10:00:00Z");
    var campaign = new Campaign
    {
        ShiftInterval = TimeSpan.FromSeconds(60),
        NextShiftAt = now.AddSeconds(45)
    };
    var leg = new NpcShipLeg("shipment", 2, 1, 1, 3, [2, 1, 0]);
    var early = NpcTrafficTime.Sample(campaign, now);
    var later = NpcTrafficTime.Sample(campaign, now.AddSeconds(15));
    Check(Math.Abs(leg.Position(early.At(TimeSpan.FromSeconds(15))) - leg.Position(later.Fraction)) < 0.0001f);
    Check(early.At(TimeSpan.FromMinutes(2)) == 1f && leg.Position(1f) == 2f / 3);
    campaign.PausedShiftRemaining = TimeSpan.FromSeconds(45);
    var paused = NpcTrafficTime.Sample(campaign, now.AddMinutes(10));
    Check(!paused.Running && paused.At(TimeSpan.FromMinutes(5)) == early.Fraction);
}

static void NpcRoundReservation(Fixture f)
{
    var ship = new NpcShipLeg("shipment", 1, 2, 3, 4, [], Guid.NewGuid(), 1);
    using var master = new Master(Path.Combine(f.DirectoryPath, "native-npc.json"), f.Clock, f.Simulation, () => new Campaign
    {
        Cities = { ["1"] = new("1"), ["2"] = new("2") },
        Routes = { ["1>2"] = new("1>2", "1", "2"), ["2>1"] = new("2>1", "2", "1") },
        NpcTraffic = new("NpcFixture", 3, [ship])
    });
    Guid station = master.OpenCity("1").Id;
    master.AcceptWorkerPresence(station, 0, ["pilot"]);
    Guid rival = master.OpenVoyage(Guid.NewGuid(), "2>1").Id;
    master.AcknowledgeWorld(rival, 0);
    Guid plan = Guid.NewGuid();
    Reject(() => master.PlanNpcEncounters(plan, station, 0, "1>2", []));
    var move = master.ReserveRoundMove(Guid.NewGuid(), station, "pilot", "1>2", provisionVessel: true);
    Check(move.Disposition == TravelDisposition.StayOnWorker);
    Check(master.PlanNpcEncounters(plan, station, 0, "1>2", []).Ships.Single().EncounterId == ship.EncounterId);
    Check(master.Snapshot().Workers[station].CityId == "1");

    Guid rivalPlan = Guid.NewGuid();
    Check(master.PlanNpcEncounters(rivalPlan, rival, 0, "2>1", []).Ships.Length == 0);
    master.ReportWorkerExited(station);
    Check(master.PlanNpcEncounters(rivalPlan, rival, 0, "2>1", []).Ships.Single().EncounterId == ship.EncounterId);
    Reject(() => master.ResolveNpcEncounters(plan, station, 0, [new(ship.EncounterId, NpcEncounterOutcome.Resumed)]));
    master.ResolveNpcEncounters(rivalPlan, rival, 0, [new(ship.EncounterId, NpcEncounterOutcome.Resumed)]);
    Check(master.Snapshot().NpcEncounterClaims.Count == 0);
}

static void DiscoveredGatewayHandoff(Fixture _)
{
    var wan = IPAddress.Parse("203.0.113.1");
    var lan = IPAddress.Parse("192.168.10.35");
    var unrelated = IPAddress.Parse("203.0.113.2");
    var offer = new IPEndPoint(wan, 28200);
    foreach (var address in new[] { lan, wan })
    {
        var lobby = new IPEndPoint(address, 28206);
        var handoff = ClientHandoff.FromGateway(lobby, wan.ToString(), [28200, 28202, 28204])!;
        Check(handoff.Includes(lobby));
        Check(!handoff.Accept(Guid.NewGuid(), lobby, new(unrelated, 28200), TimeSpan.Zero));
        Check(!handoff.Accept(Guid.NewGuid(), lobby, new(wan, 28207), TimeSpan.Zero));
        Check(!handoff.Accept(Guid.NewGuid(), new(unrelated, lobby.Port), offer, TimeSpan.Zero));
        Guid login = Guid.NewGuid();
        Check(handoff.Accept(login, lobby, offer, TimeSpan.Zero));
        Check(handoff.Destination!.Equals(new IPEndPoint(address, 28200)));
        Check(handoff.TryConnect(TimeSpan.Zero, disconnected: false));
        Check(handoff.Complete(login, handoff.Destination));
        var voyage = new IPEndPoint(wan, 28202);
        Check(handoff.Accept(Guid.NewGuid(), new(address, 28200), voyage, TimeSpan.FromSeconds(1)));
        Check(handoff.Destination!.Equals(new IPEndPoint(address, 28202)));
    }

    var localLobby = new IPEndPoint(lan, 28206);
    foreach (int[] invalidPorts in new int[][] { [], [28200], [28200, 28200], [28200, 28206], [28200, 0], [28200, 65536],
                 Enumerable.Range(28300, ClientHandoff.MaximumWorkerPorts + 1).ToArray() })
    {
        Check(ClientHandoff.FromGateway(localLobby, wan.ToString(), invalidPorts) is null);
    }
    Check(ClientHandoff.FromGateway(localLobby, "0.0.0.0", [28200, 28202]) is null);
    Check(ClientHandoff.FromGateway(localLobby, "::1", [28200, 28202]) is null);
}

static void AutomaticHandoffReceipts(Fixture _)
{
    var source = new IPEndPoint(IPAddress.Loopback, 28202);
    var destination = new IPEndPoint(IPAddress.Loopback, 28200);
    var unrelated = new IPEndPoint(IPAddress.Loopback, 28204);
    var handoff = new ClientHandoff(source, destination);
    var id = Guid.NewGuid();
    Check(!handoff.Accept(id, unrelated, destination, TimeSpan.Zero));
    Check(!handoff.Accept(id, source, unrelated, TimeSpan.Zero));
    Check(handoff.Accept(id, source, destination, TimeSpan.Zero));
    Check(!handoff.Accept(id, source, destination, TimeSpan.Zero));
    Check(handoff.TryConnect(TimeSpan.Zero, disconnected: false));
    Check(!handoff.Complete(id, source));
    Check(!handoff.Complete(Guid.NewGuid(), destination));
    Check(handoff.Complete(id, destination));
    Check(!handoff.IsPending && !handoff.Accept(id, source, destination, TimeSpan.Zero));
}

static void AutomaticHandoffRetry(Fixture _)
{
    var source = new IPEndPoint(IPAddress.Loopback, 28202);
    var destination = new IPEndPoint(IPAddress.Loopback, 28200);
    var handoff = new ClientHandoff(source, destination);
    Check(handoff.Accept(Guid.NewGuid(), source, destination, TimeSpan.Zero));
    Check(handoff.TryConnect(TimeSpan.Zero, disconnected: false));
    Check(!handoff.TryConnect(TimeSpan.FromSeconds(4), disconnected: true));
    Check(!handoff.TryConnect(TimeSpan.FromSeconds(5), disconnected: false));
    Check(handoff.TryConnect(TimeSpan.FromSeconds(5), disconnected: true));
    Check(handoff.TryConnect(TimeSpan.FromSeconds(10), disconnected: true));
    Check(!handoff.TryConnect(TimeSpan.FromSeconds(15), disconnected: true));
    Check(handoff.Expire(TimeSpan.FromSeconds(15), disconnected: true) && !handoff.IsPending);
    Check(handoff.Accept(Guid.NewGuid(), source, destination, TimeSpan.FromSeconds(30)));
    Check(handoff.Expire(TimeSpan.FromMinutes(3), disconnected: false));
}

static void AutomaticStationRestart(Fixture _)
{
    var station = new IPEndPoint(IPAddress.Loopback, 28200);
    var voyage = new IPEndPoint(IPAddress.Loopback, 28202);
    var unlisted = new IPEndPoint(IPAddress.Loopback, 28299);
    var handoff = new ClientHandoff(station, voyage);
    var id = Guid.NewGuid();
    Check(!handoff.Accept(id, station, station, TimeSpan.Zero));
    Check(!handoff.Accept(id, station, voyage, TimeSpan.Zero, stationRestart: true));
    Check(!handoff.Accept(id, unlisted, unlisted, TimeSpan.Zero, stationRestart: true));
    Check(handoff.Accept(id, station, station, TimeSpan.Zero, stationRestart: true));
    Check(!handoff.TryConnect(TimeSpan.Zero, disconnected: false));
    Check(!handoff.Complete(id, voyage));
    foreach (int seconds in new[] { 1, 6, 11, 16, 21 })
    {
        Check(!handoff.Expire(TimeSpan.FromSeconds(seconds), disconnected: true));
        Check(handoff.TryConnect(TimeSpan.FromSeconds(seconds), disconnected: true));
        Check(!handoff.TryConnect(TimeSpan.FromSeconds(seconds), disconnected: true));
    }
    Check(handoff.Complete(id, station));
    Check(!handoff.Accept(id, station, station, TimeSpan.FromSeconds(22), stationRestart: true));
}

static void MixedAddressHandoff(Fixture _)
{
    var lan = IPAddress.Parse("192.168.1.20");
    var wan = IPAddress.Parse("203.0.113.12");
    IPEndPoint[] sharedEndpoints = [new(lan, 28200), new(lan, 28202), new(wan, 28200), new(wan, 28202)];
    foreach (var address in new[] { lan, wan })
    {
        var station = new IPEndPoint(address, 28200);
        var voyage = new IPEndPoint(address, 28202);
        var handoff = new ClientHandoff(sharedEndpoints, wan);
        var id = Guid.NewGuid();
        Check(!handoff.Accept(id, station, new IPEndPoint(lan, 28202), TimeSpan.Zero));
        Check(!handoff.Accept(id, station, new IPEndPoint(wan, 28204), TimeSpan.Zero));
        Check(!handoff.Accept(id, new IPEndPoint(address, 28204), new IPEndPoint(wan, 28202), TimeSpan.Zero));
        Check(handoff.Accept(id, station, new IPEndPoint(wan, 28202), TimeSpan.Zero));
        Check(handoff.Destination!.Equals(voyage) && handoff.Complete(id, voyage));
        Check(handoff.Accept(id, station, new IPEndPoint(wan, 28200), TimeSpan.Zero, stationRestart: true));
        Check(handoff.Destination!.Equals(station) && !handoff.TryConnect(TimeSpan.Zero, disconnected: false));
    }
}

static void ConcurrentCampaignRead(Fixture f)
{
    string path = Path.Combine(f.DirectoryPath, "campaign.json");
    using var existing = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    f.Master.SetRunWhileEmpty(true);
    Check(!JsonSerializer.Deserialize<Campaign>(existing)!.RunWhileEmpty);
    Check(LocalWorkerLink.ReadWorld(path).RunWhileEmpty);
}

static void ArrivalCityBootstrap(Fixture f)
{
    var master = f.Master;
    Guid voyage = f.OpenVoyage("east");
    var ids = new Guid[8];
    Parallel.For(0, ids.Length, i => ids[i] = master.OpenArrivalCity(voyage).Id);
    Check(ids.Distinct().Count() == 1);
    var city = master.Snapshot().Workers[ids[0]];
    Check(city is { CityId: "city", StartWithEmptyBerth: true, Status: WorkerStatus.Starting });
    Check(master.OpenCity("city").Id == city.Id);
    Reject(() => master.OpenArrivalCity(f.Sync(city.Id)));

    var existing = master.OpenCity("start");
    Guid otherVoyage = f.OpenVoyage("west");
    Check(master.OpenArrivalCity(otherVoyage) == existing && !existing.StartWithEmptyBerth);
    f.Reopen();
    Check(f.Master.Snapshot().Workers[city.Id].StartWithEmptyBerth);
}

static void SameWorkerTravel(Fixture f)
{
    var master = f.Master;
    Guid worker = f.Sync(master.OpenCity("start").Id);
    Guid idle = f.OpenCity();
    var crew = master.RegisterPlayer("pilot", worker, "medic with flashlight");
    var vessel = master.LaunchVessel("dugong", "pilot", "local-hull");
    master.AcceptWorkerPresence(worker, 0, ["pilot"]);
    master.SetAboard("pilot", worker, vessel.Id);
    Guid leave = Guid.NewGuid();
    Check(master.ReserveRoundMove(leave, worker, "pilot", "east", false) == new TravelDecision(TravelDisposition.StayOnWorker, worker));
    Check(master.CompleteRoundMove(leave, worker, 0) is { RouteId: "east", CityId: null, Status: WorkerStatus.Ready });
    Guid dock = Guid.NewGuid();
    var link = new LocalWorkerLink(f.DirectoryPath);
    var reserve = new WorkerCommand(Guid.NewGuid(), WorkerAction.ReserveRoundMove, worker, TransferId: dock);
    link.Send(reserve);
    link.Process(master);
    Check(link.Receive(reserve.Id)?.Travel == new TravelDecision(TravelDisposition.StayOnWorker, worker));
    Reject(() => master.AcceptWorkerPresence(idle, 0, ["late-joiner"]));
    Reject(() => master.OpenCity("city"));
    f.Clock.Advance(TimeSpan.FromMinutes(10));
    Check(master.AdvanceDueShifts() == 1);
    Reject(() => master.AcceptWorkerPresence(worker, 0, ["pilot"]));
    master.AcceptWorkerPresence(worker, 0, []);
    var betweenRounds = master.Snapshot();
    Check(betweenRounds.Workers[worker].AppliedWorldRevision == 0 && betweenRounds.PausedShiftRemaining.HasValue);
    Reject(() => master.CompleteRoundMove(dock, worker, 0));
    Check(master.CompleteRoundMove(dock, worker, 1) is { CityId: "city", RouteId: null, AppliedWorldRevision: 1 });
    master.AcceptWorkerPresence(worker, 1, ["pilot"]);
    var saved = master.Snapshot();
    Check(saved.Workers.Count == 2 && saved.Workers[idle].Status == WorkerStatus.Draining && saved.Transfers.Count == 0);
    Check(saved.Vessels[vessel.Id] == vessel with { Berth = "city" });
    Check(saved.Players["pilot"] == new Player("pilot", crew.Id, worker, "medic with flashlight", vessel.Id, true, LastCityId: "city"));
    Check(master.CompleteRoundMove(dock, worker, 1) == saved.Workers[worker]);
    Check(master.OpenCity("city").Id == worker);
}

static void OccupiedTravel(Fixture f)
{
    var master = f.Master;
    Guid station = f.Sync(master.OpenCity("start").Id);
    Guid arrivalCity = f.OpenCity();
    Guid reverseVoyage = f.OpenVoyage("west");
    master.AcceptWorkerPresence(station, 0, ["pilot", "another-crew"]);
    master.AcceptWorkerPresence(arrivalCity, 0, ["berth-crew"]);
    master.AcceptWorkerPresence(reverseVoyage, 0, ["other-voyage"]);
    master.LaunchVessel("dugong", "pilot", "local-hull");
    Guid departure = Guid.NewGuid();
    Check(master.ReserveRoundMove(departure, station, "pilot", "east", false) ==
        new TravelDecision(TravelDisposition.JoinOccupiedWorker, reverseVoyage));
    Guid arrived = Guid.NewGuid();
    Check(master.ReserveRoundMove(arrived, reverseVoyage, null, null, false).DestinationWorker == station);
    master.ReportWorkerExited(reverseVoyage);
    Check(master.ReserveRoundMove(departure, station, "pilot", "east", false).Disposition == TravelDisposition.SplitSource);
    Guid eastVoyage = f.OpenVoyage("east");
    master.AcceptWorkerPresence(eastVoyage, 0, ["incoming"]);
    Check(master.ReserveRoundMove(arrived, eastVoyage, null, null, false) ==
        new TravelDecision(TravelDisposition.JoinOccupiedWorker, arrivalCity));
    master.AcceptWorkerPresence(arrivalCity, 0, []);
    Reject(() => master.PrepareWorkerArrival(arrived, eastVoyage, arrivalCity, "incoming-vessel", "incoming", "hull",
        Checkpoint("incoming", "gear"), requireOccupiedDestination: true));
    Check(master.ReserveRoundMove(arrived, eastVoyage, null, null, false).Disposition == TravelDisposition.Wait);
    Check(master.Snapshot().Transfers.Count == 0);
    master.AcceptWorkerPresence(arrivalCity, 0, ["berth-crew"]);
    master.PrepareWorkerArrival(arrived, eastVoyage, arrivalCity, "incoming-vessel", "incoming", "hull",
        Checkpoint("incoming", "gear"), requireOccupiedDestination: true);
    master.AcceptWorkerPresence(arrivalCity, 0, []);
    Check(master.ReleaseWorkerHandoff(arrived, eastVoyage) is { Status: TransferStatus.Cancelled, SourceReleased: false });
    Check(master.Snapshot().Players["incoming"].WorkerId == eastVoyage);
}

static void OccupiedVoyageEntry(Fixture f)
{
    var master = f.Master;
    Guid source = f.Sync(master.OpenCity("start").Id);
    Guid destination = f.OpenVoyage("west");
    master.AcceptWorkerPresence(source, 0, ["joining", "ashore"]);
    master.AcceptWorkerPresence(destination, 0, ["resident"]);
    master.LaunchVessel("incoming-hull", "joining", "outgoing.sub");
    master.LaunchVessel("resident-hull", "resident", "resident.sub");
    master.SetAboard("resident", destination, "resident-hull");
    Guid entry = Guid.NewGuid();
    var pending = master.PrepareWorkerDeparture(entry, source, "east", "incoming-hull", "joining", "joining",
        "incoming.sub", Checkpoint("joining", "joining gear"), occupiedVoyage: destination);
    Check(pending.EntryRoute == "east" && pending.Destination == destination && master.Snapshot().Workers.Count == 2);
    Reject(() => master.ReleaseWorkerHandoff(entry, source, "station.save", Checkpoint("ashore", "ashore gear")));
    Reject(() => master.ConfirmVoyageEntry(entry, destination, 0, spawned: true));
    Reject(() => master.ConfirmVoyageEntry(entry, source, 0, spawned: false));
    Check(master.Snapshot().Players["joining"].WorkerId == source);
    string recovery = $"{Guid.NewGuid():N}.sub";
    master.ConfirmVoyageEntry(entry, destination, 0, spawned: false, "resident-hull", recovery);
    master.ReleaseWorkerHandoff(entry, source, "station.save", Checkpoint("ashore", "ashore gear"));
    Reject(() => master.CommitWorkerHandoff(entry, destination, ["joining"]));
    Reject(() => master.CommitTransfer(entry, destination, ["joining"]));
    Reject(() => master.CancelTransfer(entry, source));
    master.RecoverManagedWorker(destination);
    Check(master.Snapshot().Workers[destination] is { Status: WorkerStatus.Starting, BootGeneration: 1 } reboot &&
        reboot.BootstrapVessel == recovery);
    master.AcceptWorkerPresence(destination, 0, ["resident"], bootGeneration: 1);
    Reject(() => master.ConfirmVoyageEntry(entry, destination, 0, spawned: true));
    master.ConfirmVoyageEntry(entry, destination, 1, spawned: true);
    master.CommitWorkerHandoff(entry, destination, ["joining"]);
    master.CommitWorkerHandoff(entry, destination, ["joining"]);
    Check(master.Snapshot().Players["ashore"] is { Checkpoint: "ashore gear" } staying && staying.WorkerId == source);
    Check(master.CanPilot("joining", destination, "incoming-hull") && master.CanPilot("resident", destination, "resident-hull"));
    Check(!master.CanPilot("joining", destination, "resident-hull") && !master.CanPilot("resident", destination, "incoming-hull"));
}

static void SharedVoyageLanding(Fixture f)
{
    var master = f.Master;
    Guid voyage = f.OpenVoyage("east");
    master.AcceptWorkerPresence(voyage, 0, ["a", "b", "c", "late", "passenger"]);
    master.AcceptInvite("late", master.InvitePlayer("a", "late", voyage).Id, voyage);
    master.SaveWorkerCharacter(voyage, "late", "offline gear");
    master.AcceptWorkerPresence(voyage, 0, ["a", "b", "c", "passenger"]);
    foreach (string owner in new[] { "a", "b", "c" })
    {
        master.LaunchVessel($"hull-{owner}", owner, $"{owner}-initial.sub");
        master.SetAboard(owner, voyage, $"hull-{owner}");
    }
    master.SetAboard("passenger", voyage, "hull-a");
    master.SetAboard("late", voyage, "hull-b");
    Guid occupied = f.Sync(master.OpenCity("city").Id);
    master.AcceptWorkerPresence(occupied, 0, ["resident"]);
    Guid first = Guid.NewGuid();
    string archive = $"{first:N}.sub";
    var snapshots = Checkpoint("a", "new gear");
    snapshots.Add("late", "offline gear");
    Reject(() => master.PrepareSharedLanding(first, voyage, "elsewhere", "hull-a", "a", archive, snapshots, 0));
    Reject(() => master.PrepareSharedLanding(first, voyage, "start", "hull-a", "a", archive, Checkpoint("a", "new gear"), 0));
    Reject(() => master.PrepareSharedLanding(first, voyage, "start", "hull-a", "a", archive, snapshots, 1));
    Guid failedBoot = Guid.NewGuid();
    master.PrepareSharedLanding(failedBoot, voyage, "start", "hull-a", "a", archive, snapshots, 0);
    master.RecoverManagedWorker(failedBoot);
    Check(master.Snapshot().Transfers[failedBoot].Status == TransferStatus.Cancelled &&
        master.Snapshot().Vessels["hull-a"].WorkerId == voyage);
    Guid idle = f.Sync(master.OpenCity("start").Id);
    var savedStation = master.Snapshot();
    string stationArchive = $"{Guid.NewGuid():N}.save";
    savedStation.Workers[idle] = savedStation.Workers[idle] with { StationCheckpoint = stationArchive };
    LocalWorkerLink.Publish(Path.Combine(f.DirectoryPath, "campaign.json"), savedStation);
    f.Reopen();
    master = f.Master;
    master.AcceptWorkerPresence(voyage, 0, ["a", "b", "c", "passenger"]);
    master.AcceptWorkerPresence(occupied, 0, ["resident"]);
    var landing = master.PrepareSharedLanding(first, voyage, "start", "hull-a", "a", archive, snapshots, 0);
    Check(landing.DockAtDestination && landing.Destination == first);
    var bringingInHull = master.Snapshot();
    Check(bringingInHull.Workers[idle].Status == WorkerStatus.Draining &&
        bringingInHull.Workers[first] is { Status: WorkerStatus.Starting } starting && starting.BootstrapVessel == archive &&
        starting.StationCheckpoint == stationArchive);
    Reject(() => master.ReleaseWorkerHandoff(first, voyage));
    Reject(() => master.PrepareSharedLanding(Guid.NewGuid(), voyage, "city", "hull-b", "b",
        "competing.sub", Checkpoint("b", "b gear"), 0));
    f.Sync(first);
    Reject(() => master.CommitTransfer(first, first, ["a", "late"]));
    master.ReleaseWorkerHandoff(first, voyage);
    Reject(() => master.RejectWorkerHandoff(first, first));
    Reject(() => master.CancelTransfer(first, voyage));
    master.RecoverManagedWorker(first);
    Check(master.Snapshot().Workers[first] is { Status: WorkerStatus.Starting, BootGeneration: 1 } restarting &&
        restarting.BootstrapVessel == archive);
    master.AcceptWorkerPresence(first, 0, [], bootGeneration: 1);
    Reject(() => master.CommitWorkerHandoff(first, first, ["a"]));
    Reject(() => master.ConfirmLandingRetirement(first, voyage, 1));
    master.ConfirmLandingRetirement(first, voyage, 0);
    master.CommitWorkerHandoff(first, first, ["a"]);
    var world = master.Snapshot();
    Check(world.Players["a"].WorkerId == first && world.Players["late"] is { IsLoaded: false, Checkpoint: "offline gear" } offline &&
        offline.WorkerId == first && world.Vessels["hull-a"].WorkerId == first && world.Vessels["hull-a"].Berth == "start");
    Check(world.Players["passenger"].WorkerId == voyage && world.Players["passenger"].VesselId is null &&
        world.Vessels["hull-c"].WorkerId == voyage);

    Guid second = Guid.NewGuid();
    var occupiedArrival = master.PrepareSharedLanding(second, voyage, "city", "hull-b", "b",
        "b-at-city.sub", Checkpoint("b", "b gear"), 0);
    Check(occupiedArrival.RequiresOccupiedDestination && !occupiedArrival.DockAtDestination && occupiedArrival.Destination == occupied);
    master.ReleaseWorkerHandoff(second, voyage);
    master.ConfirmLandingRetirement(second, voyage, 0);
    master.CommitWorkerHandoff(second, occupied, ["b"]);
    world = master.Snapshot();
    Check(world.Vessels["hull-b"] is { WorkerId: null, Berth: "city", Checkpoint: "b-at-city.sub" });
    Check(world.Players["resident"].WorkerId == occupied && world.Players["c"].WorkerId == voyage &&
        world.Workers[voyage] is { Status: WorkerStatus.Ready, RouteId: "east" });
    var returnTrip = master.ReserveRoundMove(Guid.NewGuid(), voyage, null, null, false, landingCity: "start");
    Check(returnTrip == new TravelDecision(TravelDisposition.JoinOccupiedWorker, first));
    Guid returnArrival = Guid.NewGuid();
    master.PrepareWorkerArrival(returnArrival, voyage, first, "hull-c", "c", "c-at-start.sub",
        Checkpoint("c", "c gear"), requireOccupiedDestination: true);
}

static void SharedVoyageRecovery(Fixture f)
{
    var master = f.Master;
    Guid voyage = f.OpenVoyage("east");
    master.AcceptWorkerPresence(voyage, 0, ["primary", "other"]);
    master.LaunchVessel("one", "primary", "old-one.sub");
    master.LaunchVessel("two", "other", "old-two.sub");
    master.SetAboard("primary", voyage, "one");
    master.SetAboard("other", voyage, "two");
    var first = new VoyageHullCheckpoint("one", $"{Guid.NewGuid():N}.sub", 0, 100, 200, false);
    var second = new VoyageHullCheckpoint("two", $"{Guid.NewGuid():N}.sub", 0, 800, 400, true);
    var characters = Checkpoint("primary", "saved primary inventory");
    characters.Add("other", "saved other inventory");
    Reject(() => master.SaveVoyageFleet(voyage, 0, [first], characters));
    master.SaveVoyageFleet(voyage, 0, [first, second], characters);
    master.RecoverManagedWorker(voyage);
    var world = master.Snapshot();
    Check(world.Workers[voyage] is { RecoveringFleet: true, Status: WorkerStatus.Starting, BootGeneration: 1 } worker &&
        worker.BootstrapVessel == first.Archive && worker.VoyageFleet!.SequenceEqual([first, second]));
    Check(world.Players["primary"].Checkpoint == "saved primary inventory" &&
        world.Players["other"].Checkpoint == "saved other inventory");
    master.AcceptWorkerPresence(voyage, 0, ["primary", "other"], bootGeneration: 1);
    Reject(() => master.SaveVoyageFleet(voyage, 0, [first, second], characters));
    Guid landing = Guid.NewGuid();
    var newerFirst = first with { Archive = $"{landing:N}.sub" };
    var newerSecond = second with { Archive = $"{Guid.NewGuid():N}.sub", X = 850 };
    master.PrepareSharedLanding(landing, voyage, "city", "one", "primary", newerFirst.Archive,
        Checkpoint("primary", "landing gear"), 1, voyageFleet: [newerFirst, newerSecond],
        residents: Checkpoint("other", "other gear at release"));
    f.Sync(landing);
    master.ReleaseWorkerHandoff(landing, voyage);
    master.RecoverManagedWorker(voyage);
    world = master.Snapshot();
    Check(world.Workers[voyage] is { RecoveringFleet: true, Status: WorkerStatus.Starting, BootGeneration: 2 } survivor &&
        survivor.BootstrapVessel == newerSecond.Archive && survivor.VoyageFleet!.SequenceEqual([newerSecond]));
    Check(world.Transfers[landing].SourceHullRetired && world.Players["other"].Checkpoint == "other gear at release");
    master.CommitWorkerHandoff(landing, landing, ["primary"]);
    world = master.Snapshot();
    Check(world.Vessels["one"].WorkerId == landing && world.Vessels["two"].WorkerId == voyage);
}

static void MultiHullStationDeparture(Fixture f)
{
    var master = f.Master;
    Guid station = f.Sync(master.OpenCity("start").Id);
    master.AcceptWorkerPresence(station, 0, ["departing", "staying"]);
    master.LaunchVessel("going-hull", "departing", "old-going.sub");
    master.LaunchVessel("staying-hull", "staying", "old-staying.sub");
    master.SetAboard("departing", station, "going-hull");
    master.SetAboard("staying", station, "staying-hull");
    Reject(() => master.ReserveRoundMove(Guid.NewGuid(), station, "departing", "east", false, "staying-hull"));
    Check(master.ReserveRoundMove(Guid.NewGuid(), station, "departing", "east", false, "going-hull").Disposition ==
        TravelDisposition.SplitSource);
    Guid depart = Guid.NewGuid();
    master.PrepareWorkerDeparture(depart, station, "east", "going-hull", "departing", "departing",
        "going.sub", Checkpoint("departing", "travelling gear"), requireSourceSplit: true);
    f.Sync(depart);
    var residents = Checkpoint("staying", "resident gear");
    Reject(() => master.ReleaseWorkerHandoff(depart, station, "station.save", residents));
    var savedHull = new StationResidentHull("staying-hull", $"{Guid.NewGuid():N}.sub", 0);
    master.ReleaseWorkerHandoff(depart, station, "station.save", residents, remainingHull: savedHull);
    master.RestartStation(station);
    master.CommitWorkerHandoff(depart, depart, ["departing"]);
    var world = master.Snapshot();
    Check(world.Workers[station] is { CityId: "start", StationCheckpoint: "station.save", BootGeneration: 1 } &&
        world.Vessels["staying-hull"].WorkerId == station && world.Vessels["staying-hull"].Checkpoint == savedHull.Archive &&
        world.Players["staying"].WorkerId == station && world.Players["staying"].Checkpoint == "resident gear");
    Check(world.Vessels["going-hull"].WorkerId == depart && world.Players["departing"].WorkerId == depart);
}

static void CompetingRoundMoves(Fixture f)
{
    var master = f.Master;
    Guid a = f.OpenVoyage("east");
    Guid b = f.OpenVoyage("east");
    master.AcceptWorkerPresence(a, 0, ["a"]);
    master.AcceptWorkerPresence(b, 0, ["b"]);
    var requests = new[] { (Worker: a, Id: Guid.NewGuid()), (Worker: b, Id: Guid.NewGuid()) };
    var results = requests.AsParallel().Select(request => (request.Worker, request.Id,
        Decision: master.ReserveRoundMove(request.Id, request.Worker, null, null, false))).ToArray();
    var winner = results.Single(result => result.Decision.Disposition == TravelDisposition.StayOnWorker);
    var waiting = results.Single(result => result.Decision.Disposition == TravelDisposition.Wait);
    master.CancelRoundMove(winner.Id, winner.Worker);
    Check(master.ReserveRoundMove(waiting.Id, waiting.Worker, null, null, false).DestinationWorker == waiting.Worker);
    master.CompleteRoundMove(waiting.Id, waiting.Worker, 0);
    Check(master.ReserveRoundMove(winner.Id, winner.Worker, null, null, false) ==
        new TravelDecision(TravelDisposition.JoinOccupiedWorker, waiting.Worker));
}

static void StationProgressPublication(Fixture f)
{
    var master = f.Master;
    Guid station = f.OpenCity();
    Guid voyage = f.OpenVoyage("east");
    var link = new LocalWorkerLink(f.DirectoryPath);
    bool Publish(Guid worker, long revision, string checkpoint, string? city = null, string? predecessor = null, long generation = 0)
    {
        var command = new WorkerCommand(Guid.NewGuid(), WorkerAction.PublishStationProgress, worker,
            WorldRevision: revision, StationCheckpoint: checkpoint, Location: city,
            PreviousStationProgress: predecessor, BootGeneration: generation);
        link.Send(command);
        link.Process(master);
        return link.Receive(command.Id)!.Accepted;
    }
    Check(!Publish(voyage, 0, "unrelated.save"));
    Check(!Publish(station, -1, "stale.save"));
    f.Simulation.FailNextStation = true;
    Check(!Publish(station, 0, "layout.save"));
    Check(master.Snapshot() is { NativeCheckpoint: null, WorldRevision: 0, Shift: 0 });
    Check(master.Snapshot().Cities["city"].StationProgressCheckpoint is null);
    Check(Publish(station, 0, "layout.save"));
    Check(Publish(station, 0, "layout.save"));
    Check(!Publish(station, 0, "stale-retry.save"));
    f.Reopen();
    var world = f.WorldRead(voyage);
    Check(world is { NativeCheckpoint: "city-layout.save", WorldRevision: 1, Shift: 0 });
    Check(world.Cities["city"].StationProgressCheckpoint == "layout.save");
    Check(world.Cities["start"].StationProgressCheckpoint is null);
    Check(world.Ships["supply"].Status == ShipStatus.Underway);
    master = f.Master;
    master.SetRunWhileEmpty(true);
    f.Clock.Advance(TimeSpan.FromMinutes(10));
    Check(master.AdvanceDueShifts() == 1);
    Check(!Publish(station, 1, "wrong-city.xml", city: "start", predecessor: "layout.save"));
    Check(!Publish(station, 1, "old-process.xml", city: "city", predecessor: "layout.save", generation: 99));
    Check(Publish(station, 1, "live.xml", city: "city", predecessor: "layout.save"));
    Check(!Publish(station, 1, "stale-live.xml", city: "city", predecessor: "layout.save"));
    Check(Publish(station, 1, "live.xml", city: "city", predecessor: "layout.save"));
    Check(master.Snapshot() is { WorldRevision: 3, Shift: 1 });
}

static void TemporarilyLockedCampaign(Fixture f)
{
    if (!OperatingSystem.IsWindows()) { return; }
    string path = Path.Combine(f.DirectoryPath, "campaign.json");
    Task write;
    using (var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
    using (var started = new ManualResetEventSlim())
    {
        write = Task.Run(() =>
        {
            started.Set();
            f.Master.SetRunWhileEmpty(true);
        });
        Check(started.Wait(TimeSpan.FromSeconds(2)));
        Check(!write.Wait(TimeSpan.FromMilliseconds(35)));
        Check(!JsonSerializer.Deserialize<Campaign>(reader)!.RunWhileEmpty);
    }
    write.GetAwaiter().GetResult();
    Check(LocalWorkerLink.ReadWorld(path).RunWhileEmpty);
    f.Reopen();
    Check(f.Master.Snapshot().RunWhileEmpty);
}

static void TemporarilyMissingCampaign(Fixture f)
{
    if (!OperatingSystem.IsWindows()) { return; }
    string path = Path.Combine(f.DirectoryPath, "campaign.json");
    string unpublished = path + ".unpublished";
    File.Move(path, unpublished);
    try
    {
        var read = Task.Run(() => LocalWorkerLink.ReadWorld(path));
        Check(!read.Wait(TimeSpan.FromMilliseconds(25)));
        File.Move(unpublished, path);
        Check(read.GetAwaiter().GetResult().Revision == f.Master.Snapshot().Revision);
    }
    finally
    {
        if (File.Exists(unpublished)) { File.Move(unpublished, path); }
    }
}

static void ClockAndShipment(Fixture f)
{
    f.Master.SetRunWhileEmpty(true);
    Check(f.Master.Snapshot().Workers.Count == 0);
    f.Clock.Advance(TimeSpan.FromMinutes(9));
    Check(f.Master.AdvanceDueShifts() == 0);
    f.Clock.Advance(TimeSpan.FromMinutes(1));
    Check(f.Master.AdvanceDueShifts() == 1);
    Check(f.Master.Snapshot().Ships["supply"].ProgressAt(1) == 0.5);
    f.Clock.Advance(TimeSpan.FromMinutes(45));
    f.Reopen();
    Check(f.Master.AdvanceDueShifts(2) == 2);
    Check(f.Master.AdvanceDueShifts() == 2);
    var world = f.Master.Snapshot();
    Check(world is { Shift: 5, WorldRevision: 5 });
    Check(world.Cities["city"] is { Supplies: 12, Research: 5 });
    Check(world.Ships["supply"].Status == ShipStatus.Arrived);
    f.Reopen();
    Check(f.Master.AdvanceDueShifts() == 0);
    Check(f.Master.Snapshot().Cities["city"].Supplies == 12);
}

static void FailedShift(Fixture f)
{
    f.Master.SetRunWhileEmpty(true);
    f.Clock.Advance(TimeSpan.FromMinutes(10));
    f.Simulation.FailNext = true;
    Reject(() => f.Master.AdvanceDueShifts());
    f.Reopen();
    Check(f.Master.Snapshot() is { Shift: 0, WorldRevision: 0 });
    Check(f.Master.Snapshot().Cities["city"].Research == 0);
    Check(f.Master.AdvanceDueShifts() == 1);
    Check(f.Master.Snapshot().Cities["city"].Research == 1);
}

static void BackgroundClock(Fixture f)
{
    f.Master.SetRunWhileEmpty(true);
    using var stop = new CancellationTokenSource();
    var clockLoop = f.Master.RunClockAsync(stop.Token);
    try
    {
        f.Clock.Advance(TimeSpan.FromMinutes(10));
        Check(SpinWait.SpinUntil(() => f.Master.Snapshot().Shift == 1, TimeSpan.FromSeconds(5)));
        Check(f.Master.Snapshot().Workers.Count == 0);
    }
    finally
    {
        stop.Cancel();
        try { clockLoop.GetAwaiter().GetResult(); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }
}

static void IdleClock(Fixture f)
{
    string settings = Path.Combine(f.DirectoryPath, "barohub.settings.json");
    File.WriteAllText(settings, "{}");
    f.Master.ReloadHubSettings(settings);
    Check(!f.Master.Snapshot().RunWhileEmpty);
    Guid city = f.OpenCity();
    f.Master.RegisterPlayer("A", city, "in-lobby");
    f.Master.RegisterPlayer("B", city, "in-lobby");
    f.Clock.Advance(TimeSpan.FromDays(3));
    Check(f.Master.AdvanceDueShifts() == 0);
    f.Master.ReportLoadedPlayers(city, ["A"]);
    f.Clock.Advance(TimeSpan.FromMinutes(4));
    Guid voyage = f.OpenVoyage("east");
    Reject(() => f.Master.ReportLoadedPlayers(voyage, ["B"]));
    f.Master.ReportLoadedPlayers(city, ["B"]);
    f.Clock.Advance(TimeSpan.FromMinutes(3));
    f.Master.ReportLoadedPlayers(city, []);
    Check(f.Master.Snapshot().PausedShiftRemaining == TimeSpan.FromMinutes(3));
    f.Clock.Advance(TimeSpan.FromDays(2));
    f.Reopen();
    Check(f.Master.AdvanceDueShifts() == 0);
    f.Master.SetPlayerLoaded("B", city, true);
    f.Clock.Advance(TimeSpan.FromMinutes(2));
    Check(f.Master.AdvanceDueShifts() == 0);
    f.Clock.Advance(TimeSpan.FromMinutes(1));
    Check(f.Master.AdvanceDueShifts() == 1);
    f.Master.SetPlayerLoaded("B", city, false);
    File.WriteAllText(settings, """{"runWhileEmpty":true}""");
    f.Master.ReloadHubSettings(settings);
    f.Clock.Advance(TimeSpan.FromMinutes(5));
    f.Master.SetRunWhileEmpty(false);
    Check(f.Master.Snapshot().PausedShiftRemaining == TimeSpan.FromMinutes(5));
}

static void WorkShiftSettings(Fixture f)
{
    string settings = Path.Combine(f.DirectoryPath, "barohub.settings.json");
    Guid city = f.OpenCity();
    f.Master.AcceptWorkerPresence(city, 0, ["pilot"]);
    f.Clock.Advance(TimeSpan.FromSeconds(150));
    var before = NpcTrafficTime.Sample(f.Master.Snapshot(), f.Clock.GetUtcNow());

    File.WriteAllText(settings, """{"shiftSeconds":120}""");
    f.Master.ReloadHubSettings(settings);
    var shorter = f.Master.Snapshot();
    Check(shorter.Shift == 0 && shorter.NextShiftAt == f.Clock.GetUtcNow().AddSeconds(90));
    var after = NpcTrafficTime.Sample(shorter, f.Clock.GetUtcNow());
    Check(after == new NpcTrafficTime(before.Fraction, 120, true));
    var ship = new NpcShipLeg("shipment", 2, 1, 0, 4, [2, 1, 0]);
    float position = ship.Position(before.Fraction);
    Check(ship.Position(after.Fraction) == position);
    var observation = TimeSpan.FromSeconds(12);
    float oldDistance = ship.Position(before.At(observation)) - position;
    float newDistance = ship.Position(after.At(observation)) - position;
    Check(oldDistance > 0f && MathF.Abs(newDistance - oldDistance * before.ShiftSeconds / after.ShiftSeconds) < 0.0001f);

    f.Clock.Advance(TimeSpan.FromSeconds(30));
    f.Master.ReportLoadedPlayers(city, []);
    f.Clock.Advance(TimeSpan.FromDays(1));
    File.WriteAllText(settings, """{"shiftSeconds":240}""");
    f.Master.ReloadHubSettings(settings);
    Check(f.Master.Snapshot().PausedShiftRemaining == TimeSpan.FromSeconds(120));
    f.Reopen();
    File.WriteAllText(settings, """{}""");
    f.Master.ReloadHubSettings(settings);
    Check(f.Master.Snapshot().ShiftInterval == TimeSpan.FromSeconds(240));
    foreach (string value in new[] { "0", "-1", "86401", "2.5" })
    {
        File.WriteAllText(settings, "{\"shiftSeconds\":" + value + "}");
        try
        {
            f.Master.ReloadHubSettings(settings);
            throw new Exception("Invalid work-shift setting was accepted.");
        }
        catch (Exception error) when (error is InvalidDataException or JsonException) { }
    }
    Check(f.Master.Snapshot().PausedShiftRemaining == TimeSpan.FromSeconds(120));
    f.Master.AcceptWorkerPresence(city, 0, ["pilot"]);
    f.Clock.Advance(TimeSpan.FromSeconds(119));
    Check(f.Master.AdvanceDueShifts() == 0);
    f.Clock.Advance(TimeSpan.FromSeconds(1));
    Check(f.Master.AdvanceDueShifts() == 1);
    Check(f.Master.Snapshot().NextShiftAt == f.Clock.GetUtcNow().AddSeconds(240));
}

static void OverdueShiftSettings(Fixture f)
{
    string settings = Path.Combine(f.DirectoryPath, "barohub.settings.json");
    f.Master.SetRunWhileEmpty(true);
    f.Clock.Advance(TimeSpan.FromMinutes(25));
    File.WriteAllText(settings, """{"shiftSeconds":30,"runWhileEmpty":true}""");
    f.Master.ReloadHubSettings(settings);
    Check(f.Master.Snapshot().ShiftInterval == TimeSpan.FromMinutes(10));
    Check(f.Master.AdvanceDueShifts() == 2);
    f.Master.ReloadHubSettings(settings);
    Check(f.Master.Snapshot().NextShiftAt == f.Clock.GetUtcNow().AddSeconds(15));
    Check(f.Master.AdvanceDueShifts() == 0);
    f.Clock.Advance(TimeSpan.FromSeconds(15));
    Check(f.Master.AdvanceDueShifts() == 1);
}

static void CombatSettingsAndPermadeath(Fixture f)
{
    var settings = Path.Combine(f.DirectoryPath, "barohub.settings.json");
    File.WriteAllText(settings, """{"runWhileEmpty":true,"pvpEnabled":true,"permadeath":true}""");
    var master = f.Master;
    master.ReloadHubSettings(settings);
    Check(master.Snapshot() is { RunWhileEmpty: true, PvpEnabled: true, Permadeath: true });
    var voyage = f.OpenVoyage("east");
    var station = f.OpenCity();
    master.RegisterPlayer("pilot", voyage, "old character with loot");
    master.SetPlayerLoaded("pilot", voyage, true);
    master.LaunchVessel("hull", "pilot", "hull cargo");
    master.SetAboard("pilot", voyage, "hull");
    var prepared = master.PrepareWorkerArrival(Guid.NewGuid(), voyage, station, "hull", "pilot", "berthed cargo",
        new Dictionary<string, string> { ["pilot"] = "pre-death handoff loot" });
    var link = new LocalWorkerLink(f.DirectoryPath);
    var death = new WorkerCommand(Guid.NewGuid(), WorkerAction.RecordPlayerDeath, voyage, Player: "pilot",
        PlayerCheckpoint: "dead character");
    link.Send(death);
    link.Process(master);
    Check(link.Receive(death.Id) is { Accepted: true });
    Check(master.Snapshot().Transfers[prepared.Id].Status == TransferStatus.Cancelled);
    Reject(() => master.SaveWorkerCharacter(voyage, "pilot", "delayed disconnect loot"));
    Reject(() => master.PrepareWorkerArrival(Guid.NewGuid(), voyage, station, "hull", "pilot", "berthed cargo",
        new Dictionary<string, string> { ["pilot"] = "delayed handoff loot" }));
    f.Reopen();
    master = f.Master;
    var recovered = master.Snapshot();
    Check(recovered is { PvpEnabled: true, Permadeath: true });
    Check(recovered.Players["pilot"] is { CharacterLife: 1, Checkpoint: "", DeadCharacter: "dead character" });
    Check(recovered.Vessels["hull"].OwnerId == "pilot");
    f.Sync(voyage);
    master.SaveWorkerCharacter(voyage, "pilot", "fresh character", life: 1);
    master.RecordWorkerDeath(voyage, "pilot", "duplicate old death", life: 0, bootGeneration: 0);
    Check(master.Snapshot().Players["pilot"] is { CharacterLife: 1, Checkpoint: "fresh character", DeadCharacter: null });
    File.WriteAllText(settings, """{"runWhileEmpty":true}""");
    master.ReloadHubSettings(settings);
    Check(master.Snapshot() is { RunWhileEmpty: true, PvpEnabled: false, Permadeath: false });
}

static void PermanentVesselLoss(Fixture f)
{
    var master = f.Master;
    var voyage = f.OpenVoyage("east");
    var station = f.OpenCity();
    master.RegisterPlayer("loser", voyage, "loser character");
    master.RegisterPlayer("winner", voyage, "winner character");
    master.SetPlayerLoaded("loser", voyage, true);
    master.LaunchVessel("lost", "loser", "older-loot.sub");
    master.LaunchVessel("survivor", "winner", "salvaged-loot.sub");
    master.SetAboard("loser", voyage, "lost");
    var arrival = master.PrepareWorkerArrival(Guid.NewGuid(), voyage, station, "lost", "loser", "latest-loot.sub",
        new Dictionary<string, string> { ["loser"] = "loser character" });
    Guid move = Guid.NewGuid();
    var link = new LocalWorkerLink(f.DirectoryPath);
    var report = new WorkerCommand(move, WorkerAction.RecordVesselLoss, voyage, Location: "Dugong", VesselId: "lost");
    link.Send(report with { BootGeneration = 12 });
    link.Process(master);
    Check(link.Receive(move) is { Accepted: false });
    link.Send(report);
    link.Process(master);
    Check(link.Receive(move) is { Accepted: true });
    var state = master.Snapshot();
    Check(state.Vessels["lost"] is { WorkerId: null, Berth: null, Checkpoint: "", Revision: 1 });
    Check(state.Vessels["lost"].Loss is { WorkerId: var host, NativeName: "Dugong" } loss && host == voyage &&
        loss.ArchivedHulls.ToHashSet(StringComparer.Ordinal).SetEquals(["older-loot.sub", "latest-loot.sub"]));
    Check(state.Players["loser"].VesselId is null && state.Vessels["survivor"].Checkpoint == "salvaged-loot.sub");
    Check(state.Transfers[arrival.Id].Status == TransferStatus.Cancelled);
    Reject(() => master.ReleaseWorkerHandoff(arrival.Id, voyage));
    Reject(() => master.CommitWorkerHandoff(arrival.Id, station, ["loser"]));
    f.Reopen();
    master = f.Master;
    Check(master.Snapshot().Vessels["lost"].Loss is not null);
    Reject(() => master.LaunchVessel("lost", "loser", "older-loot.sub"));
    master.RecordVesselLoss(voyage, "lost", 0, 0, "Dugong");
    Check(master.Snapshot().Vessels["lost"].Revision == 1);
    f.Sync(voyage);
    string recovery = $"{Guid.NewGuid():N}.sub";
    var recovered = master.RecordVesselLoss(voyage, "survivor", 0, 0, "Orca", recovery);
    Check(recovered.Loss?.ReplacementId is { } replacement && master.Snapshot().Vessels[replacement] is
        { OwnerId: "winner", Checkpoint: var currentArchive, Loss: null } && currentArchive == recovery);
    master.RecoverManagedWorker(voyage);
    Check(master.Snapshot().Workers[voyage] is { Status: WorkerStatus.Starting, BootGeneration: 1 } reboot &&
        reboot.BootstrapVessel == recovery);
}

static void ClockPresenceRecovery(Fixture f)
{
    Guid worker = f.OpenCity();
    f.Master.RegisterPlayer("A", worker, "ashore");
    f.Master.SetPlayerLoaded("A", worker, true);
    f.Clock.Advance(TimeSpan.FromMinutes(3));
    Check(f.Master.AdvanceDueShifts() == 0);
    f.Clock.Advance(TimeSpan.FromDays(2));
    f.Reopen();
    Check(!f.Master.Snapshot().Players["A"].IsLoaded);
    Check(f.Master.Snapshot().PausedShiftRemaining == TimeSpan.FromMinutes(7));
    f.Master.SetPlayerLoaded("A", worker, true);
    f.Clock.Advance(TimeSpan.FromMinutes(2));
    f.Master.ReportWorkerExited(worker);
    Check(f.Master.Snapshot().PausedShiftRemaining == TimeSpan.FromMinutes(5));
    Reject(() => f.Master.SetPlayerLoaded("A", worker, true));
    f.Clock.Advance(TimeSpan.FromDays(2));
    Check(f.Master.AdvanceDueShifts() == 0);
}

static void SharedCityAndMap(Fixture f)
{
    f.Master.SetRunWhileEmpty(true);
    var ids = new Guid[8];
    Parallel.For(0, ids.Length, i => ids[i] = f.Master.OpenCity("city").Id);
    Check(ids.Distinct().Count() == 1);
    Guid city = f.Sync(ids[0]);
    Guid voyage = f.OpenVoyage("east");
    Guid otherVoyage = f.OpenVoyage("west");
    Check(voyage != otherVoyage);
    f.Clock.Advance(TimeSpan.FromMinutes(10));
    f.Master.AdvanceDueShifts();
    Reject(() => f.Master.AcknowledgeWorld(city, 0));
    Reject(() => f.Master.RegisterPlayer("unsynced", city, "stale"));
    var cityWorld = f.WorldRead(city);
    var eastWorld = f.WorldRead(voyage);
    var westWorld = f.WorldRead(otherVoyage);
    Check(cityWorld.WorldRevision == eastWorld.WorldRevision && eastWorld.WorldRevision == westWorld.WorldRevision);
    Check(cityWorld.Ships["supply"] == eastWorld.Ships["supply"]);
    Check(eastWorld.Ships["supply"] == westWorld.Ships["supply"]);
    Check(eastWorld.Workers[voyage].RouteId == "east" && westWorld.Workers[otherVoyage].RouteId == "west");
}

static void Encounter(Fixture f)
{
    f.Master.SetRunWhileEmpty(true);
    Guid east1 = f.OpenVoyage("east");
    Guid east2 = f.OpenVoyage("east");
    Guid owner = f.Master.ReserveEncounter("supply", east1);
    Check(owner == east1);
    f.Sync(east2);
    Check(f.Master.ReserveEncounter("supply", east2) == east1);
    Reject(() => f.Master.ConfirmShipDestroyed("supply", east2));
    f.Clock.Advance(TimeSpan.FromMinutes(30));
    f.Master.AdvanceDueShifts();
    Check(f.Master.Snapshot().Ships["supply"].Status == ShipStatus.Intercepted);
    Check(f.Master.Snapshot().Ships["supply"].ProgressAt(3) == 0);
    f.Sync(east1);
    f.Master.ConfirmShipDestroyed("supply", east1);
    f.Master.ConfirmShipDestroyed("supply", east1);
    Check(f.Master.Snapshot().Ships["supply"].Status == ShipStatus.Destroyed);
    Check(f.Master.Snapshot().Cities["city"].Supplies == 0);
}

static void Arrival(Fixture f)
{
    Guid city = f.OpenCity();
    Guid voyage = f.OpenVoyage("east");
    var crewA = f.Master.RegisterPlayer("A", city, "resident");
    var crewB = f.Master.RegisterPlayer("B", voyage, "diving-suit");
    f.Master.LaunchVessel("B-sub", "B", "undamaged");
    f.Master.SetAboard("B", voyage, "B-sub");
    Check(f.Master.OpenCity("city").Id == city);
    Guid operation = Guid.NewGuid();
    var checkpoints = Checkpoint("B", "wrench and injury");
    f.Master.PrepareTransfer(operation, voyage, city, "B-sub", "dented but stocked", checkpoints);
    Check(f.Master.Snapshot().Workers[voyage].Status == WorkerStatus.Ready);
    Reject(() => f.Master.CommitTransfer(operation, city, []));
    f.Master.CommitTransfer(operation, city, ["B"]);
    var state = f.Master.Snapshot();
    Check(state.Players["A"] == new Player("A", crewA.Id, city, "resident", LastCityId: "city"));
    Check(state.Players["B"] == new Player("B", crewB.Id, city, "wrench and injury", IsLoaded: true, LastCityId: "city"));
    Check(state.Vessels["B-sub"] == new Vessel("B-sub", "B", null, "city", "dented but stocked", 1));
    Check(!f.Master.CanPilot("B", city, "B-sub"));
    Reject(() => f.Master.LaunchVessel("B-sub", "B", "duplicate"));
    Check(state.Workers[voyage].Status == WorkerStatus.Draining);
    f.Master.ConfirmStopped(voyage);
    Reject(() => f.Master.AcknowledgeWorld(voyage, 0));
}

static void Departure(Fixture f)
{
    Guid city = f.OpenCity();
    Guid west = f.OpenVoyage("west");
    f.Master.RegisterPlayer("A", city, "captain");
    f.Master.RegisterPlayer("B", city, "captain");
    f.Master.RegisterPlayer("Stay", city, "ashore");
    f.Master.AcceptInvite("Stay", f.Master.InvitePlayer("A", "Stay").Id);
    f.Master.LaunchVessel("A-sub", "A", "hull A");
    f.Master.LaunchVessel("B-sub", "B", "hull B");
    f.Master.SetAboard("A", city, "A-sub");
    f.Master.SetAboard("B", city, "B-sub");
    Check(f.Master.CanPilot("A", city, "A-sub") && f.Master.CanPilot("B", city, "B-sub"));
    Check(!f.Master.CanPilot("A", city, "B-sub"));
    Guid operation = Guid.NewGuid();
    Reject(() => f.Master.PrepareTransfer(operation, city, west, "A-sub", "trip",
        new Dictionary<string, string> { ["A"] = "bridge", ["Stay"] = "station" }));
    f.Master.PrepareTransfer(operation, city, west, "A-sub", "trip", Checkpoint("A", "bridge"));
    Check(!f.Master.CanPilot("A", city, "A-sub"));
    f.Master.CommitTransfer(operation, west, ["A"]);
    Check(f.Master.CanPilot("A", west, "A-sub") && f.Master.CanPilot("B", city, "B-sub"));
    Check(f.Master.Snapshot().Players["Stay"].WorkerId == city);
    Check(f.Master.Snapshot().Workers[city].Status == WorkerStatus.Ready);
}

static void TransferRecovery(Fixture f)
{
    Guid city = f.OpenCity();
    Guid source = f.OpenVoyage("east");
    f.Master.RegisterPlayer("B", source, "before");
    f.Master.LaunchVessel("B-sub", "B", "before");
    f.Master.SetAboard("B", source, "B-sub");
    Guid abandoned = Guid.NewGuid();
    var checkpoints = Checkpoint("B", "after");
    f.Master.PrepareTransfer(abandoned, source, city, "B-sub", "dented", checkpoints);
    f.Reopen();
    Check(!f.Master.CanPilot("B", source, "B-sub"));
    f.Master.CancelTransfer(abandoned, source);
    Check(f.Master.CanPilot("B", source, "B-sub"));
    Reject(() => f.Master.CommitTransfer(abandoned, city, ["B"]));
    f.Master.ConfirmStopped(city);
    city = f.OpenCity();
    Guid operation = Guid.NewGuid();
    f.Master.PrepareTransfer(operation, source, city, "B-sub", "dented", checkpoints);
    f.Reopen();
    Check(f.Master.PrepareTransfer(operation, source, city, "B-sub", "dented", checkpoints).Status == TransferStatus.Prepared);
    f.Master.CommitTransfer(operation, city, ["B"]);
    f.Reopen();
    Check(f.Master.CommitTransfer(operation, city, ["B"]).Status == TransferStatus.Committed);
    Check(f.Master.Snapshot().Players["B"] is { Checkpoint: "after", VesselId: null } player && player.WorkerId == city);
    Reject(() => f.Master.CancelTransfer(operation, source));
}

static void CrewMembership(Fixture f)
{
    Guid city = f.OpenCity();
    var crew = f.Master.RegisterPlayer("A", city, "A");
    f.Master.RegisterPlayer("B", city, "B");
    f.Master.RegisterPlayer("C", city, "C");
    var invite = f.Master.InvitePlayer("A", "B");
    Reject(() => f.Master.AcceptInvite("C", invite.Id));
    f.Master.DeclineInvite("B", invite.Id);
    f.Master.AcceptInvite("B", f.Master.InvitePlayer("A", "B").Id);
    Check(f.Master.Snapshot().Players["B"].CrewId == crew.Id);
    Guid newCrew = f.Master.LeaveCrew("A").Id;
    var snapshot = f.Master.Snapshot();
    Check(snapshot.Crews[crew.Id].Leader == "B");
    Check(snapshot.Players["A"] == new Player("A", newCrew, city, "A", LastCityId: "city"));
    Reject(() => f.Master.InvitePlayer("A", "A"));
}

static Guid DockBothCrews(Fixture f)
{
    Guid city = f.OpenCity();
    Guid voyage = f.OpenVoyage("east");
    f.Master.RegisterPlayer("A", city, "A-personal-kit");
    f.Master.RegisterPlayer("B", voyage, "B-personal-kit");
    f.Master.SetPlayerLoaded("A", city, true);
    f.Master.LaunchVessel("A-sub", "A", "A-cargo");
    f.Master.SetVesselDocked("A-sub", city, true);
    f.Master.LaunchVessel("B-sub", "B", "B-cargo");
    f.Master.SetAboard("B", voyage, "B-sub");
    Guid arrival = Guid.NewGuid();
    f.Master.PrepareTransfer(arrival, voyage, city, "B-sub", "B-cargo", Checkpoint("B", "B-personal-kit"));
    f.Master.CommitTransfer(arrival, city, ["B"]);
    return city;
}

static void CrewReputation(Fixture f)
{
    const string faction = "coalition";
    Guid city = f.OpenCity();
    Guid voyage = f.OpenVoyage("east");
    Guid crew = f.Master.RegisterPlayer("A", city, "A").Id;
    Guid otherCrew = f.Master.RegisterPlayer("B", city, "B").Id;
    f.Master.RegisterPlayer("C", city, "C");
    f.Master.RegisterPlayer("D", city, "D");
    f.Master.RegisterPlayer("E", voyage, "E");
    foreach (string player in new[] { "A", "B", "C" }) { f.Master.SetPlayerLoaded(player, city, true); }
    f.Master.SetPlayerLoaded("E", voyage, true);

    var link = new LocalWorkerLink(f.DirectoryPath);
    WorkerCommand Command(string actor, Guid crewId, float delta) => new(Guid.NewGuid(), WorkerAction.PublishCrewReputation,
        city, ReputationChange: new CrewReputationChange(city, 0, actor, crewId, faction, delta));
    bool Send(WorkerCommand command)
    {
        link.Send(command);
        link.Process(f.Master);
        return link.Receive(command.Id)?.Accepted == true;
    }

    Check(Send(Command("B", otherCrew, 90)));
    foreach (string player in new[] { "B", "D" }) { f.Master.AcceptInvite(player, f.Master.InvitePlayer("A", player).Id); }
    var action = Command("B", crew, 20);
    Check(Send(action));
    var state = f.Master.Snapshot();
    Check(state.GetPersonalReputation("A", faction) == 27 && state.GetPersonalReputation("B", faction) == 100);
    Check(state.GetEffectiveReputation("B", faction) == 27);
    Check(state.GetPersonalReputation("C", faction) == 7 && state.GetPersonalReputation("D", faction) == 7 &&
        state.GetPersonalReputation("E", faction) == 7);
    Check(!Send(action with { ReputationChange = action.ReputationChange! with { Delta = -20 } }));
    Check(!Send(Command("B", otherCrew, -20)));
    Check(!Send(Command("E", crew, 20)));
    Check(!Send(Command("B", crew, -20) with { ReputationChange = action.ReputationChange! with { BootGeneration = 1 } }));

    Check(Send(Command("B", crew, -40)));
    f.Master.LeaveCrew("A");
    f.Reopen();
    Check(Send(action));
    state = f.Master.Snapshot();
    Check(state.GetEffectiveReputation("A", faction) == -13 && state.GetEffectiveReputation("B", faction) == 60);
    Check(state.GetEffectiveReputation("D", faction) == 60 && state.GetPersonalReputation("D", faction) == 7);

    f.Master.ReportLoadedPlayers(city, ["A", "B", "C"]);
    Check(Send(Command("A", state.Players["A"].CrewId, -200)));
    f.Master.ConfigureFactionReputation(new Dictionary<string, FactionReputationRules>
        { [faction] = new(-100, 100, 7, RecoveryThreshold: -50, RecoveryPerShift: 1) });
    f.Clock.Advance(TimeSpan.FromMinutes(10));
    Check(f.Master.AdvanceDueShifts() == 1);
    state = f.Master.Snapshot();
    Check(state.GetPersonalReputation("A", faction) == -99 && state.GetPersonalReputation("B", faction) == 60);
}

static void ReputationDisconnect(Fixture f)
{
    const string faction = "coalition";
    Guid city = f.OpenCity();
    Guid crew = f.Master.RegisterPlayer("A", city, "A").Id;
    foreach (string id in new[] { "B", "C", "D" }) { f.Master.RegisterPlayer(id, city, id); }
    foreach (string id in new[] { "B", "C" }) { f.Master.AcceptInvite(id, f.Master.InvitePlayer("A", id).Id); }
    f.Master.ReportLoadedPlayers(city, ["A", "B"]);
    Guid operation = Guid.NewGuid();
    var change = new CrewReputationChange(city, 0, "B", crew, faction, -2, ["A", "B"]);

    f.Master.ReportLoadedPlayers(city, ["A", "C"]);
    Reject(() => f.Master.ApplyCrewReputationChange(Guid.NewGuid(), change with { ParticipatingPlayers = ["A", "B", "D"] }));
    f.Master.ApplyCrewReputationChange(operation, change);
    f.Reopen();
    f.Master.ApplyCrewReputationChange(operation, change with { ParticipatingPlayers = ["A", "B"] });
    Reject(() => f.Master.ApplyCrewReputationChange(operation, change with { ParticipatingPlayers = ["A", "B", "C"] }));
    var state = f.Master.Snapshot();
    Check(state.GetPersonalReputation("A", faction) == 5 && state.GetPersonalReputation("B", faction) == 5);
    Check(state.GetPersonalReputation("C", faction) == 7 && state.GetEffectiveReputation("C", faction) == 5);
    Check(state.GetPersonalReputation("D", faction) == 7 && state.ReputationChanges.Count == 1);
}

static void OwnerApprovedSwap(Fixture f)
{
    Guid city = DockBothCrews(f);
    f.Master.RegisterPlayer("C", city, "crewmate");
    f.Master.SetPlayerLoaded("C", city, true);
    f.Master.AcceptInvite("C", f.Master.InvitePlayer("B", "C").Id);
    Reject(() => f.Master.RequestSubmarineSwap(Guid.NewGuid(), city, "C", "A-sub", "B-sub"));
    f.Master.RecordStationClaim(city, "city", "B");
    var initial = f.Master.Snapshot();
    Guid denied = Guid.NewGuid();
    f.Master.RequestSubmarineSwap(denied, city, "B", "A-sub", "B-sub");
    Reject(() => f.Master.RespondToSubmarineSwap(denied, "B", true));
    f.Master.RespondToSubmarineSwap(denied, "A", false);
    Reject(() => f.Master.ApplySubmarineSwap(denied, city, "A-new-cargo"));
    Check(f.Master.Snapshot().Vessels["A-sub"] == initial.Vessels["A-sub"]);
    Check(f.Master.Snapshot().Vessels["B-sub"] == initial.Vessels["B-sub"]);

    Guid swap = Guid.NewGuid();
    f.Master.RequestSubmarineSwap(swap, city, "B", "A-sub", "B-sub");
    f.Master.RespondToSubmarineSwap(swap, "A", true);
    f.Master.ApplySubmarineSwap(swap, city, "A-new-cargo");
    var state = f.Master.Snapshot();
    Check(state.Vessels["A-sub"] is { WorkerId: null, Berth: "city", Checkpoint: "A-new-cargo", OwnerId: "A" });
    Check(state.Vessels["B-sub"] is { Checkpoint: "B-cargo", OwnerId: "B" } b && b.WorkerId == city);
    Check(state.Players["A"] == initial.Players["A"] && state.Players["B"] == initial.Players["B"]);
    Check(state.Workers[city] == initial.Workers[city]);
    Check(state.Cities["city"].OwnerId == "B");

    Guid swapBack = Guid.NewGuid();
    f.Master.RequestSubmarineSwap(swapBack, city, "A", "B-sub", "A-sub");
    f.Master.RespondToSubmarineSwap(swapBack, "B", true);
    f.Master.ApplySubmarineSwap(swapBack, city, "B-new-cargo");
    state = f.Master.Snapshot();
    Check(state.Vessels["B-sub"] is { WorkerId: null, Checkpoint: "B-new-cargo" });
    Check(state.Vessels["A-sub"] is { Checkpoint: "A-new-cargo" } a && a.WorkerId == city);
}

static void SwapStationRestart(Fixture f)
{
    Guid city = DockBothCrews(f);
    var master = f.Master;
    var link = new LocalWorkerLink(f.DirectoryPath);
    Guid swap = Guid.NewGuid();
    string nextRound = $"{swap:N}.save";
    WorkerCommand Command(WorkerAction action) => new(Guid.NewGuid(), action, city, TransferId: swap);
    bool Send(WorkerCommand command)
    {
        link.Send(command);
        link.Process(master);
        return link.Receive(command.Id)?.Accepted == true;
    }

    Check(Send(Command(WorkerAction.RequestSubmarineSwap) with { Player = "B", VesselId = "B-sub", OutgoingVesselId = "A-sub" }));
    Check(!Send(Command(WorkerAction.RespondSubmarineSwap) with { Player = "B", ApproveSwap = true }));
    Check(Send(Command(WorkerAction.RespondSubmarineSwap) with { Player = "A", ApproveSwap = true }));
    var commit = Command(WorkerAction.ApplySubmarineSwap) with
    {
        VesselCheckpoint = "a-berthed", StationCheckpoint = nextRound,
        StationCharacters = new() { ["A"] = "a-ashore", ["B"] = "b-ashore" }
    };
    Check(!Send(commit with { StationCharacters = new() { ["A"] = "a-ashore" } }));
    Check(master.Snapshot().Workers[city].StationCheckpoint is null && master.Snapshot().Vessels["A-sub"].WorkerId == city);
    Check(Send(commit));
    Check(Send(commit));
    master.RestartStation(city);
    var reopened = master.Snapshot();
    Check(reopened.Workers[city] is { BootGeneration: 1, Status: WorkerStatus.Starting } &&
        reopened.Workers[city].StationCheckpoint == nextRound && reopened.Players["A"].Checkpoint == "a-ashore" &&
        reopened.Players["B"].Checkpoint == "b-ashore" && reopened.Vessels["A-sub"].Checkpoint == "a-berthed" &&
        reopened.Vessels["B-sub"].Checkpoint == "B-cargo");
    Check(!Send(commit));
}

static void ReturnToLiveCrew(Fixture f)
{
    var master = f.Master;
    Guid worker = f.Sync(master.OpenCity("start").Id);
    master.AcceptWorkerPresence(worker, 0, ["owner", "crew"]);
    master.AcceptInvite("crew", master.InvitePlayer("owner", "crew", worker).Id, worker);
    Guid crew = master.Snapshot().Players["owner"].CrewId;
    var vessel = master.LaunchVessel("owner-sub", "owner", "sub-cargo");
    Guid move = Guid.NewGuid();
    master.ReserveRoundMove(move, worker, "owner", "east", false, vessel.Id);
    master.CompleteRoundMove(move, worker, 0);
    Guid operation = Guid.NewGuid();
    master.RecordPlayerDisconnect(operation, worker, 0, "owner", "equipped ID and flashlight", 0);
    master.RecordPlayerDisconnect(operation, worker, 0, "owner", "unwanted stale snapshot", 0);
    master.AcceptWorkerPresence(worker, 0, ["owner", "crew"]);
    var disconnected = master.Snapshot();
    Check(disconnected.Players["owner"].CrewId != crew && !disconnected.Players["owner"].IsLoaded);
    Check(disconnected.Crews[crew].Leader == "crew" && !disconnected.HasHelmAccess("crew", worker, vessel.Id));
    Reject(() => master.RouteReturningPlayer(worker, 0, "owner", operation));
    Reject(() => master.RouteGatewayPlayer("owner"));
    Reject(() => master.ConfirmPlayerRetired(operation, worker, 1, "owner"));
    master.ConfirmPlayerRetired(operation, worker, 0, "owner");
    Check(master.RouteGatewayPlayer("owner") is { } gateway && gateway.WorkerId == worker && gateway.Operation == operation);
    Check(master.RouteReturningPlayer(worker, 0, "owner", operation) == worker);
    master.CompletePlayerReconnect(worker, 0, "owner", operation);
    master.CompletePlayerReconnect(worker, 0, "owner", operation);
    master.AcceptWorkerPresence(worker, 0, ["owner", "crew"]);
    var returned = master.Snapshot();
    Check(returned.Players["owner"] is { Checkpoint: "equipped ID and flashlight", LastCityId: "start", Reconnect: null, IsLoaded: true });
    Check(returned.Players["owner"].CrewId == crew && returned.Players["owner"].VesselId == vessel.Id);
    Check(returned.HasHelmAccess("crew", worker, vessel.Id));
}

static void ReturnToLastStation(Fixture f)
{
    var master = f.Master;
    Guid worker = f.Sync(master.OpenCity("start").Id);
    Guid entry = f.OpenCity();
    master.AcceptWorkerPresence(worker, 0, ["A", "B", "observer"]);
    master.AcceptInvite("B", master.InvitePlayer("A", "B").Id);
    master.AcceptWorkerPresence(worker, 0, ["A", "B"]);
    // Keep a station worker behind when the crew departs.
    Guid departure = Guid.NewGuid();
    master.PrepareWorkerDeparture(departure, worker, "east", "hull", "A", "A", "cargo",
        new Dictionary<string, string> { ["A"] = "gear A", ["B"] = "gear B" }, provisionVessel: true);
    f.Sync(departure);
    master.ReleaseWorkerHandoff(departure, worker, "station.save", Checkpoint("observer", "ashore"));
    master.CommitWorkerHandoff(departure, departure, ["A", "B"]);
    Guid operation = Guid.NewGuid();
    master.RecordPlayerDisconnect(operation, departure, 0, "B", "latest gear", 0);
    master.ConfirmPlayerRetired(operation, departure, 0, "B");
    Check(master.RouteReturningPlayer(entry, 0, "B", operation) == departure);
    master.LeaveCrew("A");
    Reject(() => master.CompletePlayerReconnect(departure, 0, "B", operation));
    Check(master.RouteReturningPlayer(departure, 0, "B", operation) == worker);
    f.Reopen();
    master = f.Master;
    master.CompletePlayerReconnect(worker, 0, "B", operation);
    var returned = master.Snapshot();
    Check(returned.Players["B"] is { Checkpoint: "latest gear", LastCityId: "start", VesselId: null, Reconnect: null });
    Check(returned.Vessels["hull"].WorkerId == departure && returned.Vessels["hull"].Checkpoint == "cargo");
}

static void ReturnAfterWorkerCrash(Fixture f)
{
    var master = f.Master;
    Guid worker = f.Sync(master.OpenCity("start").Id);
    Guid gateway = f.OpenCity();
    master.RegisterPlayer("pilot", worker, "last committed inventory");
    master.AcceptWorkerPresence(worker, 0, ["pilot"]);
    Guid move = Guid.NewGuid();
    master.ReserveRoundMove(move, worker, "pilot", "east", provisionVessel: true);
    master.CompleteRoundMove(move, worker, 0);
    master.RecoverManagedWorker(worker, persistentHost: true, unexpectedExit: true);
    var displaced = master.Snapshot().Players["pilot"];
    Check(displaced.Reconnect is { Retired: true } && displaced.WorkerId == Guid.Empty);
    Guid returnId = displaced.Reconnect!.Id;
    Guid destination = master.RouteReturningPlayer(gateway, 0, "pilot", returnId);
    Check(destination != worker && master.Snapshot().Workers[destination] is { CityId: "start", Status: WorkerStatus.Starting });
    f.Sync(destination);
    master.CompletePlayerReconnect(destination, 0, "pilot", returnId);
    Check(master.Snapshot().Players["pilot"] is { Checkpoint: "last committed inventory", Reconnect: null, VesselId: null });
}

static void ReconnectOfferReroute(Fixture _)
{
    var entry = new IPEndPoint(IPAddress.Loopback, 28200);
    var preferred = new IPEndPoint(IPAddress.Loopback, 28202);
    var fallback = new IPEndPoint(IPAddress.Loopback, 28204);
    var handoff = new ClientHandoff([entry, preferred, fallback]);
    Guid operation = Guid.NewGuid();
    Check(handoff.Accept(operation, entry, preferred, TimeSpan.Zero));
    Check(!handoff.Accept(operation, entry, fallback, TimeSpan.Zero));
    Check(!handoff.Accept(Guid.NewGuid(), preferred, fallback, TimeSpan.Zero));
    Check(handoff.Accept(operation, preferred, fallback, TimeSpan.Zero));
    Check(!handoff.Complete(operation, preferred));
    Check(handoff.Complete(operation, fallback));
}

static void GatewayRouting(Fixture f)
{
    var master = f.Master;
    Check(master.RouteGatewayPlayer("new account") is null);
    var station = master.Snapshot().Workers.Values.Single();
    Check(station.CityId == "start" && !station.StartWithEmptyBerth && master.Snapshot().Players.Count == 0);
    Check(master.RouteGatewayPlayer("another new account") is null && master.Snapshot().Workers.Count == 1);
    f.Sync(station.Id);
    var entry = master.RouteGatewayPlayer("new account")!.Value;
    Check(entry.WorkerId == station.Id && entry.Operation == station.Id);
    var lobby = new IPEndPoint(IPAddress.Loopback, 28206);
    var destination = new IPEndPoint(IPAddress.Loopback, 28200);
    var client = new ClientHandoff(lobby, destination);
    Check(client.Accept(entry.Operation, lobby, destination, TimeSpan.Zero));
    Check(client.Complete(entry.Operation, destination));
    Check(!client.Accept(entry.Operation, lobby, destination, TimeSpan.Zero));
    client.BeginGatewayLogin();
    Check(client.Accept(entry.Operation, lobby, destination, TimeSpan.Zero));
    master.RegisterPlayer("pilot", station.Id, "equipped tools");
    master.AcceptWorkerPresence(station.Id, 0, ["pilot"]);
    Check(master.RouteGatewayPlayer("pilot") is null && !master.Snapshot().Players.ContainsKey("new account"));
    Guid move = Guid.NewGuid();
    master.ReserveRoundMove(move, station.Id, "pilot", "east", provisionVessel: true);
    master.CompleteRoundMove(move, station.Id, 0);
    Guid reconnect = Guid.NewGuid();
    master.RecordPlayerDisconnect(reconnect, station.Id, 0, "pilot", "updated gear", 0);
    master.ConfirmPlayerRetired(reconnect, station.Id, 0, "pilot");
    Check(master.RouteGatewayPlayer("pilot") is null);
    var saved = master.Snapshot().Players["pilot"];
    Check(saved.Checkpoint == "updated gear" && saved.LastCityId == "start" && saved.WorkerId != station.Id);
    Check(master.RouteGatewayPlayer("new account") is null);
    f.Sync(saved.WorkerId);
    Check(master.RouteGatewayPlayer("pilot") is { } port && port.WorkerId == saved.WorkerId && port.Operation == reconnect);
    Check(master.RouteGatewayPlayer("new account")?.WorkerId == saved.WorkerId);
}

static void GatewayLastVisitedStation(Fixture f, bool stationOpen)
{
    var master = f.Master;
    Guid entry = f.Sync(master.OpenCity("start").Id);
    Guid travel = f.OpenCity();
    master.AcceptWorkerPresence(travel, 0, ["pilot"]);
    var hull = master.LaunchVessel("pilot-sub", "pilot", "cargo");
    Guid move = Guid.NewGuid();
    master.ReserveRoundMove(move, travel, "pilot", "west", false, hull.Id);
    master.CompleteRoundMove(move, travel, 0);
    Guid returned = stationOpen ? f.OpenCity() : Guid.Empty;
    Guid disconnect = Guid.NewGuid();
    master.RecordPlayerDisconnect(disconnect, travel, 0, "pilot", "flashlight in slot three", 0);
    master.ConfirmPlayerRetired(disconnect, travel, 0, "pilot");

    var route = master.RouteGatewayPlayer("pilot");
    if (!stationOpen)
    {
        Check(route is null);
        returned = master.Snapshot().Players["pilot"].WorkerId;
        Check(master.Snapshot().Workers[returned] is { CityId: "city", Status: WorkerStatus.Starting, StartWithEmptyBerth: true });
        f.Sync(returned);
        route = master.RouteGatewayPlayer("pilot");
    }

    Check(returned != entry && returned != travel);
    Check(route is { } destination && destination.WorkerId == returned && destination.Operation == disconnect);
    master.CompletePlayerReconnect(returned, 0, "pilot", disconnect);
    master.AcceptWorkerPresence(returned, 0, ["pilot"]);
    var final = master.Snapshot();
    Check(final.Players["pilot"] is { IsLoaded: true, LastCityId: "city", Checkpoint: "flashlight in slot three", VesselId: null });
    Check(final.Vessels[hull.Id].WorkerId == travel && final.Vessels[hull.Id].Checkpoint == "cargo");
}

static void PossesAndGifts(Fixture f)
{
    Guid city = DockBothCrews(f);
    Guid anotherCity = f.Sync(f.Master.OpenCity("start").Id);
    var master = f.Master;
    master.RecordStationClaim(city, "city", "B");
    long revision = master.Snapshot().WorldRevision;
    master.AcceptWorkerPresence(anotherCity, revision, ["C"]);
    f.Sync(city);
    Guid posse = Guid.NewGuid();
    Guid otherPosse = Guid.NewGuid();
    master.CreatePosse(posse, "B", "Builders", city, 0);
    master.CreatePosse(otherPosse, "A", "Divers", city, 0);
    Guid invitation = Guid.NewGuid();
    master.InviteToPosse(invitation, "B", posse, "A", city, 0);
    Reject(() => master.AnswerPosseInvitation("C", invitation, true, anotherCity, 0));
    master.AnswerPosseInvitation("A", invitation, true, city, 0);
    master.SetAssetPosse("B", AssetKind.Station, "city", posse, city, 0);
    master.SetAssetPosse("B", AssetKind.Submarine, "B-sub", posse, city, 0);
    master.AcceptWorkerPresence(city, revision, ["A"]);
    f.Reopen();
    master = f.Master;
    master.AcceptWorkerPresence(city, revision, ["A"]);
    master.AcceptWorkerPresence(anotherCity, revision, ["C"]);
    Check(master.CanManageStation("A", "city") && !master.CanManageStation("C", "city"));
    Check(master.Snapshot().Posses.Values.Count(group => group.Members.Contains("A")) == 2);
    Reject(() => master.SetAssetPosse("A", AssetKind.Station, "city", null, city, 0));
    Guid swap = Guid.NewGuid();
    Check(master.RequestSubmarineSwap(swap, city, "A", "A-sub", "B-sub").Status == SubmarineSwapStatus.Approved);
    master.ApplySubmarineSwap(swap, city, "A-parked");
    Check(master.Snapshot().HasHelmAccess("A", city, "B-sub"));
    Guid hullGift = Guid.NewGuid();
    Reject(() => master.OfferAssetGift(hullGift, "A", AssetKind.Submarine, "B-sub", "C", city, 0));
    master.AcceptWorkerPresence(city, revision, ["A", "B"]);
    Check(!master.Snapshot().HasHelmAccess("B", city, "B-sub"));
    master.OfferAssetGift(hullGift, "B", AssetKind.Submarine, "B-sub", "C", city, 0);
    master.AcceptWorkerPresence(city, revision, ["A"]);
    Reject(() => master.AnswerAssetGift("C", hullGift, true, anotherCity, 0));
    master.AcceptWorkerPresence(city, revision, ["A", "B"]);
    master.AnswerAssetGift("C", hullGift, true, anotherCity, 0);
    master.AnswerAssetGift("C", hullGift, true, anotherCity, 0);
    Check(master.Snapshot().Vessels["B-sub"] is { OwnerId: "C", PosseId: null, Checkpoint: "B-cargo" });
    Guid stationGift = Guid.NewGuid();
    master.OfferAssetGift(stationGift, "B", AssetKind.Station, "city", "C", city, 0);
    master.AnswerAssetGift("C", stationGift, true, anotherCity, 0);
    Check(master.Snapshot().Cities["city"] is { OwnerId: "C", PosseId: null });
    Check(!master.CanManageStation("A", "city") && master.CanManageStation("C", "city"));
    Check(!master.Snapshot().HasHelmAccess("A", city, "B-sub"));
}

static void PosseVesselVoyage(Fixture f)
{
    var master = f.Master;
    Guid worker = f.Sync(master.OpenCity("start").Id);
    Guid station = f.OpenCity();
    master.AcceptWorkerPresence(worker, 0, ["owner", "pilot"]);
    master.AcceptWorkerPresence(station, 0, ["observer"]);
    Guid posse = Guid.NewGuid();
    master.CreatePosse(posse, "owner", "Long Voyages", worker, 0);
    Guid invite = Guid.NewGuid();
    master.InviteToPosse(invite, "owner", posse, "pilot", worker, 0);
    master.AnswerPosseInvitation("pilot", invite, true, worker, 0);
    var vessel = master.LaunchVessel("shared-dock", "owner", "at-origin");
    master.SetVesselDocked(vessel.Id, worker, true);
    master.SetAssetPosse("owner", AssetKind.Submarine, vessel.Id, posse, worker, 0);
    Guid disconnect = Guid.NewGuid();
    master.RecordPlayerDisconnect(disconnect, worker, 0, "owner", "offline owner", 0);
    master.ConfirmPlayerRetired(disconnect, worker, 0, "owner");
    Guid move = Guid.NewGuid();
    Check(master.ReserveRoundMove(move, worker, "pilot", "east", false, vessel.Id).Disposition == TravelDisposition.StayOnWorker);
    master.CompleteRoundMove(move, worker, 0);
    Check(master.Snapshot().HasHelmAccess("pilot", worker, vessel.Id));
    Guid landing = Guid.NewGuid();
    master.PrepareWorkerArrival(landing, worker, station, vessel.Id, "owner", "post-voyage cargo",
        Checkpoint("pilot", "carried gear"), requireOccupiedDestination: true, pilotId: "pilot");
    master.ReleaseWorkerHandoff(landing, worker);
    master.CommitWorkerHandoff(landing, station, ["pilot"]);
    var landed = master.Snapshot();
    Check(landed.Vessels[vessel.Id] is { OwnerId: "owner", Berth: "city", Checkpoint: "post-voyage cargo", OperatingCrewId: null });
    Check(landed.Vessels[vessel.Id].PosseId == posse && landed.Players["pilot"].Checkpoint == "carried gear");
}

static void SwapEmptyBerth(Fixture f)
{
    Guid city = f.OpenCity();
    Guid voyage = f.OpenVoyage("east");
    f.Master.RegisterPlayer("B", voyage, "b-character");
    f.Master.LaunchVessel("B-sub", "B", "b-cargo");
    f.Master.SetAboard("B", voyage, "B-sub");
    Guid arrival = Guid.NewGuid();
    f.Master.PrepareTransfer(arrival, voyage, city, "B-sub", "b-parked", Checkpoint("B", "b-character"));
    f.Master.CommitTransfer(arrival, city, ["B"]);
    Guid swap = Guid.NewGuid();
    Check(f.Master.RequestSubmarineSwap(swap, city, "B", null, "B-sub").Status == SubmarineSwapStatus.Approved);
    f.Master.ApplySubmarineSwap(swap, city, null, $"{swap:N}.save", Checkpoint("B", "b-ashore"));
    var result = f.Master.Snapshot();
    Check(result.Vessels["B-sub"] is { OwnerId: "B", Checkpoint: "b-parked" } && result.Vessels["B-sub"].WorkerId == city &&
        result.Players["B"].Checkpoint == "b-ashore");
}

static void SwapRecovery(Fixture f)
{
    Guid city = DockBothCrews(f);
    Guid rejected = Guid.NewGuid();
    f.Master.SetVesselDocked("A-sub", city, false);
    Reject(() => f.Master.RequestSubmarineSwap(rejected, city, "B", "A-sub", "B-sub"));
    f.Master.SetVesselDocked("A-sub", city, true);
    f.Master.SetAboard("A", city, "A-sub");
    Guid accepted = Guid.NewGuid();
    Guid competing = Guid.NewGuid();
    f.Master.RequestSubmarineSwap(accepted, city, "B", "A-sub", "B-sub");
    f.Master.RequestSubmarineSwap(competing, city, "B", "A-sub", "B-sub");
    f.Master.RespondToSubmarineSwap(accepted, "A", true);
    Reject(() => f.Master.RespondToSubmarineSwap(competing, "A", true));
    Reject(() => f.Master.ApplySubmarineSwap(accepted, city, "A-cargo"));
    Reject(() => f.Master.SetAboard("B", city, "A-sub"));
    f.Master.SetAboard("A", city, null);
    f.Reopen();
    f.Master.SetPlayerLoaded("A", city, true);
    f.Master.SetPlayerLoaded("B", city, true);
    f.Master.ApplySubmarineSwap(accepted, city, "A-confirmed");
    f.Master.ApplySubmarineSwap(accepted, city, "A-duplicate");
    Check(f.Master.Snapshot().Vessels["A-sub"].Checkpoint == "A-confirmed");
    Reject(() => f.Master.RespondToSubmarineSwap(competing, "A", true));
}

static void PersonalVessel(Fixture f)
{
    Guid city = f.OpenCity();
    Guid voyage = f.OpenVoyage("west");
    f.Master.RegisterPlayer("A", city, "leader");
    f.Master.RegisterPlayer("B", city, "owner");
    f.Master.RegisterPlayer("C", city, "other crew");
    f.Master.AcceptInvite("B", f.Master.InvitePlayer("A", "B").Id);
    var vessel = f.Master.LaunchVessel("B-sub", "B", "B-cargo");
    Check(vessel.OwnerId == "B");
    f.Master.SetAboard("A", city, vessel.Id);
    f.Master.SetAboard("B", city, vessel.Id);
    Check(f.Master.CanPilot("A", city, vessel.Id) && f.Master.CanPilot("B", city, vessel.Id));

    f.Master.LeaveCrew("B");
    Check(!f.Master.CanPilot("A", city, vessel.Id) && f.Master.CanPilot("B", city, vessel.Id));
    f.Master.SetAboard("B", city, null);
    Reject(() => f.Master.PrepareTransfer(Guid.NewGuid(), city, voyage, vessel.Id, "B-cargo",
        Checkpoint("A", "leader")));

    f.Master.AcceptInvite("B", f.Master.InvitePlayer("C", "B").Id);
    f.Master.SetAboard("C", city, vessel.Id);
    Check(f.Master.CanPilot("C", city, vessel.Id) && !f.Master.CanPilot("A", city, vessel.Id));
    var transfer = f.Master.PrepareTransfer(Guid.NewGuid(), city, voyage, vessel.Id, "B-cargo",
        new Dictionary<string, string> { ["A"] = "leader", ["C"] = "other crew" });
    f.Master.LeaveCrew("B");
    Reject(() => f.Master.CommitTransfer(transfer.Id, voyage, ["A", "C"]));
    f.Master.CancelTransfer(transfer.Id, city);
    Check(f.Master.Snapshot().Vessels[vessel.Id] == vessel);
}

static void PersonalStation(Fixture f)
{
    Guid city = f.OpenCity();
    Guid voyage = f.OpenVoyage("east");
    f.Master.RegisterPlayer("A", city, "claimant");
    f.Master.RegisterPlayer("B", city, "crewmate");
    f.Master.RegisterPlayer("C", voyage, "elsewhere");
    f.Master.AcceptInvite("B", f.Master.InvitePlayer("A", "B").Id);
    Reject(() => f.Master.RecordStationClaim(city, "city", "A"));
    f.Master.ReportLoadedPlayers(city, ["A", "B"]);
    f.Master.SetPlayerLoaded("C", voyage, true);
    Reject(() => f.Master.RecordStationClaim(city, "city", "C"));
    Reject(() => f.Master.RecordStationClaim(city, "start", "A"));

    var owner = f.Master.RecordStationClaim(city, "city", "A");
    var revision = f.Master.Snapshot().WorldRevision;
    Check(owner.OwnerId == "A" && revision == 1);
    Check(f.Master.RecordStationClaim(city, "city", "A") == owner);
    Check(f.Master.Snapshot().WorldRevision == revision);
    Reject(() => f.Master.RecordStationClaim(city, "city", "B"));
    var oldCrew = f.Master.Snapshot().Players["A"].CrewId;
    f.Master.LeaveCrew("A");
    Check(f.Master.Snapshot().Crews[oldCrew].Leader == "B");
    f.Reopen();
    Check(f.Master.CanManageStation("A", "city") && !f.Master.CanManageStation("B", "city"));
    Check(f.Master.Snapshot().Cities["start"].OwnerId is null);
}

static void LegacyAssetOwners(Fixture f)
{
    Guid city = f.OpenCity();
    var oldCrew = f.Master.RegisterPlayer("A", city, "owner");
    f.Master.RegisterPlayer("B", city, "successor");
    f.Master.AcceptInvite("B", f.Master.InvitePlayer("A", "B").Id);
    f.Master.LaunchVessel("original", "A", "cargo");
    f.Master.LaunchVessel("incoming", "A", "different cargo");
    f.Master.LeaveCrew("A");

    var path = Path.Combine(f.DirectoryPath, "campaign.json");
    var save = JsonNode.Parse(File.ReadAllText(path))!;
    var legacyVessel = save["Vessels"]!["original"]!.AsObject();
    legacyVessel["CrewId"] = oldCrew.Id;
    Guid oldSwap = Guid.NewGuid();
    save["SubmarineSwaps"]![oldSwap.ToString()] = System.Text.Json.JsonSerializer.SerializeToNode(
        new SubmarineSwap(oldSwap, city, "city", "B", "A", "original", 0, "incoming", 0, SubmarineSwapStatus.Approved));
    File.WriteAllText(path, save.ToJsonString());
    f.Reopen();
    Check(f.Master.Snapshot().Vessels["original"].OwnerId == "A");
    Check(f.Master.Snapshot().SubmarineSwaps[oldSwap].Status == SubmarineSwapStatus.Cancelled);
    Check(JsonNode.Parse(File.ReadAllText(path))!["Vessels"]!["original"]!["CrewId"] is null);

    legacyVessel.Remove("OwnerId");
    var unresolvedPath = Path.Combine(f.DirectoryPath, "ownerless.json");
    var unresolved = save.ToJsonString();
    File.WriteAllText(unresolvedPath, unresolved);
    try
    {
        using var ignored = new Master(unresolvedPath, f.Clock, f.Simulation, () => throw new InvalidOperationException());
        throw new InvalidOperationException("The ownerless save should require an explicit ownership assignment.");
    }
    catch (InvalidDataException exception) when (exception.Message.Contains("original", StringComparison.Ordinal))
    {
        Check(File.ReadAllText(unresolvedPath) == unresolved);
    }
}

static void LiveWorkerHandoff(Fixture f)
{
    var link = new LocalWorkerLink(f.DirectoryPath);
    WorkerReply Request(WorkerCommand command)
    {
        link.Send(command);
        link.Process(f.Master);
        return link.Receive(command.Id) ?? throw new InvalidOperationException("Worker command had no reply.");
    }
    Guid station = Request(new(Guid.NewGuid(), WorkerAction.OpenCity, Location: "city")).WorkerId;
    Guid voyage = Request(new(Guid.NewGuid(), WorkerAction.OpenVoyage, Location: "east")).WorkerId;
    Check(Request(new(Guid.NewGuid(), WorkerAction.Pulse, station, Players: ["resident"])).Accepted);
    Check(Request(new(Guid.NewGuid(), WorkerAction.Pulse, voyage, Players: ["visitor"])).Accepted);
    Guid operation = Guid.NewGuid();
    var prepare = new WorkerCommand(Guid.NewGuid(), WorkerAction.PrepareArrival, voyage, TransferId: operation,
        DestinationId: station, VesselId: "visitor-sub", VesselCheckpoint: "checkpoint.sub",
        CharacterCheckpoints: Checkpoint("visitor", "native-character"), VesselOwner: "visitor");
    Check(Request(prepare).Accepted);
    Check(Request(prepare with { Id = Guid.NewGuid() }).Accepted);
    Check(Request(new(Guid.NewGuid(), WorkerAction.RejectHandoff, station, TransferId: operation)).Accepted);
    Check(f.Master.Snapshot().Workers[station].Status == WorkerStatus.Ready);
    operation = Guid.NewGuid();
    Check(Request(prepare with { Id = Guid.NewGuid(), TransferId = operation }).Accepted);
    var commit = new WorkerCommand(Guid.NewGuid(), WorkerAction.CommitHandoff, station,
        TransferId: operation, Players: ["visitor"]);
    Check(!Request(commit).Accepted);
    Check(!Request(new(Guid.NewGuid(), WorkerAction.ReleaseHandoff, station, TransferId: operation)).Accepted);
    Check(Request(new(Guid.NewGuid(), WorkerAction.ReleaseHandoff, voyage, TransferId: operation)).Accepted);
    Check(Request(new(Guid.NewGuid(), WorkerAction.Pulse, voyage, Players: ["visitor"])).Accepted);
    Check(!f.Master.Snapshot().Players["visitor"].IsLoaded);
    f.Reopen();
    Check(Request(commit with { Id = Guid.NewGuid() }).Accepted);
    var state = f.Master.Snapshot();
    Check(state.Players["visitor"] is { IsLoaded: true, Checkpoint: "native-character", VesselId: null });
    Check(state.Players["visitor"].WorkerId == station && state.Players["resident"].WorkerId == station);
    Check(state.Vessels["visitor-sub"] is { OwnerId: "visitor", WorkerId: null, Berth: "city" });
    Check(state.Workers[voyage].Status == WorkerStatus.Draining);
    Check(!Request(new(Guid.NewGuid(), WorkerAction.Pulse, voyage, Players: ["visitor"])).Accepted);
    Check(Request(new(Guid.NewGuid(), WorkerAction.Exited, voyage)).Accepted);
    Check(f.Master.Snapshot().Workers[voyage].Status == WorkerStatus.Stopped);
}

static void LiveStationDeparture(Fixture f)
{
    var link = new LocalWorkerLink(f.DirectoryPath);
    WorkerReply Request(WorkerAction action, Guid worker, Guid operation, string[]? players = null,
        Dictionary<string, string>? staying = null, long bootGeneration = 0)
    {
        var command = new WorkerCommand(Guid.NewGuid(), action, worker, Players: players, TransferId: operation,
            StationCheckpoint: staying is null ? null : "station.save", StationCharacters: staying,
            BootGeneration: bootGeneration);
        link.Send(command);
        link.Process(f.Master);
        return link.Receive(command.Id)!;
    }

    var master = f.Master;
    Guid station = f.OpenCity();
    master.AcceptWorkerPresence(station, 0, ["pilot", "guest", "resident"]);
    master.AcceptInvite("guest", master.InvitePlayer("pilot", "guest", station).Id, station);
    master.LaunchVessel("hull", "pilot", "original.sub");
    // The unrelated resident is aboard. The invited crewmate is still ashore.
    master.SetAboard("resident", station, "hull");
    Guid residentInvite = master.InvitePlayer("pilot", "resident").Id;
    Guid voyage = Guid.NewGuid();
    var roster = new Dictionary<string, string> { ["pilot"] = "pilot with flashlight", ["guest"] = "guest with wrench" };
    Reject(() => master.PrepareWorkerDeparture(Guid.NewGuid(), station, "west", "hull", "pilot", "guest", "voyage.sub", roster));
    Reject(() => master.PrepareWorkerDeparture(Guid.NewGuid(), station, "west", "hull", "pilot", "pilot", "voyage.sub", Checkpoint("pilot", "only")));
    Reject(() => master.PrepareWorkerDeparture(Guid.NewGuid(), station, "west", "hull", "pilot", "pilot", "voyage.sub",
        new Dictionary<string, string>(roster) { ["resident"] = "unrelated" }));
    var prepare = new WorkerCommand(Guid.NewGuid(), WorkerAction.PrepareDeparture, station, Location: "west",
        TransferId: voyage, VesselId: "hull", VesselCheckpoint: "voyage.sub", CharacterCheckpoints: roster,
        VesselOwner: "pilot", Pilot: "pilot", MissionIds: ["selected-cargo-mission"]);
    link.Send(prepare);
    link.Process(master);
    Check(link.Receive(prepare.Id)!.Accepted);
    var state = master.Snapshot();
    Check(state.Workers[voyage] is { Status: WorkerStatus.Starting, BootstrapVessel: "voyage.sub" });
    Check(state.Workers[voyage].MissionIds!.SequenceEqual(["selected-cargo-mission"]));
    Check(state.Players["resident"] is { IsLoaded: true, VesselId: null } resident && resident.WorkerId == station);
    Reject(() => master.AcceptInvite("resident", residentInvite, station));
    Reject(() => master.LeaveCrew("guest", station));
    Check(!Request(WorkerAction.ReleaseHandoff, station, voyage, staying: Checkpoint("resident", "resident with welder")).Accepted);
    f.Sync(voyage);
    Check(!Request(WorkerAction.CommitHandoff, voyage, voyage, ["pilot", "guest"]).Accepted);
    Check(!Request(WorkerAction.ReleaseHandoff, station, voyage, staying: Checkpoint("guest", "wrong")).Accepted);
    Check(Request(WorkerAction.ReleaseHandoff, station, voyage, staying: Checkpoint("resident", "resident with welder")).Accepted);
    Check(Request(WorkerAction.RestartStation, station, voyage).Accepted);
    f.Reopen();
    state = f.Master.Snapshot();
    Check(state.Workers[station] is { Status: WorkerStatus.Starting, CityId: "city", StationCheckpoint: "station.save" });
    Check(state.Players["resident"] is { IsLoaded: false, Checkpoint: "resident with welder" });
    Check(state.Transfers[voyage].SourceReleased);
    Check(!Request(WorkerAction.CommitHandoff, voyage, voyage, ["pilot", "resident"]).Accepted);
    Check(!Request(WorkerAction.Pulse, station, voyage, ["resident"]).Accepted);
    Check(f.Master.Snapshot().Workers[station].Status == WorkerStatus.Starting);
    Check(Request(WorkerAction.Pulse, station, voyage, ["resident", "pilot"],
        bootGeneration: state.Workers[station].BootGeneration).Accepted);
    Check(!f.Master.Snapshot().Players["pilot"].IsLoaded);
    Check(Request(WorkerAction.CommitHandoff, voyage, voyage, ["pilot", "guest"]).Accepted);
    state = f.Master.Snapshot();
    Check(state.Players["pilot"].WorkerId == voyage && state.Players["pilot"].Checkpoint == "pilot with flashlight");
    Check(state.Players["guest"].WorkerId == voyage && state.Players["guest"].Checkpoint == "guest with wrench");
    Check(state.Players["resident"] is { IsLoaded: true, Checkpoint: "resident with welder" } stayed && stayed.WorkerId == station);
    Check(state.Vessels["hull"] is { OwnerId: "pilot", Checkpoint: "voyage.sub" } hull && hull.WorkerId == voyage);
}

static void LateCrewJoin(Fixture f)
{
    var master = f.Master;
    Guid station = f.OpenCity();
    Guid another = f.Sync(master.OpenCity("start").Id);
    master.RegisterPlayer("pilot", station, "saved pilot");
    master.RegisterPlayer("offline", station, "initial offline checkpoint");
    master.RegisterPlayer("elsewhere", another, "saved elsewhere");
    master.AcceptWorkerPresence(station, 0, ["pilot"]);
    master.AcceptWorkerPresence(another, 0, ["elsewhere"]);
    var link = new LocalWorkerLink(f.DirectoryPath);
    WorkerReply Request(WorkerAction action, Guid worker, string player, string? invitee = null, Guid inviteId = default)
    {
        var command = new WorkerCommand(Guid.NewGuid(), action, worker, Player: player, Invitee: invitee, InviteId: inviteId);
        link.Send(command);
        link.Process(master);
        return link.Receive(command.Id)!;
    }
    Check(!Request(WorkerAction.InviteCrew, station, "pilot", "elsewhere").Accepted);
    master.AcceptInvite("elsewhere", master.InvitePlayer("pilot", "elsewhere").Id);
    Guid travel = Guid.NewGuid();
    var roster = new Dictionary<string, string> { ["pilot"] = "live pilot", ["offline"] = "saved offline" };
    Reject(() => master.PrepareWorkerDeparture(travel, station, "west", "hull", "pilot", "pilot", "voyage.sub", roster,
        provisionVessel: true));
    Check(Request(WorkerAction.LeaveCrew, another, "elsewhere").Accepted);
    master.AcceptWorkerPresence(station, 0, ["pilot", "offline"]);
    var invitation = Request(WorkerAction.InviteCrew, station, "pilot", "offline");
    Check(invitation.Accepted && invitation.InviteId != Guid.Empty);
    Check(!Request(WorkerAction.AcceptCrewInvite, station, "pilot", inviteId: invitation.InviteId).Accepted);
    Check(Request(WorkerAction.AcceptCrewInvite, station, "offline", inviteId: invitation.InviteId).Accepted);
    Reject(() => master.SaveWorkerCharacter(another, "offline", "wrong host"));
    master.SaveWorkerCharacter(station, "offline", "saved offline");
    master.AcceptWorkerPresence(station, 0, ["pilot"]);
    Reject(() => master.PrepareWorkerDeparture(travel, station, "west", "hull", "pilot", "pilot", "voyage.sub",
        new Dictionary<string, string>(roster) { ["offline"] = "unknown offline character" }, provisionVessel: true));
    master.PrepareWorkerDeparture(travel, station, "west", "hull", "pilot", "pilot", "voyage.sub", roster, provisionVessel: true);
    f.Sync(travel);
    master.ReleaseWorkerHandoff(travel, station, "station.save", new Dictionary<string, string>());
    master.CommitWorkerHandoff(travel, travel, ["pilot"]);
    var state = master.Snapshot();
    Check(state.Transfers[travel].Status == TransferStatus.Committed);
    Check(state.Players["offline"] is { IsLoaded: false, Checkpoint: "saved offline" } offline && offline.WorkerId == travel);
    master.AcceptWorkerPresence(travel, 0, ["pilot", "offline"]);
    Check(master.Snapshot().Players["offline"].IsLoaded);
    Check(master.Snapshot().Players["elsewhere"].WorkerId == another);
}

static void LiveDepartureRecovery(Fixture f)
{
    var master = f.Master;
    Guid station = f.OpenCity();
    master.AcceptWorkerPresence(station, 0, ["pilot"]);
    Guid failed = Guid.NewGuid();
    var boarded = Checkpoint("pilot", "native-character");
    master.PrepareWorkerDeparture(failed, station, "west", "hull", "pilot", "pilot", "voyage.sub", boarded, provisionVessel: true);
    master.RecoverManagedWorker(failed);
    var state = master.Snapshot();
    Check(state.Workers[failed].Status == WorkerStatus.Stopped && state.Transfers[failed].Status == TransferStatus.Cancelled);
    Check(state.Players["pilot"].IsLoaded && state.Vessels["hull"].WorkerId == station);

    Guid released = Guid.NewGuid();
    master.PrepareWorkerDeparture(released, station, "west", "hull", "pilot", "pilot", "voyage.sub", boarded);
    f.Sync(released);
    master.ReleaseWorkerHandoff(released, station, "station.save", new Dictionary<string, string>());
    Reject(() => master.CancelTransfer(released, station));
    master.RecoverManagedWorker(released);
    state = master.Snapshot();
    Check(state.Workers[released] is { Status: WorkerStatus.Starting, BootstrapVessel: "voyage.sub" });
    Check(!state.Players["pilot"].IsLoaded && state.Transfers[released] is { SourceReleased: true, Status: TransferStatus.Prepared });
    f.Sync(released);
    master.CommitWorkerHandoff(released, released, ["pilot"]);
    Check(master.Snapshot().Workers[station].Status == WorkerStatus.Ready);
}

static Dictionary<string, string> Checkpoint(string id, string contents) => new() { [id] = contents };

static void Check(bool condition, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(condition))]
    string? expression = null)
{
    if (!condition) { throw new InvalidOperationException($"Expected {expression}."); }
}

static void HostedStationRecovery(Fixture f)
{
    Guid station = f.OpenCity();
    var master = f.Master;
    master.AcceptWorkerPresence(station, 0, ["owner"]);
    master.RecordStationClaim(station, "city", "owner");
    string archive = $"{Guid.NewGuid():N}.save";
    master.SaveHostedStation(station, 0, archive, [], new Dictionary<string, string> { ["owner"] = "wrench" },
        new Dictionary<string, long> { ["owner"] = 0 });
    master.SuspendHostedWorker(station, 0);
    Reject(() => master.AcceptWorkerPresence(station, master.Snapshot().WorldRevision, ["owner"]));
    Check(master.Snapshot().PausedShiftRemaining.HasValue);
    f.Reopen();
    master = f.Master;
    master.RecoverManagedWorker(station, persistentHost: true);
    var recovered = master.Snapshot();
    Check(recovered.Workers[station] is { Status: WorkerStatus.Starting, BootGeneration: 1, StationCheckpoint: null });
    Check(recovered.Workers[station].HostedStationCheckpoint == archive);
    Check(recovered.Players["owner"] is { IsLoaded: false, Checkpoint: "wrench" });
    Check(recovered.Cities["city"].OwnerId == "owner");
    master.AcknowledgeWorld(station, recovered.WorldRevision);
    Reject(() => master.SuspendHostedWorker(station, 0));
    Reject(() => master.SaveHostedStation(station, 0, archive, [], new Dictionary<string, string>(), null));
}

static void Reject(Action action)
{
    try { action(); }
    catch (InvalidOperationException) { return; }
    throw new InvalidOperationException("Expected the requested operation to be rejected.");
}

sealed class Fixture : IDisposable
{
    public string DirectoryPath { get; } = Directory.CreateTempSubdirectory("barohub-harness-").FullName;
    public bool KeepArtifacts { get; set; }
    public HarnessClock Clock { get; } = new();
    public FixtureSimulation Simulation { get; } = new();
    public Master Master { get; private set; }

    public Fixture() => Master = Open();
    public void Reopen()
    {
        Master.Dispose();
        Master = Open();
    }

    public Guid OpenCity() => Sync(Master.OpenCity("city").Id);
    public Guid OpenVoyage(string route) => Sync(Master.OpenVoyage(Guid.NewGuid(), route).Id);
    public Guid Sync(Guid worker) { WorldRead(worker); return worker; }
    public Campaign WorldRead(Guid worker)
    {
        var world = Master.Snapshot();
        Master.AcknowledgeWorld(worker, world.WorldRevision);
        return world;
    }

    private Master Open() => new(Path.Combine(DirectoryPath, "campaign.json"), Clock, Simulation, () => new Campaign
    {
        NextShiftAt = Clock.GetUtcNow().AddMinutes(10),
        ShiftInterval = TimeSpan.FromMinutes(10),
        Cities = { ["start"] = new("start"), ["city"] = new("city") },
        Routes = { ["east"] = new("east", "start", "city"), ["west"] = new("west", "city", "start") },
        Ships = { ["supply"] = new("supply", "east", 0, 2, 12) },
        FactionReputation = { ["coalition"] = new(-100, 100, 7) }
    });

    public void Dispose()
    {
        Master.Dispose();
        if (!KeepArtifacts) { Directory.Delete(DirectoryPath, recursive: true); }
    }
}

sealed class HarnessClock : TimeProvider
{
    private long ticks = new DateTime(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc).Ticks;
    public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref ticks), TimeSpan.Zero);
    public void Advance(TimeSpan duration) => Interlocked.Add(ref ticks, duration.Ticks);
}

sealed class FixtureSimulation : IStationProgressSimulation
{
    public bool FailNext { get; set; }
    public bool FailNextStation { get; set; }

    public void MergeStationProgress(Campaign draft, string cityId, string checkpoint)
    {
        draft.NativeCheckpoint = $"{cityId}-{checkpoint}";
        if (FailNextStation)
        {
            FailNextStation = false;
            throw new InvalidOperationException("Injected station checkpoint failure.");
        }
    }

    public void Advance(Campaign draft)
    {
        foreach (var city in draft.Cities.Values.ToArray())
        {
            draft.Cities[city.Id] = city with { Research = city.Research + 1 };
        }
        foreach (var ship in draft.Ships.Values.ToArray())
        {
            if (ship.Status != ShipStatus.Underway || ship.ProgressAt(draft.Shift) < 1) { continue; }
            var destination = draft.Cities[draft.Routes[ship.RouteId].To];
            draft.Cities[destination.Id] = destination with { Supplies = destination.Supplies + ship.Cargo };
            draft.Ships[ship.Id] = ship with { Status = ShipStatus.Arrived };
        }
        if (FailNext)
        {
            FailNext = false;
            throw new InvalidOperationException("Injected simulation failure.");
        }
    }
}
