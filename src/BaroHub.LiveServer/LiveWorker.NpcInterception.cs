using System.Reflection;
using System.Reflection.Emit;
using Barotrauma;
using Barotrauma.Networking;
using BaroHub.GameIntegration;
using BaroHub.Networking;
using HarmonyLib;

namespace BaroHub.LiveServer;

internal sealed partial class LiveWorker
{
    private sealed record PendingNpcRound(LevelData Level, bool Mirror, Guid Plan, string? Route, string[] Selected,
        string? MissionCheckpoint, long Deadline, Guid? PlanRequest = null);
    private static readonly FieldInfo MissionFailed = AccessTools.Field(typeof(Mission), "failed");
    private static LiveWorker? npcWorker;
    private PendingNpcRound? pendingNpcRound;
    private NpcEncounterPlan? npcRoundPlan;
    private Dictionary<Guid, SubmarineEncounterMission> npcRoundMissions = [];
    private readonly Dictionary<Guid, NpcEncounterOutcome> npcOutcomes = [];
    private readonly HashSet<Guid> settledNpcEncounters = [];
    private readonly HashSet<Mission> npcRewards = [];
    private int npcRewardDepth;
    private (Guid Command, Guid[] Encounters)? npcSettlement;

    private void InstallNpcInterception()
    {
        npcWorker = this;
        patches.Patch(AccessTools.DeclaredMethod(typeof(GameServer), "SendStartMessage",
                [typeof(int), typeof(string), typeof(GameSession), typeof(Client), typeof(bool)]),
            transpiler: new HarmonyMethod(typeof(LiveWorker), nameof(AddNpcStartTrailer)));
        patches.Patch(AccessTools.DeclaredMethod(typeof(CampaignMode), nameof(CampaignMode.AddExtraMissions)),
            postfix: new HarmonyMethod(typeof(LiveWorker), nameof(ConfigureNpcRound)));
        patches.Patch(AccessTools.Method(typeof(Mission), nameof(Mission.End)),
            prefix: new HarmonyMethod(typeof(LiveWorker), nameof(ObserveNpcRoundEnd)),
            postfix: new HarmonyMethod(typeof(LiveWorker), nameof(ShowNpcRoundOutcome)));
        patches.Patch(AccessTools.DeclaredMethod(typeof(SubmarineEncounterMission), "DetermineCompleted"),
            prefix: new HarmonyMethod(typeof(LiveWorker), nameof(UseNpcRoundCompletion)));
        var effects = new HarmonyMethod(typeof(LiveWorker), nameof(UseAuthorityNpcEffects));
        patches.Patch(AccessTools.Method(typeof(Mission), nameof(Mission.ApplyActionsOnComplete)),
            prefix: new HarmonyMethod(typeof(LiveWorker), nameof(BeginNpcPlayerRewards)),
            finalizer: new HarmonyMethod(typeof(LiveWorker), nameof(EndNpcPlayerRewards)));
        patches.Patch(AccessTools.Method(typeof(Mission), nameof(Mission.ApplyActionsOnFailure)), prefix: effects);
        patches.Patch(AccessTools.DeclaredMethod(typeof(Mission), "ChangeLocationType"), prefix: effects);
        patches.Patch(AccessTools.DeclaredMethod(typeof(Mission), "ApplyActions"), prefix: effects);
        patches.Patch(AccessTools.DeclaredMethod(typeof(Mission), "ContinuePathTowardsDestination"), prefix: effects);
        var metadataOperation = AccessTools.GetDeclaredMethods(typeof(SetDataAction)).Single(method =>
            method.Name == "PerformOperation" && method.GetParameters() is { Length: 4 } parameters &&
            parameters[0].ParameterType == typeof(CampaignMetadata) && parameters[1].ParameterType == typeof(Identifier));
        patches.Patch(metadataOperation,
            prefix: new HarmonyMethod(typeof(LiveWorker), nameof(UseAuthorityNpcMetadata)));
    }

