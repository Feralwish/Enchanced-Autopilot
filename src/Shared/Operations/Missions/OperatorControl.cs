using Barotrauma;
using Barotrauma.Items.Components;

namespace EnhancedAutopilot.Prototype;

internal static class OperatorControl
{
    private static uint revision;
    internal static bool IsSupported(OptionKey key, int value) => OperatorOptions.IsSupported(key, value);
    internal static OptionRequestStatus RequestStatus(Steering terminal)
    {
#if CLIENT
        if (GameMain.Client != null) return OperatorNetwork.Status(terminal);
#endif
        return OptionRequestStatus.Accepted;
    }
    internal static OperatorView? Read(Steering terminal)
    {
#if CLIENT
        if (GameMain.Client != null) return OperatorNetwork.Read(terminal);
#endif
        return GetAuthorityView();
    }

    internal static bool Request(Steering terminal, OptionKey key, int value)
    {
        if (!AutopilotScope.Allows(terminal) || !OperatorOptions.IsSupported(key, value)) return false;
#if CLIENT
        if (GameMain.Client != null) return OperatorNetwork.Request(terminal, key, value);
#endif
        // A local edit carries one explicit field. First reload the base so
        // this click can use the recovered revision. Remote revisions stay strict.
        if (!CampaignSettings.PrepareChange()) return false;
        return ApplyChange(revision, key, value, out _);
    }

    // Network callers must validate the operator/terminal before entering this method.
    // No acknowledgement is issued before a successful atomic configuration write.
    internal static bool ChangeAuthoritative(uint expectedRevision, OptionKey key, int value) =>
        ChangeAuthoritative(expectedRevision,key,value,out _);

    internal static bool ChangeAuthoritative(uint expectedRevision, OptionKey key, int value,out string refusal)
    {
#if CLIENT
        if (GameMain.Client != null) {refusal="not-authority";return false;}
#endif
        if(!CampaignSettings.PrepareChange()){refusal="settings-read";return false;}
        return ApplyChange(expectedRevision,key,value,out refusal);
    }

    private static bool ApplyChange(uint expectedRevision, OptionKey key, int value,out string refusal)
    {
        if(expectedRevision!=revision){refusal="stale-revision";return false;}
        // Silent running retains both ice preferences without accepting live edits.
        if ((key is OptionKey.IceProtocol or OptionKey.MissionIce) && Mod.Settings.Options.Profile == FlightProfile.Silent)
        {refusal="silent-profile";return false;}
        if (key == OptionKey.Failure || !Mod.Settings.Options.TryChange(key, value, out var changed))
        {refusal="invalid-option";return false;}
        refusal="";
        if (changed == Mod.Settings.Options) return true;
        if (!Mod.SetOperatorOptions(changed)){refusal="settings-write";return false;}
        revision = unchecked(revision + 1);
        return true;
    }

    internal static OperatorView GetAuthorityView()
    {
        CampaignSettings.Refresh();
        return new(Mod.Settings.Options,revision);
    }
    internal static void CampaignChanged()=>revision=unchecked(revision+1);
    internal static void SettingsRestored()
    {
        CampaignSettings.DefaultsRestored();
        CampaignChanged();
    }
    internal static void ResetAuthority() => revision = 0;
    internal static void ResetNetworkCaches() => OperatorNetwork.ResetCaches();
}
