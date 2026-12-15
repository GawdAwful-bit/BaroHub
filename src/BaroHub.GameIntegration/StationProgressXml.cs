using System.Globalization;
using System.Xml.Linq;

namespace BaroHub.GameIntegration;

public static class StationProgressXml
{
    public const string OutpostData = "PersistentOutpostData";
    public const string ModuleMoves = "BaroHubModuleMoves";
    private static readonly string[] LocationFields =
    [
        "type", "name", "rawName", "nameIdentifier", "nameFormatIndex", "Faction", "SecondaryFaction",
        "originaltype", "OriginalFaction", "PreviousFaction", "takenitems", "InitialPopulation", "BasePopulation",
        "TimeSinceLastTypeChange", "LastTypeChangeMessage", "WorldStepsSinceVisited", "TimesVisited"
    ];

    public static XElement Project(XElement location)
    {
        var result = new XElement("location", new XAttribute("i", (int)location.Attribute("i")!));
        foreach (string field in LocationFields) { result.SetAttributeValue(field, (string?)location.Attribute(field)); }
        result.Add(location.Attributes().Where(attribute => attribute.Name.LocalName.StartsWith("proximitytimer", StringComparison.Ordinal)));
        foreach (var element in location.Elements().Where(element => element.Name == OutpostData || element.Name == ModuleMoves ||
            element.Name.LocalName is "pendinglocationtypechange" or "locationtypechangecooldown" ||
            element.Name.LocalName.Equals("killedcharacter", StringComparison.OrdinalIgnoreCase)))
        {
            result.Add(new XElement(element));
        }
        // The engine randomizes the submarine check value on every serialization.
        result.Element(OutpostData)?.Element("Outpost")?.Attribute("checkval")?.Remove();
        return result;
    }

    public static XElement Location(XElement map, int city) =>
        map.Elements("location").SingleOrDefault(location => (int?)location.Attribute("i") == city)
        ?? throw new InvalidDataException("The station does not exist in the saved map.");

    public static bool IsOwned(XElement location) => location.Element(OutpostData)?.Attributes().Any(attribute =>
        attribute.Name.LocalName.Equals("IsPlayerOwned", StringComparison.OrdinalIgnoreCase) &&
        bool.TryParse(attribute.Value, out bool value) && value) == true;

    public static void KeepActiveStation(XElement published, XElement live)
    {
        foreach (string field in LocationFields) { published.SetAttributeValue(field, (string?)live.Attribute(field)); }
        published.Element(OutpostData)?.Remove();
        foreach (var element in published.Elements().Where(element => element.Name.LocalName is "pendinglocationtypechange" or
            "locationtypechangecooldown" || element.Name.LocalName.Equals("killedcharacter", StringComparison.OrdinalIgnoreCase)).ToArray())
        {
            element.Remove();
        }
        published.Add(live.Elements().Where(element => element.Name != OutpostData && element.Name != ModuleMoves));
    }

    public static void Merge(XElement target, XElement baseline, XElement proposed, bool owned)
    {
        var current = Project(target);
        if (proposed.Element(OutpostData) is null || IsOwned(proposed) != owned)
        {
            throw new InvalidDataException("The station's DLC ownership disagrees with the authoritative owner.");
        }
        var merged = MergeNode(current, baseline, proposed) ?? throw new InvalidDataException("The merged outpost is missing.");
        if (IsOwned(merged) != owned) { throw new InvalidDataException("The station ownership changed during the save."); }
        CopyLocationFields(target, merged);
        foreach (var element in current.Elements().Select(element => element.Name).Distinct()) { target.Elements(element).Remove(); }
        target.Add(merged.Elements().Where(element => element.Name != ModuleMoves));
    }

    public static void CopyLocationFields(XElement target, XElement source)
    {
        foreach (string field in LocationFields) { target.SetAttributeValue(field, (string?)source.Attribute(field)); }
        target.Attributes().Where(attribute => attribute.Name.LocalName.StartsWith("proximitytimer", StringComparison.Ordinal)).Remove();
        target.Add(source.Attributes().Where(attribute => attribute.Name.LocalName.StartsWith("proximitytimer", StringComparison.Ordinal)));
    }

