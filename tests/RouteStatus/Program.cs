using EnhancedAutopilot.Prototype;
int checks=0;
PassageEstimateChecks.Run(Check);
var estimate=new PassageEstimate();
object firstTarget=new();
estimate.Bind(1,firstTarget);
estimate.Sample(0,180,10,false,false);
for(int i=1;i<=9;i++)estimate.Sample(i,180-10*i,10,false,false);
estimate.Bind(1,firstTarget);
Check(estimate.Read(true).Percent==50,"Reordering the same mission retains progress");
estimate.Bind(1,new object());
Check(estimate.Read(true)==LegReading.Unknown,"Replacing the mission in the same slot clears progress");
estimate.Sample(10,90,10,false,false);
Check(estimate.Read(true).Percent==0,"A replacement begins at zero");
estimate.Bind(2,new object());
Check(estimate.Read(true)==LegReading.Unknown,"A different carrier starts its own estimate");
estimate.Reset();
for(int i=0;i<12;i++)
{
    double now=i*.5;
    float left=i<=10?100-5*i:49;
    estimate.Sample(now,left,i<=10?10:2,false,false);
    var reading=estimate.Read(true);
    Check(estimate.Read(false)==LegReading.Unknown && estimate.Read(true)==reading,"A passive helm cannot change owner history");
}
Check(estimate.Read(true) is {Metres:49,Percent:51,Seconds:>0 and <12},"Deceleration keeps history");
estimate.Reset();
for(int i=0;i<20;i++)estimate.Sample(i*.5,100,2,false,false);
Check(estimate.Read(true) is {Seconds:-1,Percent:0},"Sideways speed has no ETA");
for(int i=20;i<52;i++)estimate.Sample(i*.5,100-i%2,2,false,false);
Check(estimate.Read(true) is {Seconds:-1,Percent:1},"Repeated manoeuvres never add the same progress twice");
estimate.Sample(26,60,2,false,false);
Check(estimate.Read(true) is {Seconds:-1,Percent:2},"A shortcut is not distance travelled");
estimate.Sample(26.5,59,2,false,false);
estimate.Sample(27,58,2,false,false);
Check(estimate.Read(true).Seconds==29,"Timing resumes after a replan");
estimate.Sample(27.5,58,0,true,true);
Check(estimate.Read(true) is {Seconds:-1,Percent:100},"Arrival at staging point");
estimate.Sample(28,float.NaN,0,false,false);
Check(estimate.Read(true)==LegReading.Unknown,"Unknown position clears the estimate");
estimate.Sample(29,60,2,false,false);
estimate.Sample(30,58,2,false,false);
estimate.Sample(31,56,2,false,false);
Check(estimate.Read(true).Seconds==28,"Stable direct approach");
for(int i=1;i<=20;i++)
{
    estimate.Sample(31+.5*i,56-i,2,false,false);
    Check(estimate.Read(true).Seconds==(int)Math.Round(28-.5*i),"Half-second samples keep fractional countdown");
}
estimate.Sample(1,14,2,false,false);
Check(estimate.Read(true) is {Seconds:-1,Percent:0},"Clock rewind isolates rounds");
void Check(bool value,string name){if(!value)throw new InvalidOperationException(name);checks++;}
var active=new RouteFacts(Selected:true,DestinationKnown:true);
string State(RouteFacts facts)=>RouteStatus.Resolve(facts);
Check(State(default)=="НЕ ЗАДАН","inactive navigation has no route");
Check(State(active with{EndpointReached=true,IceOnSwim=true})=="ПОМЕХА — ЛЁД НА ПУТИ ВОДОЛАЗА",
    "a reachable stop does not suppress the ice warning for the diver");
Check(State(active with{IceOnApproach=true})=="ПОМЕХА — ЛЁД НА ПОДХОДЕ К ЦЕЛИ","ice advisory while travelling");
Check(State(active with{IceOnSwim=true,Recalculation=true})=="ПЕРЕРАСЧЁТ","keep the ongoing route calculation visible");
Check(State(active)=="НЕ ЗАДАН","absent path without an actual calculation request is not a calculation");
Check(State(active with {InitialCalculation=true})=="РАСЧЁТ","first queued route calculation is explicit");
Check(State(active with {PathKnown=true,PathUsable=true})=="ПРОЛОЖЕН","usable native route is laid");
var iceLeg=active with {ConditionalIce=true,PathKnown=true,PathUsable=true};
Check(State(iceLeg)=="ЛЁД НА ПУТИ","a hypothetical leg is not a verified path");
Check(State(iceLeg with {Recalculation=true})=="ПЕРЕРАСЧЁТ" &&
    State(iceLeg with {EndpointReached=true})=="КОНЕЧНАЯ ТОЧКА ДОСТИГНУТА" &&
    State(iceLeg with {DockApproach=true})=="ПОДХОД К СТЫКОВОЧНОМУ ПОРТУ" &&
    State(iceLeg with {Selected=false})=="НЕ ЗАДАН","a conditional guide cannot override higher priority phases");
