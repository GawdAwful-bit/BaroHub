using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Networking;
using BaroHub.GameIntegration;
using HarmonyLib;

namespace BaroHub.LiveServer;

internal sealed partial class LiveWorker
{
    private sealed record CharacterOwner(string Account, long Life);

    private static LiveWorker? combatWorker;
    private static readonly AccessTools.FieldRef<MultiPlayerCampaign, List<CharacterCampaignData>> NativeCharacters =
        AccessTools.FieldRefAccess<MultiPlayerCampaign, List<CharacterCampaignData>>("characterData");
    private readonly ConditionalWeakTable<Character, CharacterOwner> characterOwners = new();
    private readonly Dictionary<Guid, string> deathReports = [];
    private NativePvpRules? pvpRules;
    private RespawnMode normalRespawnMode;
    private bool permadeath;

    private void InstallCombat(Campaign state)
    {
        normalRespawnMode = GameMain.Server.ServerSettings.RespawnMode;
        if (normalRespawnMode == RespawnMode.Permadeath) { normalRespawnMode = RespawnMode.BetweenRounds; }
        combatWorker = this;
        pvpRules = new NativePvpRules();
        patches.Patch(AccessTools.PropertySetter(typeof(ServerSettings), nameof(ServerSettings.RespawnMode)),
            prefix: new HarmonyMethod(typeof(LiveWorker), nameof(KeepPermadeathMode)));
        patches.Patch(AccessTools.Method(typeof(Character), "SetOwnerClient"),
            postfix: new HarmonyMethod(typeof(LiveWorker), nameof(TrackCharacterOwner)));
        patches.Patch(AccessTools.Method(typeof(Character), nameof(Character.Kill)),
            prefix: new HarmonyMethod(typeof(LiveWorker), nameof(CheckLivingCharacter)),
            postfix: new HarmonyMethod(typeof(LiveWorker), nameof(RecordCharacterDeath)));
        foreach (var player in state.Players.Values.Where(player => player.WorkerId == options.WorkerId && player.CharacterLife > 0))
        {
            var data = player.DeadCharacter is { } death
                ? NativeCharacterTransfer.ReadDeath(death, player.Id)
                : NativeCharacterTransfer.ReadCheckpoint(player.Checkpoint, player.Id);
            InstallNativeCharacter(player.Id, data);
        }
    }

    private void UpdateCombatSettings(Campaign state)
    {
        var settings = GameMain.Server.ServerSettings;
        if (settings.AllowFriendlyFire != state.PvpEnabled) { settings.AllowFriendlyFire = state.PvpEnabled; }
        foreach (var (id, account) in deathReports.ToArray())
        {
            if (link.Receive(id) is not { } reply) { continue; }
            deathReports.Remove(id);
            if (!reply.Accepted) { Console.Error.WriteLine($"Could not persist character death for {account}: {reply.Error}"); }
        }
    }

    private void ApplyRoundCombatSettings(Campaign state)
    {
        UpdateCombatSettings(state);
        permadeath = state.Permadeath;
        GameMain.Server.ServerSettings.RespawnMode = permadeath ? RespawnMode.Permadeath : normalRespawnMode;
    }

    private static void KeepPermadeathMode(ref RespawnMode __0)
    {
        if (combatWorker is { permadeath: true }) { __0 = RespawnMode.Permadeath; }
    }

    private static void TrackCharacterOwner(Character __instance, Client? __0)
    {
        if (combatWorker is not { } worker) { return; }
        if (__0 is null || AccountKey(__0) is not { } id)
        {
            if (!__instance.ClientDisconnected) { worker.characterOwners.Remove(__instance); }
            return;
        }
        if (worker.characterOwners.TryGetValue(__instance, out var previous) && previous.Account == id) { return; }
        var state = LocalWorkerLink.ReadWorld(worker.statePath);
        worker.characterOwners.Remove(__instance);
        worker.characterOwners.Add(__instance, new CharacterOwner(id, state.Players.GetValueOrDefault(id)?.CharacterLife ?? 0));
    }

    private static void CheckLivingCharacter(Character __instance, out bool __state) => __state = !__instance.IsDead;

    private static void RecordCharacterDeath(Character __instance, CauseOfDeathType causeOfDeath, bool __state)
    {
        if (!__state || causeOfDeath == CauseOfDeathType.Disconnected || combatWorker is not { permadeath: true } worker ||
            !__instance.IsDead || __instance.Info is not { } info ||
            !worker.characterOwners.TryGetValue(__instance, out var owner)) { return; }
        string deadCharacter = NativeCharacterTransfer.CaptureDeath(info, owner.Account);
        worker.InstallNativeCharacter(owner.Account, NativeCharacterTransfer.ReadDeath(deadCharacter, owner.Account));
        var request = new WorkerCommand(Guid.NewGuid(), WorkerAction.RecordPlayerDeath, worker.options.WorkerId,
            Player: owner.Account, PlayerCheckpoint: deadCharacter, BootGeneration: worker.bootGeneration, CharacterLife: owner.Life);
        worker.link.Send(request);
        worker.deathReports.Add(request.Id, owner.Account);
    }

    private void InstallNativeCharacter(string account, CharacterCampaignData data)
    {
        var characters = NativeCharacters(campaign);
        characters.RemoveAll(entry => entry.AccountId.TryUnwrap(out var existing) && existing.StringRepresentation == account);
        characters.Add(data);
    }

    private Dictionary<string, long> CheckpointLives(IReadOnlyDictionary<string, SourceBody> bodies) =>
        bodies.ToDictionary(pair => pair.Key,
            pair => characterOwners.TryGetValue(pair.Value.Body, out var owner) ? owner.Life : 0, StringComparer.Ordinal);
}
