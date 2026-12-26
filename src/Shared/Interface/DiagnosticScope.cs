using Barotrauma;
using Barotrauma.Items.Components;

namespace EnhancedAutopilot.Prototype;

// A diagnostic focus never claims navigation or initializes a tactical adapter.
internal sealed class DiagnosticScope
{
    internal Steering? Focus {get;private set;}
    internal Submarine? Station {get;private set;}
    internal string Source {get;private set;}="none";
    private readonly List<Steering> posts=new();
    private readonly List<ushort> unavailable=new();

    private static Submarine? LocalHull()
    {
        if(GameMain.GameSession==null || Level.Loaded==null)return null;
#if CLIENT
        if(Character.Controlled is not {Removed:false} actor)return null;
        if(actor.Submarine is {} aboard && aboard.TeamID==actor.TeamID && AutopilotScope.Allows(aboard))return aboard;
#endif
        Submarine? found=null;
        foreach(var root in Submarine.MainSubs)
        {
            if(root==null || !AutopilotScope.Allows(root))continue;
#if CLIENT
            if(root.TeamID!=actor.TeamID)continue;
#endif
            if(found!=null && root!=found)return null;
            found=root;
        }
        return found;
    }

    internal static bool Eligible(Steering post)
    {
#if CLIENT
        if(Character.Controlled is not {Removed:false} actor || post.Item.Submarine?.TeamID!=actor.TeamID ||
            post.ControlledSub is {} target && target.TeamID!=actor.TeamID)return false;
#endif
        return AutopilotScope.Allows(post);
    }

    internal static DiagnosticScope Find(Steering? selected)
    {
        var scope=new DiagnosticScope();
        if(selected!=null && Eligible(selected))
        {
            scope.Focus=selected;
#if CLIENT
            scope.Source="selected";
#else
            scope.Source="explicit";
#endif
        }
#if CLIENT
        else if(ReportObservation.Recent() is {} recent && Eligible(recent.Helm))
        {
            scope.Focus=recent.Helm;
            scope.Source="last";
        }
#endif
        scope.Station=scope.Focus?.Item.Submarine??LocalHull();
        if(scope.Station is not {} station)return scope;
        foreach(var item in Item.ItemList)
        {
            if(item.Removed || item.Submarine!=station)continue;
            var post=TacticalBridge.ExistingHelm(item);
            if(post!=null && Eligible(post))scope.posts.Add(post);
            else if(post!=null || TacticalBridge.HasController(item))scope.unavailable.Add(item.ID);
        }
        // A remote post is listed separately. It cannot silently replace the bridge.
        if(scope.Focus==null)
        {
            var local=scope.posts.Where(h=>h.ControlledSub==station);
            scope.Focus=local.OrderByDescending(Owner).ThenByDescending(h=>h.HasPower)
                .ThenBy(h=>h.Item.ID).FirstOrDefault();
            scope.Source=scope.Focus==null?"vessel":scope.posts.Count==1 && scope.unavailable.Count==0?"onboard":"automatic";
        }
        return scope;
    }

    private static bool Owner(Steering post)=>PrototypeRuntime.IsAuthority && PrototypeRuntime.IsCurrentLevel &&
        post.ControlledSub is {} boat && PrototypeRuntime.TryContext(boat,out var c) && c.Owner==post;

    internal IEnumerable<string> Lines()
    {
        if(Station==null)yield break;
        yield return $"station={Station.ID} posts={posts.Count} unavailable={unavailable.Count} focus={Focus?.Item.ID.ToString()??"none"}";
        foreach(var post in posts)
        {
            string line=$"helm={post.Item.ID} target={post.ControlledSub?.ID.ToString()??"none"}";
            try
            {
                string mode=!post.AutoPilot?"manual":post.MaintainPos?"hold":post.LevelStartSelected?"mission":post.LevelEndSelected?"passage":"other";
                line+=$" power={post.HasPower} mode={mode} tactical={TacticalBridge.IsTactical(post)}";
                ControlAnalysisReport? study=null;
                if(PrototypeRuntime.IsAuthority)
                {
                    line+=$" owner={Owner(post)}";
                    study=HelmControl.InspectStudy(post);
                }
#if CLIENT
                else
                {
                    line+=$" sync={PrototypeNetwork.State(post)}";
                    study=ControlAnalysisNetwork.Inspect(post);
                }
#endif
                if(study is {} a)line+=$" study={a.State} step={a.Step} drive={a.Drive} ballast={a.Ballast} detail={a.Detail}";
            }
            catch(Exception e){line+=$" unavailable={e.GetType().Name}";}
            yield return line;
        }
        foreach(var id in unavailable)yield return $"helm={id} unavailable=unbound";
    }
}
