namespace BaroHub;

public sealed record Posse(Guid Id, string Name, string Leader, string[] Members);
public sealed record PosseInvitation(Guid Id, Guid PosseId, string Recipient);
public enum AssetKind { Submarine, Station }
public enum GiftStatus { Offered, Accepted, Declined }
public sealed record AssetGift(Guid Id, AssetKind Kind, string AssetId, string Owner, string Recipient,
    GiftStatus Status = GiftStatus.Offered, long? StationRevision = null);

public sealed partial class Master
{
    public void CreatePosse(Guid id, string actor, string name, Guid workerId, long generation) => Change(draft =>
    {
        RequireSocialActor(draft, actor, workerId, generation);
        name = name.Trim();
        Need(name.Length is > 0 and <= 48 && !name.Any(char.IsControl), "Enter a posse name of 1 to 48 characters.");
        if (draft.Posses.ContainsKey(id)) { return false; }
        Need(!draft.Posses.Values.Any(posse => posse.Leader == actor && posse.Name.Equals(name, StringComparison.OrdinalIgnoreCase)),
            "You already lead a posse with that name.");
        draft.Posses.Add(id, new Posse(id, name, actor, [actor]));
        return true;
    });

    public void InviteToPosse(Guid operation, string actor, Guid posseId, string recipient, Guid workerId, long generation) => Change(draft =>
    {
        RequireSocialActor(draft, actor, workerId, generation);
        var posse = draft.Posses[posseId];
        Need(posse.Leader == actor, "Only the posse leader can invite players.");
        Need(draft.Players.ContainsKey(recipient) && !draft.IsPosseMember(posseId, recipient), "That player cannot join this posse.");
        Need(!draft.PosseInvitations.Values.Any(invite => invite.PosseId == posseId && invite.Recipient == recipient && invite.Id != operation),
            "That player already has an invitation.");
        draft.PosseInvitations.TryAdd(operation, new PosseInvitation(operation, posseId, recipient));
        return true;
    });

    public void AnswerPosseInvitation(string actor, Guid invitationId, bool accept, Guid workerId, long generation) => Change(draft =>
    {
        RequireSocialActor(draft, actor, workerId, generation);
        var invite = draft.PosseInvitations[invitationId];
        Need(invite.Recipient == actor, "That invitation belongs to another player.");
        if (accept)
        {
            var posse = draft.Posses[invite.PosseId];
            if (!draft.IsPosseMember(posse.Id, actor)) { draft.Posses[posse.Id] = posse with { Members = [.. posse.Members, actor] }; }
        }
        return draft.PosseInvitations.Remove(invitationId);
    });

    public void LeavePosse(string actor, Guid posseId, Guid workerId, long generation) => Change(draft =>
    {
        RequireSocialActor(draft, actor, workerId, generation);
        var posse = draft.Posses[posseId];
        Need(draft.IsPosseMember(posseId, actor), "You are not a member of this posse.");
        var remaining = posse.Members.Where(member => member != actor).ToArray();
        foreach (var station in draft.Cities.Values.Where(asset => asset.PosseId == posseId && asset.OwnerId == actor).ToArray())
        {
            draft.Cities[station.Id] = station with { PosseId = null };
        }
        foreach (var vessel in draft.Vessels.Values.Where(asset => asset.PosseId == posseId && asset.OwnerId == actor).ToArray())
        {
            RequireVesselSharingIdle(draft, vessel.Id);
            draft.Vessels[vessel.Id] = vessel with { PosseId = null };
        }
        CancelSwapsWithChangedAuthorization(draft);
        if (remaining.Length > 0)
        {
            draft.Posses[posseId] = posse with { Members = remaining, Leader = posse.Leader == actor ? remaining[0] : posse.Leader };
            return true;
        }
        foreach (var invite in draft.PosseInvitations.Values.Where(invite => invite.PosseId == posseId).ToArray())
        {
            draft.PosseInvitations.Remove(invite.Id);
        }
        return draft.Posses.Remove(posseId);
    });

    public void SetAssetPosse(string actor, AssetKind kind, string asset, Guid? posse, Guid workerId, long generation) => Change(draft =>
    {
        RequireSocialActor(draft, actor, workerId, generation);
        Need(posse is null || draft.IsPosseMember(posse, actor), "You can only share assets with a posse you belong to.");
        RequireAssetOwner(draft, kind, asset, actor);
        if (kind == AssetKind.Station) { draft.Cities[asset] = draft.Cities[asset] with { PosseId = posse }; }
        else
        {
            RequireVesselSharingIdle(draft, asset);
            draft.Vessels[asset] = draft.Vessels[asset] with { PosseId = posse };
        }
        CancelSwapsWithChangedAuthorization(draft);
        return true;
    });

