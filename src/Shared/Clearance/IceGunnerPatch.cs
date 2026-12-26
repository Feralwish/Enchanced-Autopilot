using System.Reflection.Emit;
using System.Reflection;
using Barotrauma;
using Barotrauma.Items.Components;
using HarmonyLib;
using Microsoft.Xna.Framework;
namespace EnhancedAutopilot.Prototype;

internal static class IceGunnerPatch
{
    internal static void Install(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(Turret),nameof(Turret.CrewAIOperate),
            new[]{typeof(float),typeof(Character),typeof(AIObjectiveOperateItem)})
            ?? throw new MissingMethodException("Turret.CrewAIOperate"),
            prefix:new HarmonyMethod(typeof(IceGunnerPatch),nameof(Attend)),
            transpiler:new HarmonyMethod(typeof(IceGunnerPatch),nameof(Transpile)));
        // Observe actual projectile launches. TryLaunch can return before
        // producing anything, and SetInput alone proves only crew intent.
        harmony.Patch(AccessTools.Method(typeof(Turret),"Launch",
            new[]{typeof(Item),typeof(Character),typeof(float?),typeof(float)})
            ?? throw new MissingMethodException("Turret.Launch"),
            postfix:new HarmonyMethod(typeof(IceGunnerPatch),nameof(Launched)));
    }
    private static void Attend(Turret __instance,Character __1)
    {
        try{IceClearanceController.ObserveGunner(__instance,__1,false);}
        catch(Exception error){PrototypeDiagnostics.Error("ice-crew",error);}
    }
    private static void Launched(Turret __instance,Item? __0,Character? __1)
    {
        if(__0==null && !__instance.LaunchWithoutProjectile)return;
        try{IceClearanceController.ObserveGunner(__instance,__1,true);}
        catch(Exception error){PrototypeDiagnostics.Error("ice-launch",error);}
    }
    private static void Offer(Turret turret,Character character,ref Vector2? target)
    {
        try{PrototypeRuntime.OfferIceTarget(turret,character,ref target);}
        catch(Exception error){PrototypeDiagnostics.Error("ice-target",error);}
    }
    private static void CrewTrigger(Character character,InputType input,bool hit,bool held,Turret turret,Vector2? target)
    {
        try
        {
            if(input==InputType.Shoot&&!IceClearanceController.IceTriggerClear(turret,target,character))
            {
                character.SetInput(input,false,false);
                return;
            }
        }
        catch(Exception error){PrototypeDiagnostics.Error("ice-trigger",error);return;}
        character.SetInput(input,hit,held);
    }
    private static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> instructions)
    {
        var code=instructions.ToList();
        var hasValue=AccessTools.PropertyGetter(typeof(Vector2?),nameof(Nullable<Vector2>.HasValue));
        // Unique final "if (!targetPos.HasValue) return false", after all native target selection.
        var matches=Enumerable.Range(2,Math.Max(0,code.Count-6)).Where(i=>
            code[i].Calls(hasValue) && code[i-1].opcode==OpCodes.Ldflda &&
            code[i-1].operand is FieldInfo {Name:"targetPos"} field && field.FieldType==typeof(Vector2?) &&
            code[i-2].opcode==OpCodes.Ldloc_0 &&
            (code[i+1].opcode==OpCodes.Brtrue || code[i+1].opcode==OpCodes.Brtrue_S) &&
            code[i+2].opcode==OpCodes.Ldc_I4_0 && code[i+3].opcode==OpCodes.Ret).ToArray();
        if(matches.Length!=1)throw new InvalidOperationException("Unsupported native gunner target-selection IL; no turret replacement applied.");
        int at=matches[0]-2;
        var targetField=(FieldInfo)code[at+1].operand;
        var setInput=AccessTools.Method(typeof(Character),nameof(Character.SetInput),new[]{typeof(InputType),typeof(bool),typeof(bool)});
        var triggerSites=Enumerable.Range(at+4,code.Count-at-4).Where(i=>code[i].Calls(setInput)).ToArray();
        if(triggerSites.Length!=1)throw new InvalidOperationException("Unsupported native gunner trigger input.");
        int trigger=triggerSites[0];
        if(code[trigger].labels.Count!=0||code[trigger].blocks.Count!=0)
            throw new InvalidOperationException("Unexpected branch at native gunner trigger.");
        code[trigger]=new CodeInstruction(OpCodes.Call,AccessTools.Method(typeof(IceGunnerPatch),nameof(CrewTrigger)));
        code.InsertRange(trigger,new[]{new CodeInstruction(OpCodes.Ldarg_0),new CodeInstruction(OpCodes.Ldloc_0),
            new CodeInstruction(OpCodes.Ldfld,targetField)});
        if(code[at].blocks.Count>0 || code[at+1].blocks.Count>0 || code[at+1].labels.Count>0)
            throw new InvalidOperationException("Unexpected native gunner exception boundary.");
        var first=new CodeInstruction(OpCodes.Ldarg_0);
        first.labels.AddRange(code[at].labels);code[at].labels.Clear();
        code.InsertRange(at,new[]{first,new CodeInstruction(OpCodes.Ldarg_2),
            new CodeInstruction(code[at].opcode,code[at].operand),new CodeInstruction(code[at+1].opcode,code[at+1].operand),
            new CodeInstruction(OpCodes.Call,AccessTools.Method(typeof(IceGunnerPatch),nameof(Offer)))});
        return code;
    }
}
