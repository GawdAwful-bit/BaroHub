using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;
using Barotrauma.Plugins;
using HarmonyLib;

namespace BaroHub.GameIntegration;

public sealed class NativePlayerResearch
{
    private sealed record Profile(string? Committed, XElement Baseline, object Manager);
    private static NativePlayerResearch? installed;
    private readonly Assembly dlc;
    private readonly Type managerType;
    private readonly MethodInfo save, validate, isFinished, getOutpostData;
    private readonly MethodInfo select, clear, prerequisites;
    private readonly FieldInfo stationLocation, stationGenerators, technology, recipeItems, components;
    private readonly PropertyInfo generatorActive, generatorTiers, workstationGenerator, stationOwned;
    private readonly IEnumerable recipePrefabs;
    private readonly PropertyInfo requestPrefab;
    private readonly Dictionary<string, Profile> profiles = new(StringComparer.Ordinal);
    private Campaign? state;
    private string? scopedOwner;
    private object? neutral;
    private Func<Client, string?>? account;
    private Func<Client, string, bool>? canSelect;
    private Action<Client, bool>? selectionReceived;

    public NativePlayerResearch(Harmony patches)
    {
        managerType = NativeStationCapture.RequireDlcType("ResearchManager");
        dlc = managerType.Assembly;
        var data = NativeStationCapture.RequireDlcType("PersistentOutpostData");
        var generator = NativeStationCapture.RequireDlcType("ResourceGenerator");
        var workstation = NativeStationCapture.RequireDlcType("WorkstationComponent");
        var recipe = NativeStationCapture.RequireDlcType("ResearchRecipeUnlockPrefab");
        save = AccessTools.Method(managerType, "Save");
        validate = AccessTools.Method(managerType, "ValidateActiveResearch");
        isFinished = AccessTools.Method(managerType, "IsFinished", [typeof(Identifier)]);
        select = AccessTools.Method(managerType, "SelectActiveResearch");
        clear = AccessTools.Method(managerType, "ClearActiveResearch");
        prerequisites = AccessTools.Method(managerType, "HasAllPrerequisites");
        getOutpostData = AccessTools.Method(data, "GetPersistentOutpostData");
        stationLocation = AccessTools.Field(data, "Location");
        stationGenerators = AccessTools.Field(data, "ResourceGenerators");
        stationOwned = AccessTools.Property(data, "IsPlayerOwned");
        generatorActive = AccessTools.Property(generator, "IsActive");
        generatorTiers = AccessTools.Property(generator, "UnlockResearchTiers");
        components = AccessTools.Field(workstation, "WorkstationComponents");
        workstationGenerator = AccessTools.Property(workstation, "ResourceGenerator");
        technology = AccessTools.Field(recipe, "TargetTechnologyPrefab");
        recipeItems = AccessTools.Field(recipe, "unlockedItems");
        recipePrefabs = (IEnumerable)AccessTools.Field(recipe, "Prefabs").GetValue(null)!;
        requestPrefab = AccessTools.Property(AccessTools.Inner(managerType, "ClientSetActiveResearchNetworkData"), "ResearchPrefab");
        installed = this;
        patches.Patch(AccessTools.Method(managerType, "IsTierUnlocked"), prefix: Hook(nameof(UseOwnedResearchTiers)));
        patches.Patch(AccessTools.Method(generator, "Tick"), prefix: Hook(nameof(BeginProduction)), finalizer: Hook(nameof(EndProduction)));
        patches.Patch(AccessTools.Method(recipe, "UnlockRecipes"), prefix: Hook(nameof(SuppressTeamRecipes)));
        patches.Patch(AccessTools.Method(recipe, "LockRecipes"), prefix: Hook(nameof(SuppressTeamRecipes)));
        foreach (string method in new[] { "Unlock", "SelectActiveResearch", "ClearActiveResearch", "AddResearchPoints" })
        {
            patches.Patch(AccessTools.DeclaredMethod(managerType, method), transpiler: Hook(nameof(RemoveTeamBroadcast)));
        }
    }

    public void InstallWorker(Harmony patches, Func<Client, string?> accountKey,
        Func<Client, string, bool> authorizeSelection, Action<Client, bool> notifySelection)
    {
        account = accountKey;
        canSelect = authorizeSelection;
        selectionReceived = notifySelection;
        patches.Patch(AccessTools.DeclaredMethod(managerType, "OnClientRequestSetActiveResearch"),
            prefix: Hook(nameof(SelectPersonalResearch)));
        patches.Patch(AccessTools.DeclaredMethod(managerType, "SyncResearchData"), prefix: Hook(nameof(SuppressTeamRecipes)));
        patches.Patch(AccessTools.Method(typeof(MultiPlayerCampaign), "Save", [typeof(XElement), typeof(bool)]),
            prefix: Hook(nameof(BeginWorkerSave)), finalizer: Hook(nameof(EndWorkerSave)));
        patches.Patch(AccessTools.Method(typeof(GameSession), nameof(GameSession.HasUnlockedRecipe)),
            postfix: Hook(nameof(CheckPersonalRecipe)));
        patches.Patch(AccessTools.DeclaredMethod(NativeStationCapture.RequireDlcType("CheckTechnologyAction"), "DetermineSuccess"),
            prefix: Hook(nameof(CheckEventResearch)));
    }

