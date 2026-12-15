using System.Xml;
using Barotrauma;
using Barotrauma.Networking;
using BaroHub.GameIntegration;
using BaroHub.Networking;
using Microsoft.Xna.Framework;

namespace BaroHub.Client;

public sealed partial class ClientPlugin
{
    private sealed class IncomingHull(VoyageHullPart first)
    {
        public VoyageHullPart First { get; } = first;
        public byte[]?[] Parts { get; } = new byte[first.Count][];
        public int Received { get; set; }
    }

    private GameClient? voyageClient;
    private Level? voyageLevel;
    private ushort voyageRound;
    private readonly Dictionary<ushort, IncomingHull> voyageArchives = [];
    private readonly HashSet<ushort> loadedVoyageHulls = [];
    private readonly HashSet<ushort> retiredVoyageHulls = [];

    private bool HasVoyageRound(ushort round)
    {
        if (GameMain.Client is not { GameStarted: true } client || Endpoint(client) is not { } endpoint ||
            !workers.Contains(endpoint) || GameMain.GameSession?.Campaign is not MultiPlayerCampaign campaign ||
            campaign.RoundID != round || Level.Loaded is not { } level) { return false; }

        if (voyageClient != client || voyageLevel != level || voyageRound != round)
        {
            voyageClient = client;
            voyageLevel = level;
            voyageRound = round;
            voyageArchives.Clear();
            loadedVoyageHulls.Clear();
            retiredVoyageHulls.Clear();
        }
        return true;
    }

    private void OnRetireVoyageHull(RetireVoyageHull notice)
    {
        if (!HasVoyageRound(notice.Round) || notice.Replacement == notice.EntityId ||
            !float.IsFinite(notice.DockX) || !float.IsFinite(notice.DockY)) { return; }
        if (Entity.FindEntityByID(notice.EntityId) is Submarine hull)
        {
            var replacement = Entity.FindEntityByID(notice.Replacement) as Submarine;
            if (hull == Submarine.MainSub && replacement is null) { return; }
            NativeLiveHull.Retire(GameMain.GameSession, hull, replacement, new Vector2(notice.DockX, notice.DockY));
        }
        voyageArchives.Remove(notice.EntityId);
        loadedVoyageHulls.Remove(notice.EntityId);
        retiredVoyageHulls.Add(notice.EntityId);
        network.Send(HandoffOpcode.VoyageHullRetired, new VoyageHullRetired(notice.Round, notice.EntityId));
    }

    private void OnVoyageHullPart(VoyageHullPart part)
    {
        if (!HasVoyageRound(part.Round) || retiredVoyageHulls.Contains(part.EntityId)) { return; }
        if (loadedVoyageHulls.Contains(part.EntityId))
        {
            network.Send(HandoffOpcode.VoyageHullReady, new VoyageHullReady(part.Round, part.EntityId));
            return;
        }
        if (part.Count <= 0 || part.Count > NativeLiveHull.MaximumArchiveBytes / VoyageHullPart.PartSize ||
            part.Part < 0 || part.Part >= part.Count || part.Bytes.Length == 0 || part.Bytes.Length > VoyageHullPart.PartSize ||
            part.Part < part.Count - 1 && part.Bytes.Length != VoyageHullPart.PartSize) { return; }

        if (!voyageArchives.TryGetValue(part.EntityId, out var incoming))
        {
            incoming = new IncomingHull(part);
            voyageArchives.Add(part.EntityId, incoming);
        }
        var first = incoming.First;
        if (part.Count != first.Count || part.Offset != first.Offset || part.X != first.X || part.Y != first.Y ||
            part.Flipped != first.Flipped || incoming.Parts[part.Part] is not null) { return; }
        incoming.Parts[part.Part] = part.Bytes;
        if (++incoming.Received < part.Count) { return; }
        voyageArchives.Remove(part.EntityId);
        try
        {
            byte[] archive = incoming.Parts.SelectMany(bytes => bytes!).ToArray();
            using var info = NativeLiveHull.ReadArchive(archive);
            NativeLiveHull.Load(info, part.EntityId, part.Offset, new Vector2(part.X, part.Y), part.Flipped);
            loadedVoyageHulls.Add(part.EntityId);
            network.Send(HandoffOpcode.VoyageHullReady, new VoyageHullReady(part.Round, part.EntityId));
        }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException or XmlException)
        {
            Console.Error.WriteLine($"BaroHub could not load the incoming submarine: {error.Message}");
        }
    }
}
