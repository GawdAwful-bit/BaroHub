using Barotrauma;
using Barotrauma.Networking;

namespace BaroHub.LiveServer;

internal sealed partial class LiveWorker
{
    private readonly Dictionary<Guid, (Client Client, string Confirmation)> socialReplies = [];
    private readonly HashSet<(Client Client, Guid Offer)> promptedOffers = [];

    private void HandleAssetChat(Client client, string input, bool gifts)
    {
        var state = LocalWorkerLink.ReadWorld(statePath);
        if (AccountKey(client) is not { } account || FindClient(account) != client ||
            !state.Players.TryGetValue(account, out var player) || !player.IsLoaded || player.WorkerId != options.WorkerId)
        {
            TellPlayer(client, "Load into the round before managing shared assets.");
            return;
        }
        string[] args = input.Split(' ', 4, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        string action = args.FirstOrDefault()?.ToLowerInvariant() ?? "";
        string rest = input.Length > action.Length ? input[action.Length..].Trim() : "";
        if (gifts) { HandleGift(); }
        else { HandlePosse(); }

        void HandlePosse()
        {
            switch (action)
            {
                case "list":
                    ShowList(client, state.Posses.Values.Where(posse => state.IsPosseMember(posse.Id, account))
                        .Select(posse => $"{posse.Name} ({posse.Id:D}) — {string.Join(", ", posse.Members.Select(id => NameOf(state, id)))}"),
                        "You have no posses. Use !posse create <name>.");
                    return;
                case "create" when rest.Length != 0:
                    Send(WorkerAction.CreatePosse, "Posse created. Use !posse list for its code.", location: rest);
                    return;
                case "invites":
                    ShowList(client, state.PosseInvitations.Values.Where(invite => invite.Recipient == account)
                        .Select(invite => $"{state.Posses[invite.PosseId].Name} ({invite.Id:D})"), "No pending posse invitations.");
                    return;
                case "invite" when args.Length >= 3 && Guid.TryParse(args[1], out var posse):
                    string? target = ResolvePlayer(state, client, rest[args[1].Length..].Trim(), online: false);
                    if (target is not null) { Send(WorkerAction.InviteToPosse, "Posse invitation sent.", group: posse, recipient: target); }
                    return;
                case "accept" or "decline" when Guid.TryParse(rest, out var invitation):
                    Send(WorkerAction.AnswerPosseInvitation, action == "accept" ? "Joined the posse." : "Invitation declined.",
                        invitation: invitation, accept: action == "accept");
                    return;
                case "leave" when Guid.TryParse(rest, out var leaving):
                    Send(WorkerAction.LeavePosse, "Left the posse.", group: leaving);
                    return;
                case "assets":
                    ShowAssets();
                    return;
                case "share" when args.Length == 4 && TryAssetKind(args[1], out var kind) && Guid.TryParse(args[3], out var group):
                    Send(WorkerAction.SetAssetPosse, "Asset shared with the posse.", kind, args[2], group);
                    return;
                case "unshare" when args.Length == 3 && TryAssetKind(args[1], out var kind):
                    Send(WorkerAction.SetAssetPosse, "Asset sharing removed.", kind, args[2]);
                    return;
                default:
                    TellPlayer(client, "!posse list | create <name> | invite <posse code> <player name> | invites | accept <invite code> | decline <invite code> | leave <posse code>");
                    TellPlayer(client, "!posse assets | share <sub/station> <asset ID> <posse code> | unshare <sub/station> <asset ID>");
                    return;
            }
        }

        void HandleGift()
        {
            switch (action)
            {
                case "assets": ShowAssets(); return;
                case "list":
                    ShowList(client, state.AssetGifts.Values.Where(gift => gift.Status == GiftStatus.Offered &&
                        (gift.Recipient == account || gift.Owner == account)).Select(gift =>
                        $"{gift.Kind} {gift.AssetId}, {NameOf(state, gift.Owner)} → {NameOf(state, gift.Recipient)} ({gift.Id:D})"),
                        "No pending ownership offers.");
                    return;
                case "offer" when args.Length == 4 && TryAssetKind(args[1], out var kind):
                    string? recipient = ResolvePlayer(state, client, args[3], online: true);
                    if (recipient is not null) { Send(WorkerAction.OfferGift, "Ownership offer sent.", kind, args[2], recipient: recipient); }
                    return;
                case "accept" or "decline" or "cancel" when Guid.TryParse(rest, out var gift):
                    Send(WorkerAction.AnswerGift, action == "accept" ? "Ownership transferred." : "Ownership offer closed.",
                        invitation: gift, accept: action == "accept");
                    return;
                default:
                    TellPlayer(client, "!gift assets | offer <sub/station> <asset ID> <player name> | list | accept <offer code> | decline <offer code> | cancel <offer code>");
                    return;
            }
        }

        void ShowAssets() => ShowList(client, state.Cities.Values.Where(city => city.OwnerId == account)
            .Select(city => $"Station {campaign.Map.Locations[Index(city.Id)].DisplayName.Value} ({city.Id}){Sharing(city.PosseId)}")
            .Concat(state.Vessels.Values.Where(vessel => vessel.OwnerId == account && vessel.Loss is null)
                .Select(vessel => $"Submarine {vessel.Id}{Sharing(vessel.PosseId)}")), "You have no assets to share or gift.");

        string Sharing(Guid? group) => group is Guid id && state.Posses.TryGetValue(id, out var posse) ? $" — shared with {posse.Name}" : "";

        void Send(WorkerAction command, string confirmation, AssetKind kind = default, string? location = null,
            Guid group = default, string? recipient = null, Guid invitation = default, bool accept = false)
        {
            if (socialReplies.Values.Any(pending => pending.Client == client))
            {
                TellPlayer(client, "Wait for your previous request.");
                return;
            }
            Guid id = Guid.NewGuid();
            link.Send(new WorkerCommand(id, command, options.WorkerId, Location: location, TransferId: group, Player: account,
                Invitee: recipient, InviteId: invitation, BootGeneration: bootGeneration, AssetKind: kind, Accept: accept));
            socialReplies.Add(id, (client, confirmation));
        }
    }

    private void TickAssetChat(Campaign state)
    {
        foreach (var (id, request) in socialReplies.ToArray())
        {
            if (link.Receive(id) is not { } reply) { continue; }
            socialReplies.Remove(id);
            TellPlayer(request.Client, reply.Accepted ? request.Confirmation : reply.Error ?? "The request failed.");
        }
        promptedOffers.RemoveWhere(offer => !GameMain.Server.ConnectedClients.Contains(offer.Client));
        foreach (var invitation in state.PosseInvitations.Values)
        {
            if (FindClient(invitation.Recipient) is { } client && promptedOffers.Add((client, invitation.Id)))
            {
                TellPlayer(client, $"Posse invitation from {state.Posses[invitation.PosseId].Name}. Use !posse accept {invitation.Id:D} or !posse invites.");
            }
        }
        foreach (var gift in state.AssetGifts.Values.Where(gift => gift.Status == GiftStatus.Offered))
        {
            if (FindClient(gift.Recipient) is { } client && promptedOffers.Add((client, gift.Id)))
            {
                TellPlayer(client, $"{NameOf(state, gift.Owner)} offered you {gift.Kind} {gift.AssetId}. Use !gift accept {gift.Id:D} or !gift list.");
            }
        }
    }

    private static bool TryAssetKind(string name, out AssetKind kind)
    {
        kind = name.Equals("station", StringComparison.OrdinalIgnoreCase) ? AssetKind.Station : AssetKind.Submarine;
        return kind == AssetKind.Station || name.Equals("sub", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ResolvePlayer(Campaign state, Client sender, string name, bool online)
    {
        var candidates = state.Players.Values.Where(player => (!online || player.IsLoaded) &&
            (player.Id == name || string.Equals(player.DisplayName, name, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (candidates.Length == 1) { return candidates[0].Id; }
        TellPlayer(sender, candidates.Length == 0 ? "No player matches that name." : "Several players match that name. Use their account ID.");
        return null;
    }

    private static string NameOf(Campaign state, string id) => state.Players.GetValueOrDefault(id)?.DisplayName ?? id;

    private static void ShowList(Client client, IEnumerable<string> values, string empty)
    {
        foreach (string line in values.DefaultIfEmpty(empty)) { TellPlayer(client, line); }
    }

    private static void TellPlayer(Client client, string text)
    {
        if (GameMain.Server.ConnectedClients.Contains(client)) { GameMain.Server.SendDirectChatMessage(text, client); }
    }
}
