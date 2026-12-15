using System.Text.Json;
using Barotrauma.Networking;

namespace BaroHub.Networking;

// The trailer travels with the game's reliable STARTGAME packet, before either peer generates the level.
internal static class NpcEncounterStart
{
    private const uint Trailer = 0x31454842; // BHE1
    private const int FooterBytes = 8;
    private const int MaxPlanBytes = 48 * 1024;

    public static void Write(IWriteMessage message, NpcEncounterPlan plan)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(plan);
        if (bytes.Length > MaxPlanBytes) { throw new InvalidDataException("The NPC round plan is too large."); }
        message.WritePadBits();
        message.WriteBytes(bytes, 0, bytes.Length);
        message.WriteInt32(bytes.Length);
        message.WriteUInt32(Trailer);
    }

    public static NpcEncounterPlan? Read(IReadMessage message)
    {
        int start = message.BitPosition;
        if (message.LengthBits % 8 != 0 || message.LengthBits - start <= FooterBytes * 8) { return null; }
        try
        {
            int footer = message.LengthBits - FooterBytes * 8;
            message.BitPosition = footer;
            int size = message.ReadInt32();
            if (message.ReadUInt32() != Trailer) { return null; }
            if (size is <= 0 or > MaxPlanBytes || footer - size * 8 < start)
            {
                throw new InvalidDataException("The NPC round plan has an invalid length.");
            }
            message.BitPosition = footer - size * 8;
            return JsonSerializer.Deserialize<NpcEncounterPlan>(message.ReadBytes(size))
                ?? throw new InvalidDataException("The NPC round plan is missing.");
        }
        finally { message.BitPosition = start; }
    }
}
