using Barotrauma;
using Barotrauma.Networking;
using BaroHub.GameIntegration;

namespace BaroHub.LiveServer;

internal sealed partial class LiveWorker
{
    private sealed class LiveCrewReputation : IDisposable
    {
        private sealed record PendingChange(Guid Id, string Actor, Guid? Crew, string Faction, float Delta,
            string[]? ParticipatingPlayers);

        private readonly LiveWorker worker;
        private readonly NativeCrewReputation native;
        private readonly Queue<PendingChange> changes = new();
        private readonly Dictionary<(Guid Crew, string Leader, string Faction), float> roundStart = [];
        private readonly Dictionary<Client, float[]> sent = [];
        private Campaign state;
        private Level? lastLevel;
        private Level? voyageLevel;
        private Guid? voyageCrew;
        private Guid? outstanding;

        public LiveCrewReputation(LiveWorker worker, Campaign state)
        {
            this.worker = worker;
            this.state = state;
            native = new NativeCrewReputation(FindActorClient, GetStanding, GetCrew, ApplyChange, MissionActor, OnlyCrewActor);
        }

        public bool HasChanges => changes.Count > 0;

        public void Dispose() => native.Dispose();

        public void Tick(Campaign latest)
        {
            state = latest;
            TrackVoyageCrew();
            if (outstanding is Guid id && worker.link.Receive(id) is { } reply)
            {
                if (!reply.Accepted) { Console.Error.WriteLine($"Crew reputation update {id} was rejected: {reply.Error}"); }
                changes.Dequeue();
                outstanding = null;
            }
            if (outstanding is null && changes.TryPeek(out var pending)) { Send(pending); }

            var clients = GameMain.Server.ConnectedClients;
            foreach (var client in sent.Keys.Where(client => !clients.Contains(client)).ToArray()) { sent.Remove(client); }
            bool changed = false;
            foreach (var client in clients)
            {
                var standings = worker.campaign.Factions.Select(faction => GetStanding(client, faction.Reputation).Current).ToArray();
                if (sent.TryGetValue(client, out var old) && old.SequenceEqual(standings)) { continue; }
                sent[client] = standings;
                changed = true;
            }
            if (changed) { worker.campaign.IncrementLastUpdateIdForFlag(MultiPlayerCampaign.NetFlags.Reputation); }
        }

        private NativeCrewReputation.Standing GetStanding(Client client, Reputation reputation)
        {
            if (PlayerFor(client) is not { } player || !state.Crews.TryGetValue(player.CrewId, out var crew) ||
                !state.FactionReputation.TryGetValue(reputation.Faction.Prefab.Identifier.Value, out var rules))
            {
                return new(reputation.InitialReputation, reputation.InitialReputation);
            }

            if (Level.Loaded != lastLevel)
            {
                roundStart.Clear();
                lastLevel = Level.Loaded;
            }
            string faction = reputation.Faction.Prefab.Identifier.Value;
            float value = state.GetEffectiveReputation(player.Id, faction);
            var key = (crew.Id, crew.Leader, faction);
            roundStart.TryAdd(key, value);
            var leader = state.Players[crew.Leader];
            bool leaderLoadedHere = leader.IsLoaded && leader.WorkerId == worker.options.WorkerId;
            foreach (var change in changes.Where(change => change.Faction == faction &&
                (change.Crew == crew.Id || change.Crew is null && change.Actor == leader.Id) &&
                !state.ReputationChanges.ContainsKey(change.Id)))
            {
                if (change.ParticipatingPlayers?.Contains(leader.Id, StringComparer.Ordinal) ?? leaderLoadedHere)
                {
                    value = Math.Clamp(value + change.Delta, rules.Minimum, rules.Maximum);
                }
            }
            return new(value, roundStart[key]);
        }

        private IEnumerable<Character> GetCrew(Client client)
        {
            var player = PlayerFor(client);
            if (player is null) { return client.Character is { } body ? [body] : []; }
            return GameMain.Server.ConnectedClients.Where(candidate => candidate.InGame &&
                PlayerFor(candidate)?.CrewId == player.CrewId).Select(candidate => candidate.Character).OfType<Character>();
        }

