using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Networking;
using BaroHub.GameIntegration;
using BaroHub.Networking;

namespace BaroHub.LiveServer;

internal sealed partial class LiveWorker
{
    private NativePlayerResearch? playerResearch;
    private readonly Dictionary<Client, PersonalResearchSnapshot> sentResearch = [];
    private long nextResearchSync;

    private void InstallPersonalResearch(Campaign state, Worker worker)
    {
        if (!AppDomain.CurrentDomain.GetAssemblies().Any(assembly => assembly.GetName().Name == "HomeAndHarborServer")) { return; }
        NativeGeneratorIds.Install(world, patches);
        playerResearch = new NativePlayerResearch(patches);
        playerResearch.InstallWorker(patches, AccountKey, CanSelectResearch, (client, accepted) =>
        {
            // Replace optimistic client state even when native prerequisites or ownership rejected the request.
            sentResearch.Remove(client);
            if (accepted && stationCity is { } city && AccountKey(client) is { } owner)
            {
                researchSelections[(city, owner)] = worldRevision;
                nextStationCapture = 0;
            }
        });
        playerResearch.UpdateWorker(state, worker.CityId is { } city ? state.Cities[city].OwnerId : null);
    }

    private void UpdatePersonalResearch(Campaign state)
    {
        string? owner = state.Workers[options.WorkerId].CityId is { } city ? state.Cities[city].OwnerId : null;
        playerResearch?.UpdateWorker(state, owner);
    }

    private bool CanSelectResearch(Client client, string owner)
    {
        if (!options.CrewSessions || !client.InGame || client.NeedsMidRoundSync ||
            Level.Loaded is not { Type: LevelData.LevelType.Outpost } || stationCity is not { } city ||
            campaign.Map.CurrentLocationIndex != Index(city) || stationSaveError is not null) { return false; }
        var state = LocalWorkerLink.ReadWorld(statePath);
        return state.Cities[city].OwnerId == owner && state.Players.TryGetValue(owner, out var player) &&
            player.WorkerId == options.WorkerId && player.IsLoaded &&
            state.Workers[options.WorkerId] is { Status: WorkerStatus.Ready } worker && worker.BootGeneration == bootGeneration;
    }

    private void SyncPersonalResearch(Campaign state)
    {
        if (playerResearch is null || handoffs is null || Environment.TickCount64 < nextResearchSync) { return; }
        nextResearchSync = Environment.TickCount64 + 500;
        foreach (var disconnected in sentResearch.Keys.Where(client => !GameMain.Server.ConnectedClients.Contains(client)).ToArray())
        {
            sentResearch.Remove(disconnected);
        }
        foreach (var client in GameMain.Server.ConnectedClients)
        {
            if (!client.InGame || client.NeedsMidRoundSync || !handoffs.IsSceneReady(client, campaign.RoundID) ||
                AccountKey(client) is not { } owner || !state.Players.TryGetValue(owner, out var player) ||
                !player.IsLoaded || player.WorkerId != options.WorkerId) { continue; }
            var city = stationCity is { } id ? state.Cities[id] : null;
            var snapshot = new PersonalResearchSnapshot(campaign.RoundID, CanSelectResearch(client, owner),
                playerResearch.PersonalResearch(owner).ToString(SaveOptions.DisableFormatting), playerResearch.UnlockedTiers(owner),
                city?.OwnerId is not null, city is not null && state.CanManageStation(owner, city));
            if (sentResearch.TryGetValue(client, out var sent) && sent.Round == snapshot.Round && sent.CanSelect == snapshot.CanSelect &&
                sent.Projects == snapshot.Projects && sent.Tiers.SequenceEqual(snapshot.Tiers) &&
                sent.ManagedStation == snapshot.ManagedStation && sent.CanManageStation == snapshot.CanManageStation) { continue; }
            handoffs.SendPersonalResearch(client, snapshot);
            sentResearch[client] = snapshot;
        }
    }
}
