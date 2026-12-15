using System.Reflection;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Networking;
using BaroHub.Networking;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace BaroHub.Client;

public sealed partial class ClientPlugin
{
    private sealed record ShipyardEntry(string Id, SubmarineInfo Hull, int Berth, bool Active);

    private GUIMessageBox? shipyardNotice;
    private GameClient? shipyardClient;
    private Level? shipyardLevel;
    private object? shipyardScreen;
    private ShipyardEntry[] shipyardEntries = [];
    private List<ShipyardEntry>? pendingShipyard;
    private bool shipyardLoaded;
    private TimeSpan nextCatalogRequest;
    private MethodInfo refreshShipyard = null!;
    private MethodInfo updateShipyardPaging = null!;
    private MethodInfo selectShipyardHull = null!;
    private FieldInfo displayedHull = null!;
    private FieldInfo previewButton = null!;
    private int hullsPerPage;

    private void InstallShipyardPatches(Harmony patches)
    {
        var selection = AccessTools.TypeByName("Barotrauma.SubmarineSelection");
        refreshShipyard = AccessTools.Method(selection, "RefreshSubmarineDisplay");
        updateShipyardPaging = AccessTools.Method(selection, "UpdatePaging");
        selectShipyardHull = AccessTools.Method(selection, "SelectSubmarine", [typeof(SubmarineInfo), typeof(Rectangle)]);
        hullsPerPage = (int)AccessTools.Field(selection, "submarinesPerPage").GetRawConstantValue()!;
        var display = AccessTools.Field(selection, "submarineDisplays").FieldType.GetElementType();
        displayedHull = AccessTools.Field(display, "DisplayedSubmarine");
        previewButton = AccessTools.Field(display, "PreviewButton");

        patches.Patch(refreshShipyard, prefix: Hook(nameof(RefreshShipyardOnOpen)), postfix: Hook(nameof(HideUnavailablePreviews)));
        patches.Patch(AccessTools.Method(selection, "UpdateSubmarines"), prefix: Hook(nameof(FillOwnedShipyard)));
        patches.Patch(AccessTools.Method(selection, "ShowTransferPrompt"), prefix: Hook(nameof(RequestShipyardSwitch)));
        patches.Patch(AccessTools.Method(selection, "UpdateItemTransferInfoFrame"), postfix: Hook(nameof(ConfigureShipyardSwitch)));
        patches.Patch(AccessTools.Method(typeof(GameSession), nameof(GameSession.IsSubmarineOwned)), prefix: Hook(nameof(RecognizeShipyardEntry)));
        return;

        static HarmonyMethod Hook(string name) => new(typeof(ClientPlugin), name);
    }

    private bool HasShipyardContext(GameClient? client) => UsesCrewDeparture(client) &&
        ReferenceEquals(client, shipyardClient) && ReferenceEquals(Level.Loaded, shipyardLevel);

    private void RequestShipyardCatalog()
    {
        if (clock.Elapsed < nextCatalogRequest || GameMain.GameSession?.Map is not { } map) { return; }
        nextCatalogRequest = clock.Elapsed + TimeSpan.FromSeconds(1);
        network.Send(HandoffOpcode.OpenShipyard, new ShipyardOpen(map.CurrentLocationIndex));
    }

    private static void RefreshShipyardOnOpen(ref bool setTransferOptionToTrue, bool ___transferService)
    {
        if (setTransferOptionToTrue && ___transferService && active is { } plugin && plugin.UsesCrewDeparture(GameMain.Client))
        {
            setTransferOptionToTrue = false;
            if (plugin.HasShipyardContext(GameMain.Client)) { plugin.RequestShipyardCatalog(); }
        }
    }

    private static bool FillOwnedShipyard(object __instance, bool ___transferService, List<SubmarineInfo> ___subsToShow,
        ref int ___currentPage, ref int ___pageCount, ref bool ___ContentRefreshRequired,
        SubmarineInfo? ___selectedSubmarine, GUIListBox? ___specsFrame)
    {
        if (!___transferService || active is not { } plugin || !plugin.UsesCrewDeparture(GameMain.Client)) { return true; }
        if (!plugin.HasShipyardContext(GameMain.Client))
        {
            plugin.shipyardClient = GameMain.Client;
            plugin.shipyardLevel = Level.Loaded;
            plugin.shipyardEntries = [];
            plugin.pendingShipyard = null;
            plugin.shipyardLoaded = false;
            plugin.nextCatalogRequest = TimeSpan.Zero;
        }
        plugin.shipyardScreen = __instance;
        if (!plugin.shipyardLoaded) { plugin.RequestShipyardCatalog(); }
        ___subsToShow.Clear();
        ___subsToShow.AddRange(plugin.shipyardEntries.Select(entry => entry.Hull));
        ___pageCount = Math.Max(1, (___subsToShow.Count + plugin.hullsPerPage - 1) / plugin.hullsPerPage);
        ___currentPage = Math.Clamp(___currentPage, 1, ___pageCount);
        ___ContentRefreshRequired = false;
        plugin.updateShipyardPaging.Invoke(__instance, null);
        if (___selectedSubmarine is not null && !___subsToShow.Contains(___selectedSubmarine) && ___specsFrame is not null)
        {
            plugin.selectShipyardHull.Invoke(__instance, [null, Rectangle.Empty]);
        }
        return false;
    }