    private void QueueNpcRoundStart(LevelData level, bool mirror)
    {
        var map = campaign.Map;
        string? route = level.Type == LevelData.LevelType.LocationConnection
            ? $"{map.CurrentLocationIndex}>{map.SelectedLocationIndex}" : null;
        var selected = route is null ? [] : map.CurrentLocation.SelectedMissions
            .Where(mission => mission.Locations[1] == map.SelectedLocation)
            .Select(mission => mission.Prefab.Identifier.Value).Distinct(StringComparer.Ordinal).ToArray();
        string? missions = route is null ? null : NativeDepartureMissions.Capture(map, map.SelectedLocation!, selected);
        pendingNpcRound = new(level, mirror, Guid.NewGuid(), route, selected, missions, Environment.TickCount64 + 30_000);
    }

    private bool UpdateNpcInterception(Worker worker)
    {
        if (worker.Status is WorkerStatus.Draining or WorkerStatus.Stopped) { return false; }
        if (npcSettlement is { } settlement && link.Receive(settlement.Command) is { } receipt)
        {
            if (!receipt.Accepted) { throw new InvalidOperationException($"The master rejected the NPC encounter outcome: {receipt.Error}"); }
            settledNpcEncounters.UnionWith(settlement.Encounters);
            npcSettlement = null;
        }
        if (GameMain.Server.GameStarted && Level.Loaded is not null)
        {
            foreach (var (id, mission) in npcRoundMissions)
            {
                ObserveNpcOutcome(id, mission, ending: false);
            }
        }
        if (pendingNpcRound is not null)
        {
            foreach (var ship in npcRoundPlan?.Ships ?? [])
            {
                npcOutcomes.TryAdd(ship.EncounterId, NpcEncounterOutcome.Resumed);
            }
        }
        PublishNpcOutcomes();
        if (pendingNpcRound is not { } pending) { return false; }
        if (Environment.TickCount64 >= pending.Deadline) { throw new TimeoutException("The master did not prepare the NPC round in time."); }
        if (npcSettlement is not null) { return true; }

        NpcEncounterPlan? plan = null;
        if (pending.Route is { } route)
        {
            if (pending.PlanRequest is not Guid request)
            {
                Guid command = Guid.NewGuid();
                link.Send(new WorkerCommand(command, WorkerAction.PlanNpcEncounters, options.WorkerId, Location: route,
                    TransferId: pending.Plan, BootGeneration: bootGeneration, MissionIds: pending.Selected));
                pendingNpcRound = pending with { PlanRequest = command };
                return true;
            }
            if (link.Receive(request) is not { } reply) { return true; }
            plan = reply.Accepted ? reply.NpcPlan : null;
            if (plan is null) { throw new InvalidOperationException($"The master refused the NPC round plan: {reply.Error}"); }
            var latest = LocalWorkerLink.ReadWorld(statePath);
            if (ApplyWorld(latest))
            {
                NativeDepartureMissions.Select(campaign.Map, campaign.Map.SelectedLocation!, pending.Selected, pending.MissionCheckpoint);
                SaveUtil.SaveGame(session.DataPath, isSavingOnLoading: true);
            }
        }

        npcRoundPlan = plan;
        npcRoundMissions.Clear();
        npcOutcomes.Clear();
        settledNpcEncounters.Clear();
        npcRewards.Clear();
        pendingNpcRound = null;
        StartReadyRound(pending.Level, pending.Mirror);
        return false;
    }

    private void PublishNpcOutcomes()
    {
        if (npcRoundPlan is not { } plan || npcSettlement is not null) { return; }
        var results = npcOutcomes.Where(pair => !settledNpcEncounters.Contains(pair.Key))
            .Select(pair => new NpcEncounterResult(pair.Key, pair.Value)).ToArray();
        if (results.Length == 0) { return; }
        Guid command = Guid.NewGuid();
        link.Send(new WorkerCommand(command, WorkerAction.ResolveNpcEncounters, options.WorkerId,
            TransferId: plan.Id, BootGeneration: bootGeneration, NpcResults: results));
        npcSettlement = (command, results.Select(result => result.EncounterId).ToArray());
    }

    private void ObserveNpcOutcome(Guid id, SubmarineEncounterMission mission, bool ending)
    {
        if (npcOutcomes.ContainsKey(id)) { return; }
        bool reachedPort = false;
        if (ending && mission.MissionSub is { } hull)
        {
            var ship = npcRoundPlan!.Ships.Single(ship => ship.EncounterId == id);
            reachedPort = ship.From == npcRoundPlan.From ? hull.AtEndExit : hull.AtStartExit;
        }
        if (NativeNpcEncounterOutcome.Observe(mission, ending, reachedPort) is { } outcome)
        {
            npcOutcomes.Add(id, outcome);
        }
    }

