using System.Globalization;
using System.Text;
using static System.FormattableString;

namespace EnhancedAutopilot.Prototype;

// The preview is also the wire payload. The explicit local save can keep every row.
internal static class FlightText
{
    internal const int PreviewBytes=45500; // 48,000 including the marker and up to 600 UTF-16 characters.
    private static string Number(float value)=>float.IsFinite(value)
        ?value.ToString(Math.Abs(value)>=1e8f?"G6":"0.###",CultureInfo.InvariantCulture):"-";

    private static string Movement(FlightSample f,double now,bool client)
    {
        string common=Invariant($"{now-f.At:0.000} {Number(f.X)} {Number(f.Y)} {Number(f.VX)} {Number(f.VY)} {Number(f.SendX)} {Number(f.SendY)} {Number(f.Voltage)} {Number(f.Draw)}");
        if(client)return common+Invariant($" {f.Sequence} {Number(f.Age)}");
        return common+Invariant($" {Number(f.EngineVoltage)} {Number(f.PumpVoltage)} {Number(f.DriveDraw)} {Number(f.DemandX)} {Number(f.DemandY)} {Number(f.Engine)} {Number(f.Lift)} {Number(f.Ballast)} {Number(f.Water)}")+
            Invariant($" {f.Node} {Number(f.GoalX)} {Number(f.GoalY)} {Number(f.SignalX)} {Number(f.SignalY)} {Number(f.PortX)} {Number(f.PortY)} {f.Timer} {f.Edges} {f.Ice}")+
            Invariant($" {f.Evaluated} {f.Rejected} {Number(f.ConflictSeconds)} {Number(f.ConflictMetres)} {Number(f.SurveyMs)} {Number(f.PlanMs)} {f.Sequence}");
    }

    private static string Event(FlightRecorder.Change change,double now,bool client)
    {
        var s=change.State;
        string common=Invariant($"{now-change.At:0.000} {s.Helm} {s.Flags:X} {s.Order} {s.Objective} {s.Study} {s.StudyStep}");
        if(!client)common+=Invariant($" {s.Route} {s.Retry} {s.Phase} {s.Source} {s.Priority} {s.Planner} {s.Profile} {s.Sonar} {s.Obstruction} {s.PowerProblem} {s.OwnPort} {s.TargetPort}");
        return common+Invariant($" {(byte)s.Selector}");
    }

    // Thin only the transmitted copy, always across the whole interval and keeping both endpoints.
    private static void Append(StringBuilder text,string prefix,string[] lines,int stride)
    {
        for(int i=0;i<lines.Length;i++)
            if(i%stride==0 || i==lines.Length-1 ||
                prefix=="P" && i>=lines.Length-4 || prefix=="A" && i<4)
                text.Append(prefix).Append(' ').AppendLine(lines[i]);
    }

