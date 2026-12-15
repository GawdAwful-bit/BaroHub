using System.Net;

namespace BaroHub;

public sealed class ClientHandoff(IEnumerable<IPEndPoint> workerEndpoints, IPAddress? advertisedAddress = null)
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(2);
    private const int MaxAttempts = 3;
    private readonly HashSet<IPEndPoint> workers = workerEndpoints.ToHashSet();
    private Guid transfer;
    private readonly HashSet<(Guid Id, bool StationRestart, IPEndPoint Target)> seen = [];
    private bool waitForDisconnect;
    private int attempts;
    private TimeSpan deadline;
    private TimeSpan retryAt;

    public bool IsPending => transfer != Guid.Empty;
    public IPEndPoint? Destination { get; private set; }
    public string DestinationName => waitForDisconnect ? "BaroHub station" : "BaroHub session";

    public ClientHandoff(IPEndPoint source, IPEndPoint destination) : this([source, destination]) { }

    public void BeginGatewayLogin()
    {
        // The worker can use the same assignment ID on later logins to the same station.
        transfer = Guid.Empty;
        Destination = null;
        seen.Clear();
    }

    public bool Accept(Guid id, IPEndPoint from, IPEndPoint target, TimeSpan now, bool stationRestart = false)
    {
        if (advertisedAddress is not null)
        {
            if (!advertisedAddress.Equals(target.Address)) { return false; }
            target = new IPEndPoint(from.Address, target.Port);
        }
        bool reroute = IsPending && id == transfer && from.Equals(Destination) && !stationRestart;
        if (id == Guid.Empty || IsPending && !reroute || !workers.Contains(from) || !workers.Contains(target) ||
            stationRestart != from.Equals(target) || !seen.Add((id, stationRestart, target)))
        {
            return false;
        }
        transfer = id;
        Destination = target;
        waitForDisconnect = stationRestart;
        attempts = 0;
        deadline = now + Lifetime;
        retryAt = now;
        return true;
    }

    public bool TryConnect(TimeSpan now, bool disconnected)
    {
        if (!IsPending || now >= deadline || now < retryAt || (!waitForDisconnect && attempts >= MaxAttempts) ||
            ((waitForDisconnect || attempts > 0) && !disconnected)) { return false; }
        attempts++;
        retryAt = now + RetryDelay;
        return true;
    }

    public bool Expire(TimeSpan now, bool disconnected)
    {
        if (!IsPending || (now < deadline && (waitForDisconnect || attempts < MaxAttempts || !disconnected || now < retryAt)))
        {
            return false;
        }
        transfer = Guid.Empty;
        return true;
    }

    public bool Complete(Guid id, IPEndPoint from)
    {
        if (!IsPending || id != transfer || !from.Equals(Destination)) { return false; }
        transfer = Guid.Empty;
        return true;
    }
}
