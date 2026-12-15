using System.Net;
using Barotrauma.Networking;
using HarmonyLib;
using Lidgren.Network;

namespace BaroHub.GameIntegration;

// Install during plugin initialization, before the dedicated server opens sockets.
public sealed class LocalServerBinding : IDisposable
{
    private readonly Harmony patches = new("barohub.local-server-binding");

    public LocalServerBinding()
    {
        var peer = AccessTools.TypeByName("Barotrauma.Networking.LidgrenServerPeer")
            ?? throw new InvalidOperationException("Unsupported dedicated server peer.");
        var start = AccessTools.Method(peer, "Start")
            ?? throw new InvalidOperationException("The dedicated server peer has no start method.");
        patches.Patch(start, prefix: new HarmonyMethod(typeof(LocalServerBinding), nameof(BindLocalAddress)));
        if (Environment.GetEnvironmentVariable("BAROHUB_LOCAL_BIND_ADDRESS") is null)
        {
            patches.Patch(AccessTools.Method(typeof(GameServer), nameof(GameServer.StartServer)),
                prefix: new HarmonyMethod(typeof(LocalServerBinding), nameof(SkipSteamForProbes)));
        }
    }

    private static void BindLocalAddress(NetPeerConfiguration ___netPeerConfiguration)
    {
        ___netPeerConfiguration.DualStack = false;
        var address = Environment.GetEnvironmentVariable("BAROHUB_LOCAL_BIND_ADDRESS");
        ___netPeerConfiguration.LocalAddress = address is null ? IPAddress.Loopback : IPAddress.Parse(address);
        ___netPeerConfiguration.EnableUPnP = false;
    }

    private static void SkipSteamForProbes(ref bool registerToServerList) => registerToServerList = false;

    public void Dispose() => patches.UnpatchSelf();
}
