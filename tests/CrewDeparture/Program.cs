using EnhancedAutopilot.Prototype;

int checks=0;
void Check(bool condition,string description)
{checks++;if(!condition)throw new InvalidOperationException(description);}
var timer=new CrewDeparture();
Check(CrewDeparture.MustWait(false,false,false),"living diver waits");
Check(!CrewDeparture.MustWait(true,false,false),"dead diver excluded");
Check(!CrewDeparture.MustWait(false,true,true),"exact main hull aboard");
Check(!CrewDeparture.MustWait(false,true,true),"owned docked shuttle hull is aboard");
Check(CrewDeparture.MustWait(false,true,false),"undocked shuttle hull is outside");
Check(CrewDeparture.MustWait(false,true,false),"connected outpost hull is outside");
Check(CrewDeparture.MustWait(false,false,true),"position near main without hull is outside");
Check(!timer.Update(0,true,1,2,"A")&&timer.Outside==1&&!timer.Counting,"wait outside before timer");
Check(!timer.Update(.2,true,0,2,"A")&&timer.Remaining==2,"full delay after last board");
foreach(var now in new[]{.4,.6,.8,1.0,1.2})Check(!timer.Update(now,true,0,2,"A"),"not early");
Check(!timer.Update(1.4,true,1,2,"A")&&!timer.Counting,"reexit clears countdown");
Check(!timer.Update(1.6,true,0,2,"A")&&timer.Remaining==2,"reboard restarts full delay");
foreach(var now in new[]{1.8,2.0,2.2,2.4,2.6,2.8,3.0,3.2,3.4})Check(!timer.Update(now,true,0,2,"A"),"restarted delay");
Check(timer.Update(3.61,true,0,2,"A"),"elapsed delay allows confirm");
Check(!timer.Update(3.8,true,0,2,"B")&&timer.Remaining==2,"option/profile change restart");
Check(!timer.Update(10,true,0,2,"B")&&timer.Remaining==2,"suspension/power gap restart");
Check(!timer.Update(10.2,false,0,2,"B")&&!timer.Counting,"revoked/failed/unsupported confirmation reset");
Check(!timer.Update(10.4,true,0,2,"B")&&timer.Remaining==2,"reenabled full delay");
timer.Reset();
Check(!timer.Counting&&timer.Remaining==0,"explicit navigation reset");
Check(!timer.Update(double.NaN,true,0,2,"A"),"invalid time fails closed");
Check(!timer.Update(20,true,0,1,"A"),"minimum delay initial");
Check(!timer.Update(19,true,0,1,"A"),"rewound time restarts");
Check(!timer.Update(19.5,true,2,1,"A"),"crew check prevents release at deadline");
const double boarding=70d/60;
Check(!timer.Update(boarding,true,0,1,"A") && timer.Remaining==1,
    "fractional simulation time cannot add a second to the display");
Check(!timer.Update(boarding+.5,true,0,1,"A") && timer.Remaining==1,"countdown still active");
Check(!timer.Update(Math.BitDecrement(boarding+1),true,0,1,"A") && timer.Remaining==1,
    "rounding the display cannot authorize early departure");
Check(timer.Update(boarding+1,true,0,1,"A") && timer.Remaining==0,"depart at the real deadline");
Console.WriteLine($"CrewDeparture: {checks} passed");