    internal static (string Preview,string Full) Format(FlightRecorder recorder,double now,bool client,string key,int budget,bool recentOnly=false)
    {
        var data=recorder.Read(now,recentOnly);
        (FlightSample[] Frames,FlightRecorder.Change[] Events) tail=recentOnly?([],[]):recorder.AfterIncident(now);
        var after=Array.ConvertAll(tail.Frames,f=>Movement(f,now,client));
        var recovery=Array.ConvertAll(tail.Events,e=>Event(e,now,client));
        var events=Array.ConvertAll(data.Events,e=>Event(e,now,client));
        var samples=Array.ConvertAll(data.Frames,f=>Movement(f,now,client));
        var before=Array.ConvertAll(data.Before,f=>Movement(f,now,client));
        var incident=Array.ConvertAll(data.Incident,e=>Event(e,now,client));
        string header=Invariant($"ea_trace v1 source={(client?"received":"authority")} windowSec={(recentOnly?20:180)} maxHz=4 samples={samples.Length} events={events.Length} overflow={recorder.Overflow}");
        if(!recentOnly && double.IsFinite(recorder.IncidentAt) && now>=recorder.IncidentAt)
            header+=Invariant($" incidentAgeSec={now-recorder.IncidentAt:0.000} prior={before.Length} incidentEvents={incident.Length} after={after.Length} recoveryEvents={recovery.Length} recoveryOverflow={recorder.RecoveryOverflow}");
        const string changes="E=change I=incident R=recovery ageSec helm flagsHex order objective study step";
        const string movement="M=motion P=prior A=after ageSec xM yM vxMps vyMps outX outY helmVoltage helmDraw";
        string Render(int sampleStep,int eventStep,int incidentStep)
        {
            var text=new StringBuilder();
            int changeStep=Math.Max(1,incidentStep/4);
            text.AppendLine(header+Invariant($" strideM={sampleStep} strideE={eventStep} stridePA={incidentStep} strideIR={changeStep}"));
            text.AppendLine(key);
            text.AppendLine(changes+(client?"":" geometryRevision retries phase demand priority planner profile sonar directRejection power ownPort targetPort")+" selectorBits");
            text.AppendLine(movement+(client?" serverFrame receiveAgeSec":" engineMinV pumpMinV observedDraw demandX demandY engineFraction liftFraction ballastFraction fixedWater node nodeDXm nodeDYm signalDXm signalDYm portDXm portDYm dockSec edges ice evaluated rejected forecastSec forecastTravelM surveyMs planMs lastPublishedFrame"));
            Append(text,"I",incident,changeStep);
            Append(text,"P",before,incidentStep);
            Append(text,"R",recovery,changeStep);
            Append(text,"A",after,incidentStep);
            Append(text,"E",events,eventStep);
            Append(text,"M",samples,sampleStep);
            return text.ToString();
        }
        var full=Render(1,1,1);
        if(Encoding.UTF8.GetByteCount(full)<=budget)return (full,full);
        int eventStep=1,incidentStep=1;
        // Reserve room for the events and pre-fault data before distributing regular samples.
        int free=budget-Encoding.UTF8.GetByteCount(Render(1024,1,1));
        int stride=free>0?Math.Clamp(1+samples.Sum(x=>x.Length+4)/free,2,1024):16;
        while(true)
        {
            var preview=Render(stride,eventStep,incidentStep);
            if(Encoding.UTF8.GetByteCount(preview)<=budget)return (preview,full);
            if(stride<32)stride*=2;
            else if(incidentStep<2)incidentStep*=2;
            else if(stride<64)stride*=2;
            else if(eventStep<8)eventStep*=2;
            else if(stride<128)stride*=2;
            else if(incidentStep<8)incidentStep*=2;
            else if(eventStep<256)eventStep*=2;
            else if(stride<1024)stride*=2;
            else if(incidentStep<128)incidentStep*=2;
            else return ("ea_trace omitted (local save has full trace)"+Environment.NewLine,full);
        }
    }

    // Keep an entry for every section even on ships with hundreds of devices or installed mods.
    internal static string BoundSections(string full)
    {
        if(Encoding.UTF8.GetByteCount(full)<=PreviewBytes-12000)return full;
        var rows=full.Split('\n',StringSplitOptions.RemoveEmptyEntries);
        // History is chronological. If space is tight, keep the heading and newest suffix.
        int history=Array.FindIndex(rows,s=>s.StartsWith("ea_history ",StringComparison.Ordinal));
        int end=history+1;
        if(history>=0)while(end<rows.Length && rows[end].StartsWith("ea_history ",StringComparison.Ordinal))end++;
        int threshold=8192;
        while(true)
        {
            int skip=history+1;
            if(history>=0)
            {
                int left=threshold-Encoding.UTF8.GetByteCount(rows[history])-2;
                skip=end;
                while(skip>history+1 && (left-=Encoding.UTF8.GetByteCount(rows[skip-1])+2)>=0)skip--;
            }
            var result=new StringBuilder();
            string current="";
            int size=0;
            for(int index=0;index<rows.Length;index++)
            {
                if(index>history && index<skip)
                {
                    if(index==history+1)result.AppendLine("ea_history older entries truncated (see local save)");
                    continue;
                }
                string line=rows[index].TrimEnd('\r');
                int space=line.IndexOf(' ');
                string section=space<0?line:line[..space];
                int cap=threshold;
                if(threshold>=1024 && section is "ea_circuit" or "ea_control" or "ea_power" or "ea_mods")cap*=2;
                if(section!=current){size=0;current=section;}
                if(size<0)continue;
                int bytes=Encoding.UTF8.GetByteCount(line)+2;
                // Large CJK/multibyte diagnostics can overflow even with only
                // one row per section. Preserve the leading verdict and UTF-8.
                if(cap==512 && size==0 && bytes>cap)
                {
                    int remaining=cap-5;
                    foreach(var rune in line.EnumerateRunes())
                    {
                        if((remaining-=rune.Utf8SequenceLength)<0)break;
                        result.Append(rune);
                    }
                    result.AppendLine("...");
                    size=cap;
                    continue;
                }
                if(size>0 && size+bytes>cap)
                {
                    result.AppendLine(section+" truncated (see local save)");
                    size=-1;
                    continue;
                }
                result.AppendLine(line);
                size+=bytes;
            }
            var limited=result.ToString();
            if(Encoding.UTF8.GetByteCount(limited)<=PreviewBytes-12000 || threshold<=512)return limited;
            threshold/=2;
        }
    }
}
