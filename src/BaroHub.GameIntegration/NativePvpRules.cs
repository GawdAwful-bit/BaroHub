using Barotrauma;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace BaroHub.GameIntegration;

public sealed class NativePvpRules : IDisposable
{
    private readonly Harmony patches = new("barohub.pvp");

    public NativePvpRules()
    {
        patches.Patch(AccessTools.Method(typeof(Character), nameof(Character.DamageLimb)),
            prefix: Hook(nameof(AllowPlayerDamage)));
        patches.Patch(AccessTools.Method(typeof(Structure), nameof(Structure.AddDamage),
            [typeof(int), typeof(float), typeof(Character), typeof(bool), typeof(bool)]), prefix: Hook(nameof(AllowWallDamage)));
        patches.Patch(AccessTools.Method(typeof(Item), nameof(Item.AddDamage),
            [typeof(Character), typeof(Vector2), typeof(Attack), typeof(Vector2), typeof(float), typeof(bool)]),
            prefix: Hook(nameof(AllowItemDamage)));
    }

    public void Dispose() => patches.UnpatchSelf();

    private static HarmonyMethod Hook(string name) => new(typeof(NativePvpRules), name);

    private static bool AllowPlayerDamage(Character __instance, Character? attacker, ref IEnumerable<Affliction> afflictions,
        ref float stun, ref Vector2 attackImpulse, ref bool shouldImplode)
    {
        if (attacker is not { IsRemotePlayer: true } || !__instance.IsRemotePlayer || attacker == __instance ||
            GameMain.Server.ServerSettings.AllowFriendlyFire) { return true; }
        afflictions = afflictions.Where(affliction => affliction.Prefab.IsBuff).ToArray();
        stun = 0f;
        attackImpulse = Vector2.Zero;
        shouldImplode = false;
        return afflictions.Any();
    }

    private static bool AllowWallDamage(Structure __instance, float damage, Character? attacker) =>
        damage <= 0 || AllowSubmarineDamage(__instance.Submarine, attacker);

    private static bool AllowItemDamage(Item __instance, Character? attacker) => AllowSubmarineDamage(__instance.Submarine, attacker);

    private static bool AllowSubmarineDamage(Submarine? target, Character? attacker) =>
        GameMain.Server.ServerSettings.AllowFriendlyFire || target?.Info.IsPlayer != true ||
        attacker is not { IsRemotePlayer: true } || attacker.Submarine == target;
}