    public void BeginAuthority(Campaign draft)
    {
        state = draft;
        profiles.Clear();
        neutral = NewManager(null);
        Bind(neutral);
    }

    public void CommitAuthority()
    {
        foreach (string owner in state!.PlayerResearch.Keys.ToArray())
        {
            var profile = Get(owner);
            InScope(owner, profile.Manager, () => validate.Invoke(profile.Manager, null));
            state.PlayerResearch[owner] = Save(profile.Manager).ToString(SaveOptions.DisableFormatting);
        }
        Bind(neutral);
        state = null;
    }

    public void EndAuthority()
    {
        if (state is null) { return; }
        scopedOwner = null;
        Bind(neutral);
        state = null;
    }

    public void UpdateWorker(Campaign world, string? stationOwner)
    {
        state = world;
        neutral ??= NewManager(null);
        scopedOwner = stationOwner;
        Bind(stationOwner is null ? neutral : Get(stationOwner).Manager);
    }

    public XElement PersonalResearch(string owner) => Save(Get(owner).Manager);

    public (XElement Baseline, XElement Proposed)? Pending(string owner)
    {
        var profile = Get(owner);
        var current = Save(profile.Manager);
        return XNode.DeepEquals(profile.Baseline, current) ? null : (profile.Baseline, current);
    }

    public void Acknowledge(string owner, XElement proposed)
    {
        if (profiles.TryGetValue(owner, out var profile))
        {
            profiles[owner] = profile with { Baseline = proposed };
        }
    }

    public Identifier[] UnlockedTiers(string owner)
    {
        if (GameMain.GameSession?.Map is not { } map || state is null) { return []; }
        var tiers = new HashSet<Identifier>();
        Location? current = Level.Loaded is { Type: LevelData.LevelType.Outpost } ? map.CurrentLocation : null;
        if (current is not null && Owner(current) == owner && Level.Loaded?.StartOutpost is { } outpost)
        {
            var connected = outpost.GetConnectedSubs().Where(sub => sub.Info.Type is SubmarineType.Outpost or SubmarineType.OutpostModule).ToHashSet();
            foreach (ItemComponent workstation in (IEnumerable)components.GetValue(null)!)
            {
                if (workstation.Item.Submarine is { } sub && (sub == outpost || connected.Contains(sub)))
                {
                    AddTiers(workstationGenerator.GetValue(workstation)!);
                }
            }
        }
        foreach (Location location in map.Locations)
        {
            if (location == current || !location.HasOutpost() || !location.Discovered || Owner(location) != owner) { continue; }
            var data = getOutpostData.Invoke(null, [location])!;
            if (stationOwned.GetValue(data) is not true) { continue; }
            foreach (object generator in (IEnumerable)stationGenerators.GetValue(data)!) { AddTiers(generator); }
        }
        return tiers.OrderBy(tier => tier.Value, StringComparer.Ordinal).ToArray();

        void AddTiers(object generator)
        {
            if (generatorActive.GetValue(generator) is true)
            {
                tiers.UnionWith((IEnumerable<Identifier>)generatorTiers.GetValue(generator)!);
            }
        }
    }

    private string? Owner(Location location)
    {
        int index = GameMain.GameSession!.Map!.Locations.IndexOf(location);
        return state?.Cities.GetValueOrDefault(index.ToString(CultureInfo.InvariantCulture))?.OwnerId;
    }

    private Profile Get(string owner)
    {
        string? committed = state?.PlayerResearch.GetValueOrDefault(owner);
        if (profiles.TryGetValue(owner, out var profile) &&
            (profile.Committed == committed || !XNode.DeepEquals(profile.Baseline, Save(profile.Manager)))) { return profile; }
        var manager = NewManager(committed is null ? null : XElement.Parse(committed));
        return profiles[owner] = new Profile(committed, Save(manager), manager);
    }

    private object NewManager(XElement? xml) => Activator.CreateInstance(managerType, [xml])!;
    private XElement Save(object manager) => (XElement)save.Invoke(manager, null)!;
    private ExtraFields Fields => ExtraFieldExtensions.GetExtraFields(GameMain.GameSession!.Campaign!, dlc);
    private void Bind(object? manager) => Fields.Set("ResearchManager", manager);
    private void InScope(string? owner, object? manager, Action action)
    {
        var previous = (scopedOwner, Fields.Get<object>("ResearchManager"));
        scopedOwner = owner;
        Bind(manager);
        try { action(); }
        finally
        {
            scopedOwner = previous.scopedOwner;
            Bind(previous.Item2);
        }
    }