    private static void ConfigureNpcRound(CampaignMode __instance, LevelData levelData)
    {
        if (npcWorker is { npcRoundPlan: { } plan } worker && ReferenceEquals(__instance, worker.campaign))
        {
            worker.npcRoundMissions = NativeNpcEncounterRound.Apply(__instance, levelData, plan);
        }
    }

    private static void ObserveNpcRoundEnd(Mission __instance)
    {
        if (npcWorker is not { } worker || __instance is not SubmarineEncounterMission encounter) { return; }
        foreach (var (id, mission) in worker.npcRoundMissions)
        {
            if (ReferenceEquals(mission, encounter)) { worker.ObserveNpcOutcome(id, mission, ending: true); }
        }
    }

    private static bool UseAuthorityNpcEffects(Mission __instance) =>
        npcWorker?.npcRoundMissions.Values.Any(mission => ReferenceEquals(mission, __instance)) != true;

    private static bool BeginNpcPlayerRewards(Mission __instance, out LiveWorker? __state)
    {
        __state = null;
        if (npcWorker is not { } worker || UseAuthorityNpcEffects(__instance)) { return true; }
        if (!TryGetNpcOutcome(__instance, out var outcome) || outcome != NpcEncounterOutcome.Completed ||
            !worker.npcRewards.Add(__instance)) { return false; }
        worker.npcRewardDepth++;
        __state = worker;
        return true;
    }

    private static Exception? EndNpcPlayerRewards(Exception? __exception, LiveWorker? __state)
    {
        if (__state is not null) { __state.npcRewardDepth--; }
        return __exception;
    }

    private static bool UseAuthorityNpcMetadata() => npcWorker?.npcRewardDepth is null or 0;

    private static bool TryGetNpcOutcome(Mission mission, out NpcEncounterOutcome outcome)
    {
        outcome = default;
        if (npcWorker is not { } worker || mission is not SubmarineEncounterMission) { return false; }
        foreach (var (id, encounter) in worker.npcRoundMissions)
        {
            if (ReferenceEquals(encounter, mission)) { return worker.npcOutcomes.TryGetValue(id, out outcome); }
        }
        return false;
    }

    private static bool UseNpcRoundCompletion(SubmarineEncounterMission __instance, ref bool __result)
    {
        if (!TryGetNpcOutcome(__instance, out var outcome)) { return true; }
        __result = outcome == NpcEncounterOutcome.Completed;
        return false;
    }

    private static void ShowNpcRoundOutcome(Mission __instance)
    {
        if (!TryGetNpcOutcome(__instance, out var outcome)) { return; }
        __instance.Completed = outcome == NpcEncounterOutcome.Completed;
        MissionFailed.SetValue(__instance, outcome == NpcEncounterOutcome.Failed);
    }

    private static void WriteNpcStartTrailer(IWriteMessage message)
    {
        if (npcWorker?.npcRoundPlan is { } plan) { NpcEncounterStart.Write(message, plan); }
    }

    private static IEnumerable<CodeInstruction> AddNpcStartTrailer(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
    {
        bool installed = false;
        foreach (var instruction in instructions)
        {
            if ((instruction.opcode == OpCodes.Call || instruction.opcode == OpCodes.Callvirt) &&
                instruction.operand is MethodInfo { Name: "Send" } send &&
                send.GetParameters() is { Length: >= 2 } parameters && parameters[0].ParameterType == typeof(IWriteMessage))
            {
                var trailing = parameters.Skip(1).Select(parameter => generator.DeclareLocal(parameter.ParameterType)).ToArray();
                var first = new CodeInstruction(OpCodes.Stloc, trailing[^1]).WithLabels(instruction.ExtractLabels());
                yield return first;
                foreach (var local in trailing.Reverse().Skip(1)) { yield return new CodeInstruction(OpCodes.Stloc, local); }
                yield return new CodeInstruction(OpCodes.Dup);
                yield return CodeInstruction.Call(typeof(LiveWorker), nameof(WriteNpcStartTrailer));
                foreach (var local in trailing) { yield return new CodeInstruction(OpCodes.Ldloc, local); }
                installed = true;
            }
            yield return instruction;
        }
        if (!installed) { throw new InvalidOperationException("The native round-start packet sender could not be patched."); }
    }
}
