using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;

namespace EnhancedAutopilot.Prototype;

internal static partial class PrototypeNetwork
{
#if CLIENT
    internal static bool SubmitPassage(Steering helm,PassageView view,PassageAction action,int first=-1,int[]? ids=null)
    {
        if(helm.DisableControls || !helm.HasPower || !AutopilotScope.Allows(helm))return false;
        return PrototypeRuntime.IsAuthority ? ApplyPassage(helm,view,action,first,ids??[]) :
            Request(helm,(byte)action,first,plan:view,stops:ids);
    }
#endif
    private static bool ApplyPassage(Steering helm,PassageView shown,PassageAction action,int first,int[] ids)
    {
        if(!PrototypeRuntime.IsAuthority || !helm.HasPower || !AutopilotScope.Recheck(helm) ||
            helm.ControlledSub is not {} sub || Level.Loaded==null)return false;
        PrototypeRuntime.EnsureContext();
        if(action==PassageAction.StartDisplay)return first==-1 && ids.Length==0 && TerminalChecks.Begin(helm);
        var c=PrototypeRuntime.ContextFor(sub);
        var m=c.Missions;
        m.ObserveIdle(sub);
        // A fresh order from the original post can re-arm stabilization
        // after a manual takeover or native hold. It never clears the latch.
        bool reacquire=shown.Block==PassageBlock.Reconnect && PrototypeRuntime.CanRearmDescent(c,helm) &&
            action is PassageAction.Direct or PassageAction.Route or PassageAction.Visit or PassageAction.LeaveForExit;
        if(shown.Catalogue!=MissionCatalogue.Revision() || shown.Revision!=m.PlanRevision ||
           shown.Block==PassageBlock.Reconnect && !reacquire ||
           (c.Descent.Confirmed || c.Descent.Warning) && !reacquire || PrototypeRuntime.RunningControlTrial(helm))return false;
        // ApplyPassage is synchronous locally. The server requires TryOffer; entering
        // emergency hold revokes every earlier offer on this vessel, on every helm.
        if(c.EmergencyStopped && (action is not (PassageAction.Route or PassageAction.Visit or PassageAction.Direct) ||
            !MissionNavigation.CanReleaseEmergency(true,sub,EmergencyController.HasGroundSupport)))return false;
        if(action==PassageAction.LeaveCrew)
            return first==PassageView.End && ids.Length==0 && !shown.ExitOnly && shown.Departure.Token!=0 &&
                MissionOperations.DepartWithoutCrew(helm,c,sub,shown.Departure.Token);
        if(action==PassageAction.LeaveForExit)
            return first==PassageView.End && ids.Length==0 && shown.Departure.Token!=0 &&
                PrototypeRuntime.StartExitAfterWarning(helm,c,sub,shown.Departure.Token);
        bool Offered(int id)=>shown.Stops.Any(s=>s.Id==id && s.Has(StopState.Available));
        if(action==PassageAction.Direct)
        {
            if(ids.Length!=0 || !m.CanDepart(sub) || first!=PassageView.End &&
                (!shown.Stops.Any(s=>s.Id==first && s.Has(StopState.Delivery)) || !m.IsDelivery(first)))return false;
            if(TacticalBridge.IsTactical(helm))return TacticalBridge.SetMode(helm,1);
            if(!PrototypeRuntime.RequestNavigationMode(helm,1))return false;
            helm.AutoPilot=true;
            PrototypeRuntime.StartFinalPassage(helm,c);
            return true;
        }
        if(action is PassageAction.Include or PassageAction.Ignore)
            return ids.Length==0 && Offered(first) && PrototypeRuntime.MissionSelected(helm) && !m.Single &&
                !PrototypeRuntime.Standby(helm) && m.Respond(first,action==PassageAction.Include);
        if(action is not (PassageAction.Route or PassageAction.Visit) || !ids.All(Offered) ||
            ids.Length>shown.Stops.Length)return false;
        if(!m.SetItinerary(helm,sub,ids,action==PassageAction.Visit,first,()=>PrototypeRuntime.ClaimNavigation(helm)))return false;
        PrototypeRuntime.AcceptMissionOrder(helm,c,false);
        return true;
    }
}
