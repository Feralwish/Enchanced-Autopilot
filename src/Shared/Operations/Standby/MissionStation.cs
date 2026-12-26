using Context = EnhancedAutopilot.Prototype.PrototypeRuntime.Context;
using System.Numerics;

namespace EnhancedAutopilot.Prototype;

internal static partial class StationController
{
    internal static void ResetSite(Context c)
    {
        c.MissionSettled=false;
        c.MissionAnchor=null;c.MissionNodes=null;c.MissionPathGoal=null;
    }

    // A provisional survey point must not commit a crew berth.
    internal static void SetAnchor(Context c,Vector2? position)=>c.MissionAnchor=position;
    internal static Vector2 HoldAnchor(Context c,Vector2 fallback)=>c.MissionAnchor ??= fallback;
    internal static void Unsettle(Context c,bool resetMotion)
    {
        c.MissionSettled=false;
        if(resetMotion)c.HoldingSettled=c.QuietHold=false;
    }

    // A station belongs to the mission. A geometry refresh can invalidate a
    // provisional point but cannot release a crew already working at the site.
    internal static void InvalidateStand(Context c)
    {
        c.MissionAnchor=null;
        Unsettle(c,resetMotion:true);
    }

    internal static void HullChanged(Context c)
    {
        c.MissionNodes=null;
        c.ApproachSearch.Reset();
        c.MissionKeepDistance=c.Standby.Restore(c.Missions) && c.MissionMode==true;
        c.MissionApproachAttempted=false;
    }

    internal static void ProfileChanged(Context c)
    {
        c.MissionNodes=null;
        if(c.Missions.CrewBerth.HasValue || c.MissionMode!=true || c.Docking.Alignment!=null)return;
        ResetApproach(c);
        c.Standby.Restore(c.Missions);
    }

    private static void ResetApproach(Context c)
    {
        ApproachController.EndMissionIce(c);
        c.MissionKeepDistance=c.MissionSettled=false;
        c.ApproachSearch.Reset();
        c.MissionApproachAttempted=c.MissionApproachUnavailable=false;
        InvalidateStand(c);
    }

    internal static void BeginBerthing(Context c)
    {
        ResetApproach(c);
        c.Standby.Reset();
    }

    internal static void ResumeApproach(Context c)
    {
        c.MissionNodes=null;
        c.MissionPathGoal=null;
        InvalidateStand(c);
        c.MissionMotion="СБЛИЖЕНИЕ С ОБЪЕКТОМ ЗАДАНИЯ";
    }

    internal static void SecuredAt(Context c,Vector2 position)
    {
        c.MissionAnchor=position;
        if(c.AtSelectedSite)c.Missions.HoldForCrew(position);
    }
}
