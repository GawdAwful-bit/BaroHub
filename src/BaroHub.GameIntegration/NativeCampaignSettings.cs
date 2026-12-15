using Barotrauma;

namespace BaroHub.GameIntegration;

public static class NativeCampaignSettings
{
    public static void RestoreLegacyDefaults(CampaignMode campaign)
    {
        var settings = campaign.Settings;
        // The parameterless constructor is for network deserialization. Earlier BaroHub
        // fixtures saved its uninitialized fields as campaign settings.
        if (string.IsNullOrEmpty(settings.PresetName) && settings.StartItemSet == Identifier.Empty &&
            settings.CrewVitalityMultiplier == 0 && settings.NonCrewVitalityMultiplier == 0)
        {
            campaign.Settings = CampaignSettings.Empty;
        }
    }
}