    private void OnShipyardCatalog(ShipyardCatalog catalog)
    {
        if (!HasShipyardContext(GameMain.Client) || shipyardScreen is null || GameMain.GameSession?.Map is not { } map ||
            map.CurrentLocationIndex != catalog.Station || catalog.VesselIds.Length != catalog.Names.Length ||
            catalog.VesselIds.Length != catalog.Berths.Length) { return; }
        if (catalog.First) { pendingShipyard = []; }
        if (pendingShipyard is not { } next) { return; }
        var previous = shipyardEntries.ToDictionary(entry => entry.Id, StringComparer.Ordinal);
        for (int i = 0; i < catalog.VesselIds.Length; i++)
        {
            string id = catalog.VesselIds[i];
            int berth = catalog.Berths[i];
            if (id == catalog.DockedVesselId && Submarine.MainSub?.Info is { } activeHull)
            {
                activeHull.DisplayName = catalog.Names[i];
                next.Add(new ShipyardEntry(id, activeHull, catalog.Station, Active: true));
                continue;
            }
            string name = catalog.Names[i];
            string description = berth >= 0 && berth < map.Locations.Count
                ? $"Berthed at {map.Locations[berth].DisplayName}."
                : "This submarine is away from the station.";
            if (previous.TryGetValue(id, out var entry) && !entry.Active && entry.Berth == berth &&
                entry.Hull.DisplayName.Value == name && entry.Hull.Description.Value == description)
            {
                next.Add(entry);
                continue;
            }
            string localName = $"BaroHub-{Guid.NewGuid():N}";
            var info = new SubmarineInfo($"{localName}.sub", element: new XElement("Submarine",
                new XAttribute("name", localName), new XAttribute("description", description))) { DisplayName = name };
            next.Add(new ShipyardEntry(id, info, berth, Active: false));
        }
        if (!catalog.Last) { return; }
        shipyardEntries = next.ToArray();
        pendingShipyard = null;
        shipyardLoaded = true;
        refreshShipyard.Invoke(shipyardScreen, [true, false]);
    }

    private static ShipyardEntry? ListedHull(SubmarineInfo? hull) =>
        active is { } plugin && plugin.HasShipyardContext(GameMain.Client)
            ? Array.Find(plugin.shipyardEntries, entry => ReferenceEquals(entry.Hull, hull)) : null;

    private static bool RecognizeShipyardEntry(SubmarineInfo query, ref bool __result)
    {
        if (ListedHull(query) is not { Active: false }) { return true; }
        __result = true;
        return false;
    }

    private static void HideUnavailablePreviews(bool ___transferService, Array ___submarineDisplays)
    {
        if (!___transferService || active is not { } plugin || !plugin.HasShipyardContext(GameMain.Client)) { return; }
        foreach (var display in ___submarineDisplays)
        {
            if (ListedHull(plugin.displayedHull.GetValue(display) as SubmarineInfo) is { Active: false } &&
                plugin.previewButton.GetValue(display) is GUIButton button)
            {
                button.Visible = false;
            }
        }
    }

    private static void ConfigureShipyardSwitch(bool ___transferService, SubmarineInfo? ___selectedSubmarine,
        GUITickBox ___transferItemsTickBox, GUITextBlock ___itemTransferInfoBlock, GUIButton ___confirmButton)
    {
        if (!___transferService || active?.HasShipyardContext(GameMain.Client) != true) { return; }
        ___transferItemsTickBox.Selected = false;
        ___transferItemsTickBox.Visible = false;
        if (ListedHull(___selectedSubmarine) is not { Active: false } entry)
        {
            ___confirmButton.Enabled = false;
            return;
        }
        ___confirmButton.Enabled = entry.Berth == GameMain.GameSession?.Map?.CurrentLocationIndex;
        ___itemTransferInfoBlock.Text = ___confirmButton.Enabled ? "Each submarine keeps its cargo." : entry.Hull.Description;
        ___itemTransferInfoBlock.Visible = true;
    }

    private static bool RequestShipyardSwitch(bool ___transferService, SubmarineInfo? ___selectedSubmarine)
    {
        if (!___transferService || active is not { } plugin || !plugin.UsesCrewDeparture(GameMain.Client)) { return true; }
        if (ListedHull(___selectedSubmarine) is { Active: false } entry &&
            GameMain.GameSession?.Map?.CurrentLocationIndex == entry.Berth)
        {
            plugin.network.Send(HandoffOpcode.RequestSubSwap, new SubSwapRequest(entry.Berth, entry.Id));
        }
        return false;
    }

    private void OnSubSwapApproval(SubSwapApproval request)
    {
        if (GameMain.Client is not { } client || !UsesCrewDeparture(client) || !Guid.TryParseExact(request.Operation, "D", out _)) { return; }
        shipyardNotice?.Close();
        var box = new GUIMessageBox("Submarine swap request",
            $"{request.Requester} wants to dock {request.IncomingName}. Once the docked submarine is clear, the station round will reload. Each submarine keeps its cargo.",
            ["Approve", "Deny"]);
        shipyardNotice = box;
        box.Buttons[0].OnClicked = (_, _) => Decide(true);
        box.Buttons[1].OnClicked = (_, _) => Decide(false);

        bool Decide(bool approve)
        {
            box.Close();
            if (GameMain.Client == client && UsesCrewDeparture(client))
            {
                network.Send(HandoffOpcode.DecideSubSwap, new SubSwapDecision(request.Operation, approve));
            }
            return true;
        }
    }
}
