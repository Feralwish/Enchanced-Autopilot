using Barotrauma;
using Barotrauma.Items.Components;

namespace EnhancedAutopilot.Prototype;

// Native equipment lifecycle only. FlightProfileState owns engagement/thrust rules;
// FlightProfiles owns vessel registration and acoustic planning.
internal sealed class FlightProfileEquipment : IDisposable
{
    private readonly Dictionary<Sonar,Sonar.Mode> originalSonars=new();

    internal void Update(IReadOnlySet<Submarine> vessels,FlightProfile profile)
    {
        if(profile!=FlightProfile.Silent){RestoreSonars();return;}
        foreach(var item in Item.ItemList)
        {
            if(item.Removed || item.Submarine==null || !vessels.Contains(item.Submarine))continue;
            var sonar=item.GetComponent<Sonar>();
            if(sonar==null)continue;
            originalSonars.TryAdd(sonar,sonar.CurrentMode);
            SetMode(sonar,Sonar.Mode.Passive);
        }
        foreach(var sonar in originalSonars.Keys.ToArray())
            if(sonar.Item.Removed || !vessels.Contains(sonar.Item.Submarine))
            {if(!sonar.Item.Removed)SetMode(sonar,originalSonars[sonar]);originalSonars.Remove(sonar);}
    }

    private static void SetMode(Sonar sonar,Sonar.Mode mode)
    {
        if(sonar.CurrentMode==mode)return;
        sonar.CurrentMode=mode;
#if SERVER
        sonar.Item.CreateServerEvent(sonar);
#endif
    }

    private void RestoreSonars()
    {
        foreach(var original in originalSonars)if(!original.Key.Item.Removed)SetMode(original.Key,original.Value);
        originalSonars.Clear();
    }

    public void Dispose()=>RestoreSonars();
}
