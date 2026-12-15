using Barotrauma;
using Barotrauma.Networking;

namespace BaroHub.GameIntegration;

public static class NativePlayerPresence
{
    // Call from the server's game thread. Authenticated spectators in the level count.
    public static string[] Capture()
    {
        if (GameMain.GameSession is not { IsRunning: true } || GameMain.Server is not { } server) { return []; }
        var loaded = new HashSet<string>(StringComparer.Ordinal);
        foreach (var client in server.ConnectedClients)
        {
            if (client.InGame && !client.NeedsMidRoundSync && client.AccountId.TryUnwrap(out var account) &&
                account is not UnauthenticatedAccountId)
            {
                loaded.Add(account.StringRepresentation);
            }
        }
        return loaded.Order(StringComparer.Ordinal).ToArray();
    }
}
