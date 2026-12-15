using Barotrauma;
using Barotrauma.Networking;
using HarmonyLib;

namespace BaroHub.GameIntegration;

public sealed class NativeCrewReputation : IDisposable
{
    public readonly record struct Standing(float Current, float RoundStart);

    private readonly record struct Scope(Client? Client, bool CanChange);
    private static NativeCrewReputation? active;
    [ThreadStatic] private static Scope current;

    private readonly Harmony patches = new("barohub.reputation");
    private readonly Func<Character, Client?> findClient;
    private readonly Func<Client, Reputation, Standing> getStanding;
    private readonly Func<Client, IEnumerable<Character>> getCrew;
    private readonly Action<Client, Reputation, float> changeStanding;
    private readonly Func<Client?>? missionActor;
    private readonly Func<Client?>? onlyCrewActor;

    public NativeCrewReputation(Func<Character, Client?> findClient, Func<Client, Reputation, Standing> getStanding,
        Func<Client, IEnumerable<Character>> getCrew, Action<Client, Reputation, float> changeStanding,
        Func<Client?>? missionActor = null, Func<Client?>? onlyCrewActor = null)
    {
        this.findClient = findClient;
        this.getStanding = getStanding;
        this.getCrew = getCrew;
        this.changeStanding = changeStanding;
        this.missionActor = missionActor;
        this.onlyCrewActor = onlyCrewActor;
        PatchScope(typeof(MultiPlayerCampaign), nameof(MultiPlayerCampaign.ServerWrite), nameof(BeginCampaignWrite));
        PatchScope(typeof(MultiPlayerCampaign), nameof(MultiPlayerCampaign.ServerRead), nameof(BeginCampaignRead));
        PatchScope(typeof(CampaignMode), nameof(CampaignMode.OutpostNPCAttacked), nameof(BeginNpcAttack));
        PatchScope(typeof(CampaignMode), "NPCInteract", nameof(BeginNpcInteraction));
        PatchScope(typeof(HumanAIController), nameof(HumanAIController.PlantUprooted), nameof(BeginPlantOffense));
        PatchScope(typeof(HumanAIController), nameof(HumanAIController.StructureDamaged), nameof(BeginNpcAttack));
        PatchScope(typeof(HumanAIController), nameof(HumanAIController.ItemTaken), nameof(BeginTheft));
        PatchScope(typeof(HumanAIController), nameof(HumanAIController.ApplyStealingReputationLoss), nameof(BeginTheftPenalty));
        PatchScope(typeof(HumanAIController), nameof(HumanAIController.IsFriendly), nameof(BeginFriendlinessCheck),
            [typeof(Character), typeof(Character), typeof(bool), typeof(bool), typeof(bool)]);
        if (missionActor is not null)
        {
            PatchScope(typeof(Mission), nameof(Mission.ApplyActionsOnComplete), nameof(BeginMissionReward));
        }
        if (onlyCrewActor is not null)
        {
            PatchScope(AccessTools.TypeByName("Barotrauma.ReputationAction"), "Update", nameof(BeginScriptedChange));
        }
        patches.Patch(AccessTools.PropertyGetter(typeof(Reputation), nameof(Reputation.Value)), prefix: Hook(nameof(ReadValue)));
        patches.Patch(AccessTools.PropertySetter(typeof(Reputation), nameof(Reputation.Value)), prefix: Hook(nameof(WriteValue)));
        patches.Patch(AccessTools.PropertyGetter(typeof(Reputation), nameof(Reputation.ReputationAtRoundStart)),
            prefix: Hook(nameof(ReadRoundStart)));
        patches.Patch(AccessTools.Method(typeof(Reputation), nameof(Reputation.GetReputationChangeMultiplier)),
            prefix: Hook(nameof(GetCrewMultiplier)));
        active = this;
    }

    public void Dispose()
    {
        patches.UnpatchSelf();
        if (active == this) { active = null; }
        current = default;
    }