    private static XElement? MergeNode(XElement? current, XElement? baseline, XElement? proposed)
    {
        if (XNode.DeepEquals(proposed, baseline)) { return current; }
        if (XNode.DeepEquals(current, baseline)) { return proposed; }
        if (XNode.DeepEquals(current, proposed)) { return current; }
        // Keep master-side progress on a deleted record only when the worker left it untouched.
        // Local deletion of an identified module, resident, or item takes precedence over its aged record.
        if (baseline is not null && proposed is null) { return null; }
        if (current is null || baseline is null || proposed is null ||
            !HasOnlyElements(current) || !HasOnlyElements(baseline) || !HasOnlyElements(proposed))
        {
            throw new InvalidDataException($"Concurrent station changes conflict at {(proposed ?? current ?? baseline)?.Name}.");
        }

        var result = new XElement(current.Name);
        foreach (var name in baseline.Attributes().Concat(current.Attributes()).Concat(proposed.Attributes()).Select(a => a.Name).Distinct())
        {
            string? oldValue = (string?)baseline.Attribute(name);
            string? liveValue = (string?)proposed.Attribute(name);
            string? masterValue = (string?)current.Attribute(name);
            string? resultValue = liveValue == oldValue ? masterValue : masterValue == oldValue || liveValue == masterValue
                ? liveValue : MergeAttribute(current, name.LocalName, oldValue, masterValue, liveValue);
            if (current.Name == "location" && (name.LocalName is "BasePopulation" or "InitialPopulation") &&
                (string?)current.Attribute("type") == (string?)baseline.Attribute("type") &&
                (string?)proposed.Attribute("type") != (string?)baseline.Attribute("type"))
            {
                resultValue = liveValue;
            }
            result.SetAttributeValue(name, resultValue);
        }

        var oldGroups = baseline.Elements().ToLookup(Key);
        var liveGroups = proposed.Elements().ToLookup(Key);
        var masterGroups = current.Elements().ToLookup(Key);
        foreach (var key in masterGroups.Select(group => group.Key).Concat(liveGroups.Select(group => group.Key)).Distinct())
        {
            var prior = oldGroups[key].ToArray();
            var live = liveGroups[key].ToArray();
            var master = masterGroups[key].ToArray();
            if (Equal(live, prior)) { result.Add(master); }
            else if (current.Name == "ItemResource" && key.Name == "AccumulatedItem" && key.Key is not null &&
                prior.Length <= 1 && live.Length <= 1 && master.Length <= 1 &&
                (prior.Length == 0 || live.Length == 0 || master.Length == 0))
            {
                // The native resource ledger can omit an empty stack or serialize it as zero.
                // Apply the worker's change to the current balance, including when either side removed the row.
                result.Add(MergeSparseItemBalance(master.SingleOrDefault(), prior.SingleOrDefault(), live.SingleOrDefault()));
            }
            else if (current.Name == "VariableResource" && key.Name == "TemporaryEffect" && Equal(live.Take(prior.Length), prior))
            {
                // Live station effects are appended. Only the master ticks and expires the
                // existing list while the round is running, including identical effects.
                result.Add(master.Concat(live.Skip(prior.Length)));
            }
            else if (Equal(master, prior) || Equal(master, live)) { result.Add(live); }
            else if (prior.Length <= 1 && live.Length <= 1 && master.Length <= 1)
            {
                result.Add(MergeNode(master.SingleOrDefault(), prior.SingleOrDefault(), live.SingleOrDefault()));
            }
            else if (current.Name == "Step" && Equal(live.Take(prior.Length), prior) && Equal(master.Take(prior.Length), prior))
            {
                result.Add(master.Concat(live.Skip(prior.Length)));
            }
            else { throw new InvalidDataException($"Concurrent station changes conflict in {current.Name}/{key.Name}."); }
        }
        return result;
    }

    private static XElement? MergeSparseItemBalance(XElement? current, XElement? baseline, XElement? proposed)
    {
        if (!TryNumber((string?)baseline?.Attribute("amount"), out double oldAmount) ||
            !TryNumber((string?)current?.Attribute("amount"), out double masterAmount) ||
            !TryNumber((string?)proposed?.Attribute("amount"), out double liveAmount))
        {
            throw new InvalidDataException("An accumulated station item has an invalid amount.");
        }
        var amount = masterAmount + (liveAmount - oldAmount);
        if (amount <= 0) { return null; }
        var result = new XElement((current ?? proposed)!);
        result.SetAttributeValue("amount", amount.ToString("R", CultureInfo.InvariantCulture));
        return result;
    }

    private static (XName Name, string? Key) Key(XElement element)
    {
        foreach (string name in new[] { "ID", "id", "UniqueId", "Index", "GapId", "step", "identifier" })
        {
            if ((string?)element.Attribute(name) is { } value) { return (element.Name, value); }
        }
        return (element.Name, null);
    }

    private static bool HasOnlyElements(XElement element) => element.Nodes().All(node => node is XElement);
    private static bool Equal(IEnumerable<XElement> a, IEnumerable<XElement> b) => a.SequenceEqual(b, XNode.EqualityComparer);

    private static string? MergeAttribute(XElement element, string name, string? baseline, string? current, string? proposed)
    {
        if (name.Equals("amount", StringComparison.OrdinalIgnoreCase) &&
            (element.Parent?.Name == "ResourceManager" || element.Name == "AccumulatedItem") &&
            TryNumber(baseline, out double oldAmount) && TryNumber(current, out double masterAmount) && TryNumber(proposed, out double liveAmount))
        {
            return (masterAmount + (liveAmount - oldAmount)).ToString("R", CultureInfo.InvariantCulture);
        }
        if (name is "TimeStepsRemainingToBuild" or "WorldStepOnLastVisit" or "WorldStepsSinceKilled" or
            "WorldStepsSinceVisited" or "TimeSinceLastTypeChange" or "BasePopulation" or "InitialPopulation") { return current; }
        throw new InvalidDataException($"Concurrent station changes conflict at {element.Name}/@{name}.");
    }

    private static bool TryNumber(string? value, out double amount) =>
        double.TryParse(value ?? "0", NumberStyles.Float, CultureInfo.InvariantCulture, out amount) && double.IsFinite(amount);
}
