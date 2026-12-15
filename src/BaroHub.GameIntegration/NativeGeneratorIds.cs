using System.Globalization;
using System.Reflection;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Plugins;
using HarmonyLib;

namespace BaroHub.GameIntegration;

// All local processes use the same durable high-water mark. A reserved ID stays spent across restarts.
public sealed class NativeGeneratorIds
{
    private const int ReservationSize = 1024;
    private static NativeGeneratorIds? allocator;
    private static PropertyInfo uniqueId = null!;
    private static Assembly dlc = null!;
    private const string CounterField = "LastAssignedUniqueId";
    private readonly string path;
    private int next;
    private int end;

    public NativeGeneratorIds(string worldDirectory) =>
        path = Path.Combine(Directory.CreateDirectory(worldDirectory).FullName, "generator-ids.txt");

    public static NativeGeneratorIds Install(string worldDirectory, Harmony harmony)
    {
        var component = NativeStationCapture.RequireDlcType("ResourceGeneratorBaseComponent");
        dlc = component.Assembly;
        uniqueId = AccessTools.Property(component, "UniqueId");
        harmony.Patch(AccessTools.DeclaredMethod(component, "AssignUniqueId"),
            prefix: new HarmonyMethod(typeof(NativeGeneratorIds), nameof(AssignId)));
        return allocator = new NativeGeneratorIds(worldDirectory);
    }

    private static bool AssignId(object __instance)
    {
        var ids = allocator ?? throw new InvalidOperationException("The hub generator allocator was not installed.");
        if (GameMain.GameSession?.Campaign is not { } campaign) { return true; }
        var fields = ExtraFieldExtensions.GetExtraFields(campaign, dlc);
        int id = ids.Allocate(fields.Get<int>(CounterField));
        fields.Set(CounterField, id);
        uniqueId.SetValue(__instance, id);
        return false;
    }

    public int Allocate(int nativeFloor)
    {
        if (next == end || nativeFloor > next)
        {
            next = 0;
            end = 0;
            UpdateHighWater(nativeFloor, reserve: true);
        }
        return ++next;
    }

    public void PublishCheckpointFloor(XElement campaign)
    {
        int floor = (int?)campaign.Attribute(CounterField) ?? 0;
        foreach (var entry in campaign.Descendants())
        {
            floor = Math.Max(floor, (int?)entry.Attribute("GeneratorId") ?? 0);
            if (entry.Name.LocalName.Equals("ResourceGenerator", StringComparison.OrdinalIgnoreCase))
            {
                var id = entry.Attributes().FirstOrDefault(attribute =>
                    attribute.Name.LocalName.Equals("UniqueId", StringComparison.OrdinalIgnoreCase));
                floor = Math.Max(floor, (int?)id ?? 0);
            }
        }
        UpdateHighWater(floor, reserve: false);
    }

    private void UpdateHighWater(int floor, bool reserve)
    {
        using var lease = Acquire();
        int previous = File.Exists(path) ? int.Parse(File.ReadAllText(path), CultureInfo.InvariantCulture) : 0;
        int high = Math.Max(floor, previous);
        int limit = reserve ? (int)Math.Min((long)high + ReservationSize, int.MaxValue) : high;
        if (reserve && limit == high) { throw new InvalidOperationException("No Home & Harbor generator IDs remain."); }
        if (limit != previous)
        {
            var temporary = path + ".tmp";
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(System.Text.Encoding.ASCII.GetBytes(limit.ToString(CultureInfo.InvariantCulture)));
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        if (reserve) { (next, end) = (high, limit); }
    }

    private FileStream Acquire()
    {
        long until = Environment.TickCount64 + 2_000;
        while (true)
        {
            try { return new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException error) when ((error.HResult & 0xffff) is 11 or 32 or 33 && Environment.TickCount64 < until)
            {
                Thread.Sleep(5);
            }
        }
    }
}
