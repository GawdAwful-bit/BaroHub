using Barotrauma;
using Barotrauma.Networking;
using BaroHub.Networking;

namespace BaroHub.LiveServer;

internal sealed partial class LiveWorker
{
    private readonly Dictionary<Client, long> lastNpcTrafficRequest = [];
    private long npcTrafficRevision = -1;
    private NpcShipWire[][] npcTrafficBatches = [];

    private void SendNpcTraffic(NpcTrafficRequest request, Client client)
    {
        if (handoffs is null || !handoffs.IsReady(client) || !client.InGame || client.NeedsMidRoundSync ||
            request.Round != campaign.RoundID || voyageWorld is not { NpcTraffic: { } traffic } state) { return; }

        long now = TimeProvider.System.GetTimestamp();
        if (lastNpcTrafficRequest.TryGetValue(client, out long last) &&
            TimeProvider.System.GetElapsedTime(last, now) < TimeSpan.FromSeconds(1)) { return; }
        foreach (var stale in lastNpcTrafficRequest.Keys.Where(candidate => !GameMain.Server.ConnectedClients.Contains(candidate)).ToArray())
        {
            lastNpcTrafficRequest.Remove(stale);
        }
        lastNpcTrafficRequest[client] = now;

        if (npcTrafficRevision != state.WorldRevision)
        {
            npcTrafficBatches = traffic.Ships.Select(ship => new NpcShipWire(ship.Prefab, ship.From, ship.To,
                    ship.Age, ship.Duration, ship.Path, state.NpcEncounterClaims.GetValueOrDefault(ship.EncounterId)?.Fraction ?? -1f))
                .Chunk(NpcTrafficBatch.BatchSize).ToArray();
            npcTrafficRevision = state.WorldRevision;
        }

        var time = NpcTrafficTime.Sample(state, TimeProvider.System.GetUtcNow());
        handoffs.SendNpcTrafficClock(client, new(request.Round, request.Request, npcTrafficRevision, traffic.Seed,
            traffic.LocationCount, npcTrafficBatches.Length, time.Fraction, time.ShiftSeconds, time.Running));
        if (request.CatalogRevision == npcTrafficRevision) { return; }
        for (int i = 0; i < npcTrafficBatches.Length; i++)
        {
            handoffs.SendNpcTrafficBatch(client, new(request.Round, npcTrafficRevision, i, npcTrafficBatches[i]));
        }
    }
}
