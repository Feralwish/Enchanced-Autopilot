using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using HarmonyLib;
namespace EnhancedAutopilot.Prototype;

// Player-vessel output; restore existing saved endpoints before native wire loading.
internal static class QuietOutput
{
    internal const string Name="ТИХИЙ_ХОД_ИЗ";
    internal static void Install(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(ConnectionPanel), nameof(ConnectionPanel.Load),
            new[]{typeof(ContentXElement),typeof(bool),typeof(IdRemap),typeof(bool)})
            ?? throw new MissingMethodException("ConnectionPanel.Load"),
            prefix:new HarmonyMethod(typeof(QuietOutput),nameof(BeforeLoad)));
    }
    private static XElement Output()=>new("output",new XAttribute("name",Name));
    private static void BeforeLoad(ConnectionPanel __instance,ContentXElement element)
    {
        // Preserve previously saved wires even before the main vessel/linked vessels are assigned.
        // Ordinary foreign terminals receive no new endpoint. New endpoints are added only by Ensure.
        if(!Mod.Active || (__instance.Item.GetComponent<Steering>()==null && !TacticalBridge.HasController(__instance.Item)) ||
            __instance.Connections.Any(c=>c.Name==Name) || __instance.Connections.Count>=255)return;
        var saved=element.Elements().Where(e=>e.Name.LocalName is "input" or "output").ToArray();
        int index=Array.FindIndex(saved,e=>e.Name.LocalName=="output" && (string?)e.Element.Attribute("name")==Name);
        if(index!=__instance.Connections.Count)return;
        for(int i=0;i<index;i++)
            if((string?)saved[i].Element.Attribute("name")!=__instance.Connections[i].Name ||
                (saved[i].Name.LocalName=="output")!=__instance.Connections[i].IsOutput)return;
        Append(__instance);
    }
    private static Connection Append(ConnectionPanel panel)
    {
        var pin=new Connection(new ContentXElement(panel.Item.Prefab.ContentPackage,Output()),
            panel.Connections.Count,panel,IdRemap.DiscardId,false);
        panel.Connections.Add(pin);
        return pin;
    }
    internal static void Ensure(Steering steering)
    {
        if(!AutopilotScope.Allows(steering))return;
        var panel=steering.Item.GetComponent<ConnectionPanel>();
        if(panel==null)return;
        var pin=panel.Connections.FirstOrDefault(c=>c.Name==Name);
        if(pin==null)
        {
            if(panel.Connections.Count>=255)return;
            pin=Append(panel);
        }
#if CLIENT
        string caption=TerminalText.Get("QuietOutput");
        if(pin.DisplayName.Value!=caption)pin.DisplayNameOverride=caption;
#endif
    }
    internal static void Update(Steering steering)
    {
        if(!AutopilotScope.Allows(steering))return;
        try
        {
            Ensure(steering);
            if(!PrototypeRuntime.IsAuthority)return;
            Send(steering,PrototypeRuntime.QuietSignal(steering));
        }
        catch(Exception error){PrototypeDiagnostics.Error("quiet-output",error);}
    }
    private static void Send(Steering steering,bool value)
    {
        if(!AutopilotScope.Allows(steering))return;
        var pin=steering.Item.Connections?.FirstOrDefault(c=>c.Name==Name&&c.IsOutput);
        if(pin==null)return;
        // Item caches connections by name during construction. A pin appended later
        // is present in the panel, but absent from that cache. Use its native endpoint.
        steering.Item.SendSignal(new Signal(value?"1":"0",0,steering.user),pin);
    }
    internal static void Reset()
    {
        if(!PrototypeRuntime.IsAuthority)return;
        foreach(var item in Item.ItemList.ToArray())
            if(TacticalBridge.Resolve(item) is {} steering)
                try{Send(steering,false);}catch(Exception error){PrototypeDiagnostics.Error("quiet-output-reset",error);}
        // Keep the connection and its wires intact on hot unload; native save owns them.
    }
}
