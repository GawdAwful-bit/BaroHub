using System.Xml.Linq;

namespace BaroHub.GameIntegration;

public static class ResearchProgressXml
{
    // The authority alone produces shift points. A worker may select a topic or unlock a technology in a station event.
    public static XElement Merge(XElement committed, XElement baseline, XElement proposed)
    {
        var result = new XElement(committed);
        var entries = Entries(result);
        var before = Entries(baseline);
        var after = Entries(proposed);
        foreach (var (id, entry) in before)
        {
            if (!after.ContainsKey(id) && entries.TryGetValue(id, out var current) && XNode.DeepEquals(current, entry))
            {
                current.Remove();
                entries.Remove(id);
            }
        }
        foreach (var (id, entry) in after)
        {
            if (before.TryGetValue(id, out var previous) && XNode.DeepEquals(previous, entry)) { continue; }
            if (!entries.TryGetValue(id, out var current))
            {
                var added = new XElement(entry);
                result.Add(added);
                entries.Add(id, added);
            }
            else if (!Finished(current) && (Finished(entry) || Progress(entry) > Progress(current)))
            {
                var replacement = new XElement(entry);
                current.ReplaceWith(replacement);
                entries[id] = replacement;
            }
        }
        string? selection = (string?)result.Attribute("activeresearch");
        string? proposedSelection = (string?)proposed.Attribute("activeresearch");
        if (proposedSelection != (string?)baseline.Attribute("activeresearch")) { selection = proposedSelection; }
        result.SetAttributeValue("activeresearch",
            selection is not null && entries.TryGetValue(selection, out var selected) && !Finished(selected) ? selection : null);
        return result;
    }

    private static Dictionary<string, XElement> Entries(XElement element) => element.Elements("Research")
        .ToDictionary(entry => (string)entry.Attribute("prefab")!, StringComparer.Ordinal);
    private static int Progress(XElement entry) => (int?)entry.Attribute("progress") ?? 0;
    private static bool Finished(XElement entry) => (bool?)entry.Attribute("isfinished") == true;
}
