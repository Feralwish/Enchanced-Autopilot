using System.Numerics;
using EnhancedAutopilot.Prototype;

internal static class SafetyChecks
{
    internal static void Run(Action<bool,string> check)
    {
        Vector2[] hull={new(-5,-2),new(5,-2),new(5,2),new(-5,2)};
        var crystal=new EnvironmentHazard(EnvironmentKind.Crystal,EnvironmentShape.Box,Vector2.Zero,new(2,1),0,.6f,5,2);
        var vent=new EnvironmentHazard(EnvironmentKind.Vent,EnvironmentShape.Circle,Vector2.Zero,Vector2.Zero,2.5f,0,8,2);
        var web=new EnvironmentHazard(EnvironmentKind.Web,EnvironmentShape.Capsule,Vector2.Zero,new(0,8),2,.7f,3,.6f);
        bool Inside(Vector2[] polygon,Vector2 p)
        {
            for(int i=0;i<polygon.Length;i++)
            {var a=polygon[i];var edge=polygon[(i+1)%polygon.Length]-a;var d=p-a;if(edge.X*d.Y-edge.Y*d.X<-.002f)return false;}
            return true;
        }
        ObstacleEdge[] Edges(IEnumerable<Vector2[]> polygons)=>polygons.SelectMany(p=>Enumerable.Range(0,p.Length)
            .Select(i=>new ObstacleEdge(p[i],p[(i+1)%p.Length],Vector2.Zero){ShipOnly=true})).ToArray();
        foreach(var hazard in new[]{crystal,vent,web})
        {
            var polygon=new EnvironmentRoute(hull,new[]{hazard}).RequiredGeometry().Single();
            float margin=hazard.Kind==EnvironmentKind.Web?3:10;
            var x=new Vector2(MathF.Cos(hazard.Rotation),MathF.Sin(hazard.Rotation));var y=new Vector2(-x.Y,x.X);
            // Probe all boundary normals, rotated box corners and capsule endpoints.
            for(int i=0;i<360;i++)
            {
                var n=new Vector2(MathF.Cos(i*MathF.PI/180),MathF.Sin(i*MathF.PI/180));
                var core=hazard.Shape switch
                {
                    EnvironmentShape.Circle=>n*hazard.Radius,
                    EnvironmentShape.Capsule=>n*hazard.Radius+y*(Vector2.Dot(n,y)>=0?8:-8),
                    _=>x*(Vector2.Dot(n,x)>=0?2:-2)+y*(Vector2.Dot(n,y)>=0?1:-1)
                };
                check(Inside(polygon,core+n*(margin-.001f)),"Safety envelope never cuts inside native shape plus required margin");
            }
            var edges=Edges(new[]{polygon});
            check(edges.Any(e=>GeometrySweep.Intersects(hull,new(-40,0),new(40,0),e,0,0,0)),
                "Continuous whole-hull sweep rejects crossing hazard even with safe endpoints");
            check(edges.All(e=>!GeometrySweep.Intersects(hull,new(-40,35),new(40,35),e,0,0,0)),
                "Safety envelope leaves a spacious bypass available");
        }
        var mixed=new EnvironmentRoute(hull,new[]{crystal,vent,web,web with{Kind=EnvironmentKind.Flora},web with{Kind=EnvironmentKind.Force}});
        check(mixed.RequiredGeometry().Count()==3,"Spores and currents never become mandatory exclusion zones");
        check(new EnvironmentRoute(hull,new[]{crystal,vent},true,Vector2.Zero).RequiredGeometry().Count()==2,
            "Minimum mission approach never removes vent or crystal stand-off");
        var nearWeb=new EnvironmentRoute(hull,new[]{web},true,Vector2.Zero);
        check(!nearWeb.RequiredGeometry().Any(),"Minimum approach keeps local web exception near mission");
        var farWeb=new EnvironmentRoute(hull,new[]{web with{Center=new(200,0)}},true,Vector2.Zero);
        check(farWeb.RequiredGeometry().Any(),"Minimum approach cannot ignore web earlier on the route");
        var wide=web with{Shape=EnvironmentShape.Box,Center=new(80,0),HalfSize=new(100,10),Rotation=0};
        var pieces=new EnvironmentRoute(hull,new[]{wide},true,Vector2.Zero).RequiredGeometry().ToArray();
        check(pieces.Any(p=>Inside(p,new(100,0))) && pieces.All(p=>!Inside(p,new(50,0))),
            "Partial web overlap preserves outside hazard and only removes nearby mission area");
        var many=Enumerable.Range(0,2100).Select(i=>crystal with{Center=new(i*50,0)}).Append(web).ToArray();
        check(new EnvironmentRoute(hull,many).RequiredGeometry().Count()==2101,"Soft-cost inventory cap cannot drop required web or crystal safety");

        var solids=new EnvironmentRoute(hull,new[]{vent}).RequiredGeometry().ToArray();
        GlobalRouteSearch Search(float halfHeight)
        {
            var search=new GlobalRouteSearch(new(-40,0),new[]{new Vector2(40,0)},hull,Array.Empty<ObstacleEdge>(),solids,
                new(-60,-halfHeight),new(60,halfHeight),4,2);
            for(int i=0;i<10000&&!search.Finished;i++)search.Step(2);
            check(search.Finished,"Required hazard route search finishes within bounded slices");return search;
        }
        var broad=Search(40);
        check(broad.Success && broad.Route.Any(p=>Math.Abs(p.Y)>14),"Global route plans around ten-metre stand-off before local encounter");
        var boundaries=Edges(solids);
        for(int i=1;i<broad.Route.Length;i++)
            check(boundaries.All(e=>!GeometrySweep.Intersects(hull,broad.Route[i-1],broad.Route[i],e,0,0,0)),
                "Smoothed global route cannot cut through mandatory hazard envelope");
        check(!Search(10).Success,"No route is preferable to crossing unsafe crystal or vent clearance");

        // An acoustic detour toward an overhead hazard must not override its geometry.
        Vector2[] smallHull={new(-3,-2),new(3,-2),new(3,2),new(-3,2)};
        var model=new PhysicsModel{Mass=100,HorizontalForce=80,TotalHullVolume=10000,BallastVolume=2000,
            PumpFlowPerSecond=500,NeutralBallastLevel=.35f};
        var initial=new PhysicsState(Vector2.Zero,new(2,0),700);
        var overhead=vent with{Center=new(15,19)};
        var terrain=Edges(new EnvironmentRoute(smallHull,new[]{overhead}).RequiredGeometry());
        var decision=new SilentRoutePolicy().Plan(new(model,initial),smallHull,terrain,[],
            new[]{new AcousticSource(1,Vector2.Zero,12)},new[]{new AcousticListener(1,new(14,-3),Vector2.Zero,1,-1,false)},
            new(80,0),new(100,0),.2f,float.PositiveInfinity);
        var state=initial;
        for(int i=0;i<40;i++)
        {
            var command=i<12?decision.CommandVirtual:PhysicsPredictor.BrakeCommand(model,state);
            var next=PhysicsPredictor.Step(model,state,command,.25f);
            check(terrain.All(e=>GeometrySweep.SafeMotion(smallHull,state.Position,next.Position,e,i*.25f,.25f,0)),
                "Acoustic command and braking forecast remain outside mandatory volcanic envelope");
            state=next;
        }
    }
}
