using System.Collections;
using System.Reflection;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Networking;
using Barotrauma.Plugins;
using BaroHub.Networking;
using HarmonyLib;

namespace BaroHub.Client;

public sealed partial class ClientPlugin
{
    private sealed record ResearchScene(GameClient Client, MultiPlayerCampaign Campaign, PersonalResearchSnapshot Snapshot);
    private ResearchScene? researchScene;
    private Assembly? researchDlc;
    private Type researchManager = null!;
    private Type researchUI = null!;
    private Dictionary<Identifier, Identifier[]> researchRecipes = [];
    private static MethodInfo researchFinished = null!;

    private void InstallResearchPatches()
    {
        if (harmony is null || researchDlc is not null) { return; }
        researchDlc = AppDomain.CurrentDomain.GetAssemblies().SingleOrDefault(assembly => assembly.GetName().Name == "HomeAndHarborClient");
        if (researchDlc is null) { return; }
        researchManager = researchDlc.GetType("HomeAndHarbor.ResearchManager", throwOnError: true)!;
        researchUI = researchDlc.GetType("HomeAndHarbor.OutpostManagementUI", throwOnError: true)!;
        researchFinished = AccessTools.Method(researchManager, "IsFinished", [typeof(Identifier)]);
        harmony.Patch(AccessTools.Method(researchManager, "IsTierUnlocked"),
            prefix: new HarmonyMethod(typeof(ClientPlugin), nameof(ShowPersonalResearchTiers)));
        harmony.Patch(AccessTools.PropertyGetter(researchDlc.GetType("HomeAndHarbor.TechnologyUI", throwOnError: true)!, "HasPermission"),
            prefix: new HarmonyMethod(typeof(ClientPlugin), nameof(ShowPersonalResearchPermission)));
        harmony.Patch(AccessTools.Method(researchDlc.GetType("HomeAndHarbor.OutpostBuilder", throwOnError: true)!, "AllowedToManageOutpost", Type.EmptyTypes),
            prefix: new HarmonyMethod(typeof(ClientPlugin), nameof(ShowStationManagementPermission)));
        harmony.Patch(AccessTools.Method(typeof(GameSession), nameof(GameSession.HasUnlockedRecipe)),
            postfix: new HarmonyMethod(typeof(ClientPlugin), nameof(ShowPersonalRecipe)));
    }

    private void OnPersonalResearch(PersonalResearchSnapshot snapshot)
    {
        InstallResearchPatches();
        if (researchDlc is null || GameMain.Client is not { GameStarted: true } client ||
            GameMain.GameSession?.Campaign is not MultiPlayerCampaign campaign || campaign.RoundID != snapshot.Round ||
            Endpoint(client) is not { } endpoint || !workers.Contains(endpoint)) { return; }
        var manager = Activator.CreateInstance(researchManager, [XElement.Parse(snapshot.Projects)]);
        ExtraFieldExtensions.GetExtraFields(campaign, researchDlc).Set("ResearchManager", manager);
        researchScene = new ResearchScene(client, campaign, snapshot);
        if (researchRecipes.Count == 0)
        {
            var recipe = researchDlc.GetType("HomeAndHarbor.ResearchRecipeUnlockPrefab", throwOnError: true)!;
            var prefabs = (IEnumerable)AccessTools.Field(recipe, "Prefabs").GetValue(null)!;
            var technology = AccessTools.Field(recipe, "TargetTechnologyPrefab");
            var items = AccessTools.Field(recipe, "unlockedItems");
            researchRecipes = prefabs.Cast<object>().SelectMany(prefab => ((Identifier[])items.GetValue(prefab)!)
                .Select(item => (Item: item, Technology: (Identifier)technology.GetValue(prefab)!))).GroupBy(pair => pair.Item)
                .ToDictionary(group => group.Key, group => group.Select(pair => pair.Technology).Distinct().ToArray());
        }
        if (AccessTools.Field(researchUI, "Instance").GetValue(null) is not { } ui) { return; }
        if (AccessTools.Property(researchUI, "TechnologyUIs").GetValue(ui) is IEnumerable trees)
        {
            foreach (object tree in trees)
            {
                AccessTools.Method(tree.GetType(), "RecreateFramesAndTierLabels").Invoke(tree, null);
            }
        }
        if (AccessTools.Property(researchUI, "OutpostOverviewUI").GetValue(ui) is { } overview)
        {
            AccessTools.Method(overview.GetType(), "Refresh").Invoke(overview, null);
        }
    }

    private static ResearchScene? CurrentResearchScene() =>
        active?.researchScene is { } scene && GameMain.Client == scene.Client &&
        GameMain.GameSession?.Campaign == scene.Campaign && scene.Campaign.RoundID == scene.Snapshot.Round ? scene : null;

    private static bool ShowPersonalResearchTiers(Identifier tierIdentifier, ref bool __result)
    {
        if (CurrentResearchScene() is not { } scene) { return true; }
        __result = scene.Snapshot.Tiers.Contains(tierIdentifier);
        return false;
    }

    private static bool ShowPersonalResearchPermission(ref bool __result)
    {
        if (CurrentResearchScene() is not { } scene) { return true; }
        __result = scene.Snapshot.CanSelect;
        return false;
    }

    private static bool ShowStationManagementPermission(ref bool __result)
    {
        if (CurrentResearchScene() is not { Snapshot.ManagedStation: true } scene) { return true; }
        __result = scene.Snapshot.CanManageStation;
        return false;
    }

    private static void ShowPersonalRecipe(Character character, Identifier itemIdentifier, ref bool __result)
    {
        if (character != Character.Controlled || CurrentResearchScene() is not { } scene ||
            !active!.researchRecipes.TryGetValue(itemIdentifier, out var technologies)) { return; }
        var manager = ExtraFieldExtensions.GetExtraFields(scene.Campaign, active.researchDlc!).Get<object>("ResearchManager");
        __result = manager is not null && technologies.Any(technology => researchFinished.Invoke(manager, [technology]) is true);
    }
}