    private static HarmonyMethod Hook(string name) => new(typeof(NativePlayerResearch), name);
    private static bool SuppressTeamRecipes() => false;

    private static void BeginWorkerSave(MultiPlayerCampaign __instance, out object? __state)
    {
        var fields = ExtraFieldExtensions.GetExtraFields(__instance, installed!.dlc);
        __state = fields.Get<object>("ResearchManager");
        fields.Set<object?>("ResearchManager", null);
    }

    private static void EndWorkerSave(MultiPlayerCampaign __instance, object? __state) =>
        ExtraFieldExtensions.GetExtraFields(__instance, installed!.dlc).Set("ResearchManager", __state);

    private static void BeginProduction(object __0, out (string? Owner, object? Manager)? __state)
    {
        __state = null;
        if (installed is not { state: not null } research) { return; }
        string? owner = research.Owner((Location)research.stationLocation.GetValue(__0)!);
        __state = (research.scopedOwner, research.Fields.Get<object>("ResearchManager"));
        research.scopedOwner = owner;
        research.Bind(owner is null ? research.neutral : research.Get(owner).Manager);
    }

    private static void EndProduction((string? Owner, object? Manager)? __state)
    {
        if (__state is not { } previous || installed is not { } research) { return; }
        research.scopedOwner = previous.Owner;
        research.Bind(previous.Manager);
    }

    private static bool UseOwnedResearchTiers(Identifier tierIdentifier, ref bool __result)
    {
        var research = installed!;
        __result = research.scopedOwner is { } owner && research.UnlockedTiers(owner).Contains(tierIdentifier);
        return false;
    }

    private static bool SelectPersonalResearch(object __0, Client __1)
    {
        var research = installed!;
        if (research.account?.Invoke(__1) is not { } owner || research.canSelect?.Invoke(__1, owner) != true)
        {
            research.selectionReceived?.Invoke(__1, false);
            return false;
        }
        var profile = research.Get(owner);
        var prefab = research.requestPrefab.GetValue(__0);
        bool accepted = false;
        research.InScope(owner, profile.Manager, () =>
        {
            if (prefab is null)
            {
                research.clear.Invoke(profile.Manager, null);
                accepted = true;
            }
            else if (research.prerequisites.Invoke(profile.Manager, [prefab]) is true)
            {
                research.select.Invoke(profile.Manager, [prefab]);
                accepted = true;
            }
        });
        research.selectionReceived?.Invoke(__1, accepted);
        return false;
    }

    private static void CheckPersonalRecipe(Character character, Identifier itemIdentifier, ref bool __result)
    {
        if (character is null) { return; }
        var research = installed!;
        string? owner = GameMain.Server?.ConnectedClients.FirstOrDefault(client => client.Character == character) is { } client
            ? research.account?.Invoke(client) : null;
        foreach (var prefab in research.recipePrefabs)
        {
            if (!((Identifier[])research.recipeItems.GetValue(prefab)!).Contains(itemIdentifier)) { continue; }
            __result = false;
            if (owner is null || research.isFinished.Invoke(research.Get(owner).Manager, [research.technology.GetValue(prefab)]) is not true) { continue; }
            __result = true;
            return;
        }
    }

    private static bool CheckEventResearch(EventAction __instance, ref bool? __result)
    {
        var research = installed!;
        var characters = __instance.ParentEvent.GetTargets("triggerer_player".ToIdentifier()).OfType<Character>().ToHashSet();
        if (characters.Count != 1 ||
            GameMain.Server?.ConnectedClients.FirstOrDefault(client => client.InGame && client.Character is { } character &&
                characters.Contains(character)) is not { } actor || research.account?.Invoke(actor) is not { } owner)
        {
            return true;
        }
        var technology = (Identifier)AccessTools.Property(__instance.GetType(), "TechnologyIdentifier").GetValue(__instance)!;
        __result = research.isFinished.Invoke(research.Get(owner).Manager, [technology]) is true;
        return false;
    }

    private static IEnumerable<CodeInstruction> RemoveTeamBroadcast(IEnumerable<CodeInstruction> instructions)
    {
        bool removed = false;
        foreach (var instruction in instructions)
        {
            if (instruction.operand is MethodInfo method && method.Name == "Broadcast" && method.DeclaringType == typeof(IGameNetwork))
            {
                var pop = new CodeInstruction(OpCodes.Pop);
                pop.labels.AddRange(instruction.labels);
                pop.blocks.AddRange(instruction.blocks);
                yield return pop;
                for (int i = 1; i < method.GetParameters().Length + 1; i++) { yield return new CodeInstruction(OpCodes.Pop); }
                removed = true;
            }
            else { yield return instruction; }
        }
        if (!removed) { throw new InvalidOperationException("The native research broadcast hook no longer matches Home & Harbor."); }
    }
}
