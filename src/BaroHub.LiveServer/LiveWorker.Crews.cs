using Barotrauma;
using Barotrauma.Networking;
using BaroHub.GameIntegration;
using HarmonyLib;

namespace BaroHub.LiveServer;

internal sealed partial class LiveWorker
{
    private sealed class LiveCrewControls : IDisposable
    {
        private sealed record PendingCommand(Client Sender, string Confirmation, Client? Invitee);

        private static LiveCrewControls? active;
        private readonly Harmony patches = new("barohub.live.crews");
        private readonly LocalWorkerLink link;
        private readonly string statePath;
        private readonly Guid worker;
        private readonly LiveWorker host;
        private readonly Dictionary<Guid, PendingCommand> pending = [];

        public LiveCrewControls(LiveWorker host)
        {
            this.host = host;
            link = host.link;
            statePath = host.statePath;
            worker = host.options.WorkerId;
            patches.Patch(AccessTools.Method(typeof(GameServer), nameof(GameServer.SendChatMessage)),
                prefix: new HarmonyMethod(typeof(LiveCrewControls), nameof(InterceptCrewChat)));
            patches.Patch(AccessTools.Method(typeof(GameServer), nameof(GameServer.DisconnectClient),
                [typeof(Client), typeof(PeerDisconnectPacket)]),
                prefix: new HarmonyMethod(typeof(LiveCrewControls), nameof(SaveBeforeDisconnect)));
            active = this;
        }

        public void Dispose()
        {
            if (active == this) { active = null; }
            patches.UnpatchSelf();
        }

        private static bool InterceptCrewChat(string message, Client? senderClient)
        {
            if (active is null || senderClient is null) { return true; }
            string[] parts = message.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) { return true; }
            string argument = parts.Length == 2 ? parts[1] : "";
            switch (parts[0].ToLowerInvariant())
            {
                case "!crew": active.Handle(senderClient, argument); break;
                case "!posse": active.host.HandleAssetChat(senderClient, argument, gifts: false); break;
                case "!gift": active.host.HandleAssetChat(senderClient, argument, gifts: true); break;
                default: return true;
            }
            return false;
        }

        public void Tick()
        {
            foreach (var (id, command) in pending.ToArray())
            {
                if (link.Receive(id) is not { } reply) { continue; }
                pending.Remove(id);
                Tell(command.Sender, reply.Accepted ? command.Confirmation : reply.Error ?? "Crew request failed.");
                if (reply.Accepted && command.Invitee is { } invitee)
                {
                    Tell(invitee, $"{command.Sender.Name} invited you to their crew. Type !crew accept or !crew decline.");
                }
            }
        }

        private static void SaveBeforeDisconnect(Client? client)
        {
            if (active is { } controls && client is { InGame: true } && AccountKey(client) is { } id)
            {
                controls.host.BeginDisconnect(client, id);
            }
        }

        private void Handle(Client client, string text)
        {
            if (AccountKey(client) is not { } id || FindClient(id) != client)
            {
                Tell(client, "Load into the round before managing your crew.");
                return;
            }
            var state = LocalWorkerLink.ReadWorld(statePath);
            if (!state.Players.TryGetValue(id, out var player) || player.WorkerId != worker || !player.IsLoaded)
            {
                Tell(client, "Wait for BaroHub to confirm your character in this session.");
                return;
            }
            var args = text.Split(' ', 2, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            string argument = args.Length == 2 ? args[1] : "";
            switch (args.FirstOrDefault()?.ToLowerInvariant())
            {
                case "invite":
                    var invited = GameMain.Server.ConnectedClients.Where(candidate => candidate != client &&
                        candidate.Name.Equals(argument, StringComparison.OrdinalIgnoreCase) && AccountKey(candidate) is not null).ToArray();
                    if (invited.Length != 1)
                    {
                        Tell(client, "Use !crew invite followed by the exact name of a player in this session.");
                        return;
                    }
                    Send(WorkerAction.InviteCrew, $"Crew invitation sent to {invited[0].Name}.", invited[0]);
                    return;
                case "accept":
                case "decline":
                    var action = args[0].Equals("accept", StringComparison.OrdinalIgnoreCase)
                        ? WorkerAction.AcceptCrewInvite : WorkerAction.DeclineCrewInvite;
                    var invites = state.Invites.Values.Where(invite => invite.Invitee == id &&
                        (argument.Length == 0 || invite.Id.ToString("D").Equals(argument, StringComparison.OrdinalIgnoreCase))).ToArray();
                    if (invites.Length != 1)
                    {
                        Tell(client, invites.Length == 0 ? "No matching crew invitation." : "Use !crew invites to see the invitation codes.");
                        return;
                    }
                    Send(action, action == WorkerAction.AcceptCrewInvite ? "Joined the crew." : "Crew invitation declined.",
                        inviteId: invites[0].Id);
                    return;
                case "leave":
                    Send(WorkerAction.LeaveCrew, "You now lead your own crew.");
                    return;
                case "invites":
                    var list = state.Invites.Values.Where(invite => invite.Invitee == id)
                        .Select(invite => $"{PlayerName(state.Crews[invite.CrewId].Leader)} ({invite.Id:D})").ToArray();
                    Tell(client, list.Length == 0 ? "No pending crew invitations." : string.Join(", ", list));
                    return;
                case "status":
                    var crew = state.Crews[player.CrewId];
                    var members = state.Players.Values.Where(member => member.CrewId == crew.Id).Select(member => PlayerName(member.Id));
                    Tell(client, $"Crew leader: {PlayerName(crew.Leader)}. Members: {string.Join(", ", members)}.");
                    return;
                case "reputation":
                    foreach (string faction in state.FactionReputation.Keys.Order(StringComparer.Ordinal))
                    {
                        float personal = state.GetPersonalReputation(id, faction);
                        float effective = state.GetEffectiveReputation(id, faction);
                        string name = GameMain.GameSession.Campaign?.GetFaction(faction.ToIdentifier())?.Prefab.Name.Value ?? faction;
                        Tell(client, $"{name} ({personal:0.0} personal, {effective:0.0} effective for your crew)");
                    }
                    return;
                default:
                    Tell(client, "!crew status, !crew reputation, !crew invite <name>, !crew invites, !crew accept, !crew decline, !crew leave");
                    return;
            }

            void Send(WorkerAction action, string confirmation, Client? invitee = null, Guid inviteId = default)
            {
                if (pending.Values.Any(command => command.Sender == client))
                {
                    Tell(client, "Wait for your previous crew request.");
                    return;
                }
                var command = new WorkerCommand(Guid.NewGuid(), action, worker, Player: id,
                    Invitee: invitee is null ? null : AccountKey(invitee), InviteId: inviteId);
                link.Send(command);
                pending.Add(command.Id, new PendingCommand(client, confirmation, invitee));
            }
        }

        private static string PlayerName(string id) => FindClient(id)?.Name ?? "Offline member";

        private static void Tell(Client client, string message)
        {
            if (GameMain.Server.ConnectedClients.Contains(client)) { GameMain.Server.SendDirectChatMessage(message, client); }
        }
    }
}