    private void PatchScope(Type type, string method, string prefix, Type[]? parameters = null) =>
        patches.Patch(AccessTools.Method(type, method, parameters), prefix: Hook(prefix), finalizer: Hook(nameof(RestoreScope)));

    private static HarmonyMethod Hook(string method) => new(typeof(NativeCrewReputation), method);

    private static void BeginCampaignWrite(Client c, out Scope __state) => Begin(c, canChange: false, out __state);
    private static void BeginCampaignRead(Client sender, out Scope __state) => Begin(sender, canChange: true, out __state);
    private static void BeginNpcAttack(Character attacker, out Scope __state) => Begin(Find(attacker), canChange: true, out __state);
    private static void BeginNpcInteraction(Character interactor, out Scope __state) => Begin(Find(interactor), canChange: true, out __state);
    private static void BeginPlantOffense(Character offender, out Scope __state) => Begin(Find(offender), canChange: true, out __state);
    private static void BeginTheft(Character thief, out Scope __state) => Begin(Find(thief), canChange: true, out __state);

    private static void BeginTheftPenalty(Item item, out Scope __state) =>
        Begin(current.Client ?? Find(item.GetRootInventoryOwner() as Character) ?? active?.onlyCrewActor?.Invoke(),
            canChange: true, out __state);

    private static void BeginMissionReward(out Scope __state) => Begin(active?.missionActor?.Invoke(), canChange: true, out __state);

    private static void BeginScriptedChange(object __instance, out Scope __state)
    {
        var parent = AccessTools.Property(__instance.GetType(), "ParentEvent")?.GetValue(__instance) as ScriptedEvent;
        var clients = parent?.GetTargets("triggerer_player".ToIdentifier()).OfType<Character>()
            .Select(Find).OfType<Client>().Distinct().ToArray() ?? [];
        Begin(clients.Length == 1 ? clients[0] : active?.onlyCrewActor?.Invoke(), canChange: true, out __state);
    }

    private static void BeginFriendlinessCheck(Character me, Character other, out Scope __state) =>
        Begin(Find(me) ?? Find(other), canChange: false, out __state);

    private static Client? Find(Character? character) => character is null ? null : active?.findClient(character);

    private static void Begin(Client? client, bool canChange, out Scope prior)
    {
        prior = current;
        if (client is not null) { current = new Scope(client, canChange); }
    }

    private static void RestoreScope(Scope __state) => current = __state;

    private static bool ReadValue(Reputation __instance, ref float __result)
    {
        if (__instance.Faction is null || current.Client is not { } client || active is null) { return true; }
        __result = active.getStanding(client, __instance).Current;
        return false;
    }

    private static bool ReadRoundStart(Reputation __instance, ref float __result)
    {
        if (__instance.Faction is null || current.Client is not { } client || active is null) { return true; }
        __result = active.getStanding(client, __instance).RoundStart;
        return false;
    }

    private static bool WriteValue(Reputation __instance, float value)
    {
        if (__instance.Faction is null || current.Client is not { } client || active is null) { return true; }
        if (current.CanChange)
        {
            float delta = value - active.getStanding(client, __instance).Current;
            if (float.IsFinite(delta) && delta != 0) { active.changeStanding(client, __instance, delta); }
        }
        return false;
    }

    private static bool GetCrewMultiplier(Reputation __instance, float reputationChange, ref float __result)
    {
        if (__instance.Faction is null || current.Client is not { } client || active is null) { return true; }
        __result = 1;
        if (reputationChange == 0) { return false; }
        var stat = reputationChange > 0 ? StatTypes.ReputationGainMultiplier : StatTypes.ReputationLossMultiplier;
        var crew = active.getCrew(client).ToArray();
        if (crew.Length > 0)
        {
            __result = (1 + crew.Max(character => character.GetStatValue(stat, includeSaved: false))) *
                (1 + crew.Max(character => character.Info?.GetSavedStatValue(stat, __instance.Identifier) ?? 0));
        }
        return false;
    }
}
