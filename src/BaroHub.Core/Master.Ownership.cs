namespace BaroHub;

public sealed partial class Master
{
    // A station worker calls this after validating the player's successful DLC claim.
    public City RecordStationClaim(Guid workerId, string cityId, string claimantId) => Change(draft =>
    {
        var worker = draft.Workers[workerId];
        var claimant = AvailablePlayer(draft, claimantId);
        Need(worker.Status == WorkerStatus.Ready && worker.CityId == cityId &&
            claimant.IsLoaded && claimant.WorkerId == workerId,
            "Only a loaded player at this station can receive the claim.");

        var city = draft.Cities[cityId];
        if (city.OwnerId == claimantId) { return city; }
        Need(city.OwnerId is null, "The station already has a player owner.");
        draft.WorldRevision++;
        return draft.Cities[cityId] = city with { OwnerId = claimantId };
    });

    public bool CanManageStation(string playerId, string cityId)
    {
        lock (gate)
        {
            return state.Cities.TryGetValue(cityId, out var station) &&
                state.CanManageStation(playerId, station);
        }
    }

    private static bool MayPilotVessel(Campaign campaign, Player player, Vessel vessel) =>
        campaign.MayPilotVessel(player, vessel);

    private static void CancelSwapsWithChangedAuthorization(Campaign campaign)
    {
        foreach (var swap in campaign.SubmarineSwaps.Values.Where(swap =>
            swap.Status is SubmarineSwapStatus.AwaitingApproval or SubmarineSwapStatus.Approved).ToArray())
        {
            if (!campaign.Vessels.TryGetValue(swap.IncomingId, out var incoming) || !campaign.CanUseSharedVessel(swap.RequestedBy, incoming) ||
                (swap.OutgoingId is { } outgoingId && (!campaign.Vessels.TryGetValue(outgoingId, out var outgoing) ||
                    !campaign.CanUseSharedVessel(swap.OwnerId, outgoing))))
            {
                campaign.SubmarineSwaps[swap.Id] = swap with { Status = SubmarineSwapStatus.Cancelled };
            }
        }
    }

    private static void ValidateAssetOwners(Campaign campaign)
    {
        foreach (var vessel in campaign.Vessels.Values)
        {
            if (string.IsNullOrWhiteSpace(vessel.OwnerId) || !campaign.Players.ContainsKey(vessel.OwnerId))
            {
                throw new InvalidDataException($"Submarine '{vessel.Id}' needs a recorded player owner.");
            }
        }
        foreach (var city in campaign.Cities.Values)
        {
            if (city.OwnerId is { } owner && !campaign.Players.ContainsKey(owner))
            {
                throw new InvalidDataException($"Station '{city.Id}' has an unknown player owner.");
            }
        }
    }
}
