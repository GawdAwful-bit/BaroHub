using Barotrauma;
using Barotrauma.Networking;
using BaroHub.GameIntegration;
using BaroHub.Networking;
using HarmonyLib;

namespace BaroHub.Client;

public sealed partial class ClientPlugin
{
    private GameClient? encounterClient;
    private NpcEncounterPlan? encounterPlan;

    private static void InstallNpcEncounterPlanPatches(Harmony harmony)
    {
        harmony.Patch(AccessTools.DeclaredMethod(typeof(GameClient), "StartGame", [typeof(IReadMessage)]),
            prefix: new HarmonyMethod(typeof(ClientPlugin), nameof(ReadNpcEncounterPlan)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(CampaignMode), nameof(CampaignMode.AddExtraMissions)),
            postfix: new HarmonyMethod(typeof(ClientPlugin), nameof(UseNpcEncounterPlan)));
    }

    private static void ReadNpcEncounterPlan(GameClient __instance, IReadMessage inc)
    {
        if (active is not { } client) { return; }
        client.encounterClient = __instance;
        client.encounterPlan = client.Endpoint(__instance) is { } endpoint && client.workers.Contains(endpoint)
            ? NpcEncounterStart.Read(inc) : null;
    }

    private static void UseNpcEncounterPlan(CampaignMode __instance, LevelData levelData)
    {
        if (active is { encounterPlan: { } plan } client && client.encounterClient == GameMain.Client)
        {
            NativeNpcEncounterRound.Apply(__instance, levelData, plan);
        }
    }
}