    public void OfferAssetGift(Guid operation, string actor, AssetKind kind, string asset, string recipient,
        Guid workerId, long generation) => Change(draft =>
    {
        RequireSocialActor(draft, actor, workerId, generation);
        Need(actor != recipient && IsOnline(draft, recipient), "The recipient must be another online player.");
        RequireAssetOwner(draft, kind, asset, actor);
        if (draft.AssetGifts.ContainsKey(operation)) { return false; }
        Need(!draft.AssetGifts.Values.Any(gift => gift.Owner == actor && gift.Kind == kind && gift.AssetId == asset && gift.Status == GiftStatus.Offered),
            "Resolve the outstanding gift offer for this asset first.");
        draft.AssetGifts.Add(operation, new AssetGift(operation, kind, asset, actor, recipient));
        return true;
    });

    public void AnswerAssetGift(string actor, Guid operation, bool accept, Guid workerId, long generation) => Change(draft =>
    {
        RequireSocialActor(draft, actor, workerId, generation);
        var gift = draft.AssetGifts[operation];
        Need(gift.Recipient == actor || !accept && gift.Owner == actor, "Only the recipient can accept the gift.");
        var outcome = accept ? GiftStatus.Accepted : GiftStatus.Declined;
        if (gift.Status == outcome) { return false; }
        Need(gift.Status == GiftStatus.Offered, "That offer has already been resolved.");
        if (accept)
        {
            Need(IsOnline(draft, gift.Owner), "The owner must be online to complete the gift.");
            AvailablePlayer(draft, gift.Owner);
            RequireAssetOwner(draft, gift.Kind, gift.AssetId, gift.Owner);
            if (gift.Kind == AssetKind.Station)
            {
                var station = draft.Cities[gift.AssetId];
                Need(!IsMovingInto(draft, station.Id, null) && !draft.Workers.Values.Any(worker => worker.CityId == station.Id &&
                    (HasPendingMove(draft, worker.Id) || HasPreparedTransfer(draft, worker.Id))), "The station is changing rounds.");
                draft.Cities[station.Id] = station with { OwnerId = actor, PosseId = null };
                draft.WorldRevision++;
            }
            else
            {
                var vessel = draft.Vessels[gift.AssetId];
                Need(vessel.Berth is not null && (vessel.WorkerId is not Guid current ||
                    draft.Workers[current].CityId == vessel.Berth && !HasPendingMove(draft, current) && !HasPreparedTransfer(draft, current)) &&
                    !draft.Transfers.Values.Any(transfer => transfer.VesselId == vessel.Id && transfer.Status == TransferStatus.Prepared) &&
                    !draft.SubmarineSwaps.Values.Any(swap => (swap.IncomingId == vessel.Id || swap.OutgoingId == vessel.Id) &&
                        swap.Status is SubmarineSwapStatus.AwaitingApproval or SubmarineSwapStatus.Approved),
                    "Dock or park the submarine and finish any pending swap before transferring it.");
                draft.Vessels[vessel.Id] = vessel with { OwnerId = actor, PosseId = null, OperatingCrewId = null };
            }
        }
        draft.AssetGifts[operation] = gift with
        {
            Status = outcome,
            StationRevision = accept && gift.Kind == AssetKind.Station ? draft.WorldRevision : null
        };
        return true;
    });

    private static void RequireAssetOwner(Campaign draft, AssetKind kind, string asset, string owner)
    {
        bool owns = kind switch
        {
            AssetKind.Station => draft.Cities.TryGetValue(asset, out var city) && city.OwnerId == owner,
            AssetKind.Submarine => draft.Vessels.TryGetValue(asset, out var vessel) && vessel.OwnerId == owner && vessel.Loss is null,
            _ => false
        };
        Need(owns, "You do not own that available asset.");
    }

    private static bool HasPreparedTransfer(Campaign draft, Guid workerId) => draft.Transfers.Values.Any(transfer =>
        transfer.Status == TransferStatus.Prepared && (transfer.Source == workerId || transfer.Destination == workerId));

    private static void RequireVesselSharingIdle(Campaign draft, string vesselId) => Need(!draft.Transfers.Values.Any(transfer =>
        transfer.Status == TransferStatus.Prepared && transfer.VesselId == vesselId), "Wait for the submarine's handoff to finish before changing its sharing.");

    private static bool IsOnline(Campaign draft, string player) => draft.Players.TryGetValue(player, out var account) &&
        account.IsLoaded && account.Reconnect is null && draft.Workers.TryGetValue(account.WorkerId, out var worker) &&
        worker.Status == WorkerStatus.Ready && !worker.HostSuspended;

    private static void RequireSocialActor(Campaign draft, string actor, Guid workerId, long generation)
    {
        RequireCrewCommandWorker(draft, AvailablePlayer(draft, actor), workerId);
        Need(draft.Workers[workerId].BootGeneration == generation && IsOnline(draft, actor), "This player is no longer online in this session.");
    }
}
