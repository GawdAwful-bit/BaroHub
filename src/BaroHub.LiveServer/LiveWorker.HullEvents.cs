using System.Reflection;
using System.Reflection.Emit;
using Barotrauma;
using Barotrauma.Networking;
using HarmonyLib;

namespace BaroHub.LiveServer;

internal sealed partial class LiveWorker
{
    private static readonly MethodInfo WritePluginEvent = AccessTools.Method(
        typeof(NetEntityEventManager).Assembly.GetType("Barotrauma.PluginData"), "WriteEvent",
        [typeof(uint), typeof(IWriteMessage), typeof(NetEntityEvent), typeof(Client)]);

    private static readonly Action<uint, IWriteMessage, NetEntityEvent, Client?> WritePluginEventPayload =
        AccessTools.MethodDelegate<Action<uint, IWriteMessage, NetEntityEvent, Client?>>(WritePluginEvent);

    private void InstallHullEventRetirement()
    {
        patches.Patch(AccessTools.DeclaredMethod(typeof(NetEntityEventManager), "Write"),
            transpiler: new HarmonyMethod(typeof(LiveWorker), nameof(WriteRetiredEventsAsEmpty)));
    }

    private static IEnumerable<CodeInstruction> WriteRetiredEventsAsEmpty(IEnumerable<CodeInstruction> instructions)
    {
        var entityId = AccessTools.PropertyGetter(typeof(NetEntityEvent), nameof(NetEntityEvent.EntityID));
        var nativeWriter = AccessTools.DeclaredMethod(typeof(NetEntityEventManager), "WriteEvent");
        var replacements = new Dictionary<MethodInfo, MethodInfo>
        {
            [entityId] = AccessTools.DeclaredMethod(typeof(LiveWorker), nameof(WireEntityId)),
            [nativeWriter] = AccessTools.DeclaredMethod(typeof(LiveWorker), nameof(WriteRemainingNativeEvent)),
            [WritePluginEvent] = AccessTools.DeclaredMethod(typeof(LiveWorker), nameof(WriteRemainingPluginEvent))
        };
        var found = new HashSet<MethodInfo>();
        foreach (var instruction in instructions)
        {
            if (instruction.operand is MethodInfo original && replacements.TryGetValue(original, out var replacement))
            {
                found.Add(original);
                instruction.opcode = OpCodes.Call;
                instruction.operand = replacement;
            }
            yield return instruction;
        }
        if (found.Count != replacements.Count)
        {
            throw new InvalidOperationException("The native event stream could not reserve empty slots for retired hull updates.");
        }
    }

    // A null entity with a zero-length payload advances the stock client's event sequence.
    private static bool IsRetiredHullEvent(NetEntityEvent entry) => entry.Entity is { } entity &&
        voyageWorker?.retiredHullEntities.Contains(entity) == true;

    private static ushort WireEntityId(NetEntityEvent entry) => IsRetiredHullEvent(entry) ? Entity.NullEntityID : entry.EntityID;

    private static void WriteRemainingNativeEvent(NetEntityEventManager manager, IWriteMessage message, NetEntityEvent entry, Client? recipient)
    {
        if (!IsRetiredHullEvent(entry) && entry is ServerEntityEvent native) { native.Write(message, recipient); }
    }

    private static void WriteRemainingPluginEvent(uint hash, IWriteMessage message, NetEntityEvent entry, Client? recipient)
    {
        if (!IsRetiredHullEvent(entry)) { WritePluginEventPayload(hash, message, entry, recipient); }
    }
}
