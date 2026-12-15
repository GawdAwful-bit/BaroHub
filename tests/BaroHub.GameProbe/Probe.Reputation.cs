using Barotrauma;
using Barotrauma.Networking;
using BaroHub.GameIntegration;

namespace BaroHub.GameProbe;

public sealed partial class Probe
{
    private static object VerifyCrewReputation(MultiPlayerCampaign campaign, string output)
    {
        var outpost = Level.Loaded?.StartOutpost ?? throw new InvalidOperationException("The reputation probe needs an outpost.");
        var faction = campaign.GetFaction("coalition".ToIdentifier());
        float nativeBefore = faction.Reputation.Value;
        var position = outpost.GetHulls(alsoFromConnectedSubs: false).First().WorldPosition;
        var job = JobPrefab.Prefabs.First(prefab => prefab.Identifier.Value == "mechanic");
        var first = new Client("Crew A", 1);
        var second = new Client("Crew B", 2);
        var a = CreateCharacter("reputation-a", hasAi: false);
        var b = CreateCharacter("reputation-b", hasAi: false);
        var npc = CreateCharacter("reputation-npc", hasAi: true);
        a.IsRemotePlayer = true;
        b.IsRemotePlayer = true;
        a.TeamID = b.TeamID = CharacterTeamType.Team1;
        npc.TeamID = CharacterTeamType.FriendlyNPC;
        npc.Faction = faction.Prefab.Identifier;
        const string firstAccount = "reputation-a", secondAccount = "reputation-b", leaderAccount = "reputation-leader";
        string directory = Path.Combine(output, "crew-reputation");
        string factionId = faction.Prefab.Identifier.Value;
        var simulation = new NativeWorldSimulation(Path.Combine(directory, "checkpoints"));
        string statePath = Path.Combine(directory, "campaign.json");
        using var master = new Master(statePath, TimeProvider.System, simulation, () => new Campaign
        {
            Cities = { ["station"] = new("station") },
            FactionReputation = { [factionId] = new(-100, 100, 5) }
        });
        Guid worker = master.OpenCity("station").Id;
        master.AcceptWorkerPresence(worker, 0, [firstAccount, secondAccount, leaderAccount]);
        var link = new LocalWorkerLink(directory);
        Apply(firstAccount, -75);
        Apply(leaderAccount, 25);
        master.AcceptInvite(secondAccount, master.InvitePlayer(leaderAccount, secondAccount).Id);
        string Account(Client client) => client == first ? firstAccount : secondAccount;
        var events = new List<(Client Actor, float Delta)>();
        using var adapter = new NativeCrewReputation(
            character => character == a ? first : character == b ? second : null,
            (client, reputation) => new NativeCrewReputation.Standing(
                reputation.Faction == faction ? master.Snapshot().GetEffectiveReputation(Account(client), factionId) : reputation.InitialReputation,
                reputation.Faction == faction ? (client == first ? -70 : 30) : reputation.InitialReputation),
            _ => [], (actor, reputation, delta) =>
            {
                if (reputation.Faction != faction) { throw new InvalidOperationException("The native attack selected a different faction."); }
                events.Add((actor, delta));
                Apply(Account(actor), delta);
            }, missionActor: () => second, onlyCrewActor: () => null);

        float firstPacket = WriteReputation(first);
        float secondPacket = WriteReputation(second);
        if (firstPacket != -70 || secondPacket != 30 || faction.Reputation.Value != nativeBefore ||
            HumanAIController.IsFriendly(npc, a) || !HumanAIController.IsFriendly(npc, b))
        {
            throw new InvalidOperationException("The same station did not send or evaluate private crew standings.");
        }

        campaign.OutpostNPCAttacked(npc, b, new AttackResult(damage: 40));
        var saved = LocalWorkerLink.ReadWorld(statePath);
        if (events.Count != 1 || events[0] != (second, -1f) || WriteReputation(first) != -70 || WriteReputation(second) != 29 ||
            faction.Reputation.Value != nativeBefore || saved.GetPersonalReputation(secondAccount, factionId) != 4 ||
            saved.GetPersonalReputation(leaderAccount, factionId) != 29)
        {
            throw new InvalidOperationException("The native attack did not charge the attacking crew alone.");
        }
        foreach (var character in new[] { a, b, npc }) { NativeCharacterTransfer.Retire(character); }
        Entity.Spawner.Update(createNetworkEvents: false);
        return new { firstStanding = firstPacket, secondStanding = secondPacket, actorDelta = events[0].Delta, isolatedHostility = true,
            savedIndividualStandings = true };

        void Apply(string account, float delta)
        {
            Guid id = Guid.NewGuid();
            var actor = master.Snapshot().Players[account];
            link.Send(new WorkerCommand(id, WorkerAction.PublishCrewReputation, worker,
                ReputationChange: new CrewReputationChange(worker, 0, account, actor.CrewId, factionId, delta)));
            link.Process(master);
            if (link.Receive(id) is not { Accepted: true })
            {
                throw new InvalidOperationException("The authority did not accept the native reputation event.");
            }
        }

        Character CreateCharacter(string name, bool hasAi) => Character.Create(
            new CharacterInfo(CharacterPrefab.HumanSpeciesName, name, jobOrJobPrefab: job),
            position, name, hasAi: hasAi, spawnInitialItems: false);

        float WriteReputation(Client client)
        {
            foreach (var flag in Enum.GetValues<MultiPlayerCampaign.NetFlags>())
            {
                if (flag == MultiPlayerCampaign.NetFlags.Reputation || flag == 0) { continue; }
                client.LastRecvCampaignUpdate[flag] = campaign.GetLastUpdateIdForFlag(flag);
            }
            var outbound = new WriteOnlyMessage();
            campaign.ServerWrite(outbound, client);
            var type = typeof(WriteOnlyMessage).Assembly.GetType("Barotrauma.Networking.ReadOnlyMessage", throwOnError: true)!;
            var inbound = (IReadMessage)Activator.CreateInstance(type, outbound.Buffer, false, 0, outbound.LengthBytes, null)!;
            if ((MultiPlayerCampaign.NetFlags)inbound.ReadUInt16() != MultiPlayerCampaign.NetFlags.Reputation)
            {
                throw new InvalidOperationException("The probe expected only the native reputation update.");
            }
            inbound.ReadBoolean();
            inbound.ReadByte();
            inbound.ReadByte();
            inbound.ReadUInt16();
            inbound.ReadString();
            inbound.ReadUInt16();
            int count = inbound.ReadByte();
            for (int i = 0; i < count; i++)
            {
                var id = inbound.ReadIdentifier();
                float value = inbound.ReadSingle();
                if (id == faction.Prefab.Identifier) { return value; }
            }
            throw new InvalidOperationException("The native campaign update omitted the test faction.");
        }
    }
}
