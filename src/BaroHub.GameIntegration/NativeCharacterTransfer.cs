using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Networking;
using Microsoft.Xna.Framework;

namespace BaroHub.GameIntegration;

public static class NativeCharacterTransfer
{
    public static string Capture(Client client)
    {
        if (client.Character is not { IsDead: false } || !client.AccountId.TryUnwrap(out var id) ||
            id is UnauthenticatedAccountId)
        {
            throw new InvalidOperationException("The transfer requires an authenticated, live player character.");
        }
        return new CharacterCampaignData(client).Save().ToString(SaveOptions.DisableFormatting);
    }

    public static string CaptureDeath(CharacterInfo info, string account)
    {
        info.PermanentlyDead = true;
        var xml = new XElement("CharacterCampaignData", new XAttribute("accountid", account), new XAttribute("name", info.Name));
        info.Save(xml);
        return xml.ToString(SaveOptions.DisableFormatting);
    }

    public static CharacterCampaignData ReadDeath(string checkpoint, string account)
    {
        var data = ReadCheckpoint(checkpoint, account);
        if (!data.CharacterInfo.PermanentlyDead || data.HasItemData)
        {
            throw new InvalidDataException("The permadeath record does not match this account.");
        }
        return data;
    }

    public static Character Restore(string checkpoint, string playerId, Vector2 position)
    {
        var data = ReadCheckpoint(checkpoint, playerId);
        if (data.CharacterInfo.PermanentlyDead) { throw new InvalidDataException("A permanently dead character cannot be restored."); }
        var character = Character.Create(data.CharacterInfo, position, Guid.NewGuid().ToString("N"),
            isRemotePlayer: true, hasAi: false, spawnInitialItems: false)
            ?? throw new InvalidOperationException("Could not create the campaign character.");
        try
        {
            character.TeamID = CharacterTeamType.Team1;
            data.SpawnInventoryItems(character, character.Inventory);
            data.ApplyHealthData(character);
            data.ApplyOrderData(character);
            data.ApplyWalletData(character);
            return character;
        }
        catch
        {
            Retire(character);
            throw;
        }
    }

    public static CharacterCampaignData ReadCheckpoint(string checkpoint, string account)
    {
        var data = new CharacterCampaignData(XElement.Parse(checkpoint));
        if (!data.AccountId.TryUnwrap(out var id) || id is UnauthenticatedAccountId ||
            id.StringRepresentation != account || data.CharacterInfo is null)
        {
            throw new InvalidDataException("Campaign character checkpoint belongs to another account.");
        }
        return data;
    }

    public static void Retire(Character character)
    {
        // Remove the copy and each carried item together. Character.Remove alone can leave
        // dropped cargo on the source level.
        var spawner = Entity.Spawner ?? throw new InvalidOperationException("The level has no entity spawner.");
        var items = character.Inventory?.AllItems.ToArray() ?? [];
        foreach (var item in items) { spawner.AddItemToRemoveQueue(item); }
        spawner.AddEntityToRemoveQueue(character);
    }
}