        private void TrackVoyageCrew()
        {
            if (voyageLevel != Level.Loaded)
            {
                voyageLevel = Level.Loaded;
                voyageCrew = null;
            }
            if (voyageCrew is not null || voyageLevel?.Type != LevelData.LevelType.LocationConnection) { return; }
            Guid workerId = worker.options.WorkerId;
            if (state.RoundMoves.TryGetValue(workerId, out var move) && move.Pilot is { } pilot &&
                state.Players.TryGetValue(pilot, out var player))
            {
                voyageCrew = player.CrewId;
                return;
            }
            voyageCrew = state.Transfers.Values.FirstOrDefault(transfer => transfer.Destination == workerId &&
                transfer.Kind == TransferKind.Departure && transfer.Status != TransferStatus.Cancelled)?.DepartingCrew;
            voyageCrew ??= OnlyCrewActor() is { } actor ? PlayerFor(actor)?.CrewId : null;
        }

        private Client? MissionActor() => voyageCrew is Guid crew && voyageLevel == Level.Loaded
            ? ActiveCrewClients().Where(entry => entry.Player.CrewId == crew)
                .OrderByDescending(entry => entry.Player.Id == state.Crews[crew].Leader).FirstOrDefault().Client
            : OnlyCrewActor();

        private Client? OnlyCrewActor()
        {
            var groups = ActiveCrewClients().GroupBy(entry => entry.Player.CrewId).Take(2).ToArray();
            if (groups.Length != 1) { return null; }
            return groups[0].OrderByDescending(entry => entry.Player.Id == state.Crews[entry.Player.CrewId].Leader).First().Client;
        }

        private IEnumerable<(Client Client, Player Player)> ActiveCrewClients()
        {
            foreach (var client in GameMain.Server.ConnectedClients)
            {
                if (client is { InGame: true, NeedsMidRoundSync: false } && PlayerFor(client) is { IsLoaded: true } player)
                {
                    yield return (client, player);
                }
            }
        }

        private void ApplyChange(Client client, Reputation reputation, float delta)
        {
            if (!client.InGame || client.NeedsMidRoundSync || AccountKey(client) is not { } account) { return; }
            Guid? crew = PlayerFor(client)?.CrewId;
            // Record who took part while their native clients are still attached. The
            // master may observe a disconnect before it processes this action.
            string[]? participants = crew is null ? null : GameMain.Server.ConnectedClients
                .Where(candidate => candidate is { InGame: true, NeedsMidRoundSync: false })
                .Select(PlayerFor).OfType<Player>().Where(player => player.CrewId == crew)
                .Select(player => player.Id).Append(account).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            changes.Enqueue(new PendingChange(Guid.NewGuid(), account, crew,
                reputation.Faction.Prefab.Identifier.Value, delta, participants));
        }

        private void Send(PendingChange pending)
        {
            Guid workerId = worker.options.WorkerId;
            if (!state.Players.TryGetValue(pending.Actor, out var actor) || !actor.IsLoaded && pending.ParticipatingPlayers is null)
            {
                if (FindClient(pending.Actor) is null) { changes.Dequeue(); }
                return;
            }
            if (actor.WorkerId != workerId || (pending.Crew is Guid crew && actor.CrewId != crew))
            {
                changes.Dequeue();
                Console.Error.WriteLine($"Crew reputation update {pending.Id} no longer has its original crew on this worker.");
                return;
            }
            var change = new CrewReputationChange(workerId, worker.bootGeneration, actor.Id, actor.CrewId,
                pending.Faction, pending.Delta, pending.ParticipatingPlayers);
            try
            {
                worker.link.Send(new WorkerCommand(pending.Id, WorkerAction.PublishCrewReputation, workerId, ReputationChange: change));
                outstanding = pending.Id;
            }
            catch (IOException error) { Console.Error.WriteLine($"Waiting to publish crew reputation: {error.Message}"); }
        }

        private Player? PlayerFor(Client client) => AccountKey(client) is { } account &&
            state.Players.TryGetValue(account, out var player) && player.WorkerId == worker.options.WorkerId ? player : null;

        private static Client? FindActorClient(Character character) => character.IsRemotePlayer
            ? GameMain.Server.ConnectedClients.FirstOrDefault(client => client.Character == character)
            : null;
    }
}