Check(State(iceLeg with {ConditionalIce=false})=="ПРОЛОЖЕН","a new verified leg clears the ice indication");
Check(State(active with {PathKnown=true,PathUsable=false})=="ПРОХОД НЕ НАЙДЕН","failed or empty calculated native path is not pending calculation");
Check(State(active with {PathKnown=true,PathUsable=false,SearchBudgetLimited=true})=="ПРЕДЕЛ РАСЧЁТА МАРШРУТА","bounded geometry is not falsely declared impassable");
Check(State(active with {PathKnown=true,PathUsable=false,Recalculation=true})=="ПЕРЕРАСЧЁТ","actual pending rebuild differs from its previously failed path");
Check(State(active with {PathKnown=true,PathUsable=true,Recalculation=true})=="ПЕРЕРАСЧЁТ","moving target or queued route repair can recalculate an old usable path");
Check(State(active with {InitialCalculation=true,BypassSearch=true})=="ПОИСК ОБХОДА","failed approach retries show bypass search instead of first calculation");
Check(State(active with {InitialCalculation=true,BypassSearch=true,SearchUnavailable=true})=="ПРОХОД НЕ НАЙДЕН","exhausted bounded search differs from a search still running");
Check(State(active with {DockApproach=true})=="ПОДХОД К СТЫКОВОЧНОМУ ПОРТУ","active final port alignment reports port approach");
Check(State(active with {DockApproach=true,DockTransit=true})=="ПОИСК ОБХОДА","outpost geometry transit reports its bypass phase");
Check(State(active with {DockApproach=true,DockTransit=true,DockBlocked=true})=="ПРОХОД НЕ НАЙДЕН","bounded dock transit failure has priority over its transit flag");
Check(State(active with {DockApproach=true,EndpointReached=true})=="КОНЕЧНАЯ ТОЧКА ДОСТИГНУТА","physically aligned ready port is an attained endpoint");
Check(State(active with {EndpointReached=true})=="КОНЕЧНАЯ ТОЧКА ДОСТИГНУТА","physical mission/direct endpoint arrival is recognized");
Check(State(active with {EndpointReached=true,SearchUnavailable=true})=="ПРОХОД НЕ НАЙДЕН","intermediate failed-search hold cannot masquerade as final arrival");
Check(State(active with {DestinationKnown=false,InitialCalculation=true,BypassSearch=true})=="НЕ ЗАДАН","manual ordering without selected goal has no route");
Check(State(active with {Selected=false,PathKnown=true,PathUsable=true})=="НЕ ЗАДАН","manual control does not expose a stale native path as active");
Check(State(new(DockedAtDestination:true))=="КОНЕЧНАЯ ТОЧКА ДОСТИГНУТА","actual docking at end outpost survives native switch to position hold");
var source=new ConsoleSnapshot("mode","Аванпост A","hold",State(active with {PathKnown=true,PathUsable=true}),"",true,
    new[]{new ConsoleMission(3,"Mission name","Awaiting",true)},71,10,4,2,66);
Check(source.Goal=="Аванпост A"&&source.Mission=="ПРОЛОЖЕН"&&source.Mission!=source.Goal,"goal and route state carry independent meanings without altering snapshot shape");
var recalculated=source with {Mission=State(active with {Recalculation=true})};
Check(recalculated.CanContinue==source.CanContinue&&recalculated.IceToken==source.IceToken&&
    recalculated.DepartureSeconds==source.DepartureSeconds&&recalculated.AlertSequence==source.AlertSequence&&
    recalculated.AlertKind==source.AlertKind&&recalculated.AlertVolume==source.AlertVolume&&ReferenceEquals(recalculated.Missions,source.Missions),
    "route string replacement leaves authoritative continue, selection, countdown and audio envelope untouched");
var states=new[]{"РАСЧЁТ","ПРОЛОЖЕН","ПЕРЕРАСЧЁТ","ПОИСК ОБХОДА","ПРОХОД НЕ НАЙДЕН","ПОДХОД К СТЫКОВОЧНОМУ ПОРТУ","КОНЕЧНАЯ ТОЧКА ДОСТИГНУТА","НЕ ЗАДАН"};
Check(states.All(value=>value.Length<256),"all route states fit unchanged production codec text bound");
Console.WriteLine($"Route status: {checks}/{checks}");
