using System.Text.Json;
using Barotrauma;
using Barotrauma.Items.Components;

namespace EnhancedAutopilot.Prototype;

internal sealed record VoyageEntry(int Seconds,string Message);
internal sealed record VoyageHeader(string Id,string Start,string End,DateTimeOffset Started,int Duration,string State);
internal sealed record VoyageScope(string CampaignSeed,string Vessel);
internal sealed record RecordedVoyage(VoyageHeader Header,List<VoyageEntry> Events,VoyageScope? Scope=null);

internal static class VoyageJournal
{
    private static string? collection, lastMotion,lastRoute,lastGoal;
    private static Level? level;
    private static GameSession? session, startingSession, clearedSession;
    private static Level? clearedLevel;
    private static DateTimeOffset realStart;
    private static List<RecordedVoyage> records=new();
    // Keep only new completions when a collection is unavailable. Never replace
    // a journal with a partial in-memory view after an unsuccessful read.
    private static readonly Dictionary<string,List<RecordedVoyage>> unsaved=new();
    private static RecordedVoyage? active;
    private static double nextUpdate,nextSave;
    private static bool calibrated, storageFault;
    private static string PathFor(string key)=>Path.Combine(Mod.DataDirectory,"Journals",key+".json");
    private static string Clip(string value)=>value.Length>192?value[..192]:value;

    internal static void TrackStart(GameSession current)
    {
        Finish();
        clearedSession=null;clearedLevel=null;
        startingSession=current;
        realStart=DateTimeOffset.UtcNow;
    }

    internal static void Prepare()
    {
        if(!PrototypeRuntime.IsAuthority)return;
        CampaignSettings.Refresh();
        var current=GameMain.GameSession;
        string? key=CampaignSettings.Key;
        // A hosted server may have cleared or replaced this file while the
        // client was away. Cache it within one campaign session only, even
        // when the user reopens exactly the same save, seed and vessel.
        bool sameCollection=collection==key && ReferenceEquals(session,current);
        if(!sameCollection || level!=Level.Loaded)
        {
            Finish();
            level=Level.Loaded;
            session=current;
        }
        if(sameCollection)
        {
            if(storageFault && Timing.TotalTime>=nextSave)Synchronize();
            return;
        }
        collection=key;
        storageFault=false;
        records=new();
        Synchronize();
    }

    private static List<RecordedVoyage>? Load(string path)
    {
        try
        {
            var data=JsonSerializer.Deserialize(File.ReadAllText(path),NativeStorageJson.Default.ListRecordedVoyage);
            if(data==null || data.Any(v=>v?.Header==null || string.IsNullOrWhiteSpace(v.Header.Id) ||
                v.Header.State is not ("JournalCompleted" or "JournalInterrupted" or "JournalInProgress") ||
                v.Header.Start==null || v.Header.End==null ||
                v.Events==null || v.Events.Any(entry=>entry?.Message==null)))
                throw new JsonException("Invalid voyage journal");
            return Merge(data);
        }
        catch(FileNotFoundException){return [];}
        catch(DirectoryNotFoundException){return [];}
        catch(Exception error){if(!storageFault)Mod.Log("Voyage journal read: "+error.Message);return null;}
    }

    // Older settings only identified a file path. A later tenant of that
    // path must not inherit them after completing its first voyage. Read the
    // evidence without synchronizing, rewriting or clearing any journal.
    internal static bool ConfirmsLegacySettings(string slot,string seed,DateTimeOffset lastWrite)
    {
        var saved=Load(PathFor(slot));
        var pending=Load(PathFor(slot+".pending"));
        var recovery=Load(PathFor(slot+".recovery"));
        if(saved==null || pending==null || recovery==null)return false;
        var history=Merge(saved.Concat(pending).Concat(recovery).Concat(unsaved.GetValueOrDefault(slot)??[]));
        return history!=null && history.All(v=>v.Scope?.CampaignSeed==seed) &&
            history.Any(v=>v.Header.State=="JournalCompleted" && v.Header.Started!=default && v.Header.Started<=lastWrite);
    }

    // A replay of the same completion is safe after interrupted cleanup. A
    // shared ID alone is insufficient: list equality must include each event.
    private static List<RecordedVoyage>? Merge(IEnumerable<RecordedVoyage> voyages)
    {
        var index=new Dictionary<string,RecordedVoyage>(StringComparer.Ordinal);
        foreach(var voyage in voyages)
        {
            if(index.TryAdd(voyage.Header.Id,voyage))continue;
            var old=index[voyage.Header.Id];
            if(old.Header==voyage.Header && old.Scope==voyage.Scope && old.Events.SequenceEqual(voyage.Events))continue;
            if(!storageFault)Mod.Log("Voyage journal read: conflicting voyage IDs");
            return null;
        }
        return index.Values.ToList();
    }

    private static bool Write(string path,List<RecordedVoyage> voyages)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path+".tmp",JsonSerializer.Serialize(voyages,NativeStorageJson.Default.ListRecordedVoyage));
            File.Move(path+".tmp",path,true);
            return true;
        }
        catch(Exception error){Mod.Log("Voyage journal write: "+error.Message);return false;}
    }

    private static void Synchronize()
    {
        if(collection is not {} key)return;
        nextSave=Timing.TotalTime+15;
        string path=PathFor(key), pendingPath=PathFor(key+".pending"), recoveryPath=PathFor(key+".recovery");
        var saved=Load(path);
        var pending=Load(pendingPath);
        var recovery=Load(recoveryPath);
        var fresh=unsaved.GetValueOrDefault(key);
        var merged=Merge((saved??records).Concat(pending??[]).Concat(recovery??[]).Concat(fresh??[]));
        if(merged!=null)records=merged.Where(v=>v.Header.State=="JournalCompleted").ToList();
        else if(fresh!=null)records=Merge(records.Concat(fresh))??records;
        if(saved==null || pending==null || recovery==null || merged==null ||
           (fresh!=null || pending.Count!=0 || recovery.Count!=0 || saved.Count!=records.Count) && !Write(path,records))
        {
            storageFault=true;
            // Never replace an unreadable sidecar or either participant of
            // a conflict. Retain unsaved data in RAM if both sidecars fail.
            if(fresh==null)return;
            bool SaveSeparately(string destination,List<RecordedVoyage>? target,List<RecordedVoyage>? other)
            {
                if(target==null)return false;
                if(merged==null && target.Count>0 && (Merge(target.Concat(saved??[]))==null ||
                    Merge(target.Concat(other??[]))==null))return false;
                return Merge(target.Concat(fresh)) is {} additions && Write(destination,additions);
            }
            if(SaveSeparately(pendingPath,pending,recovery) || SaveSeparately(recoveryPath,recovery,pending))unsaved.Remove(key);
            return;
        }
        unsaved.Remove(key);
        storageFault=false;
        if(pending.Count>0)Cleanup(pendingPath);
        if(recovery.Count>0)Cleanup(recoveryPath);
        static void Cleanup(string sidecar)
        {
            // If cleanup fails, the next merge deduplicates by voyage ID.
            try {File.Delete(sidecar);}
            catch(Exception error){storageFault=true;Mod.Log("Voyage journal cleanup: "+error.Message);}
        }
    }

    private static VoyageScope? CurrentScope(Submarine? vessel)
    {
        if(collection==null || vessel==null || vessel!=Submarine.MainSub ||
            session?.Map?.Seed is not {Length:>0} seed || vessel.Info.Name is not {Length:>0} name)return null;
        return new(seed,name);
    }

    private static bool CanRecord(GameSession current) =>
        session==current && level?.Type==LevelData.LevelType.LocationConnection &&
        (level!=clearedLevel || session!=clearedSession);

    private static void StartIfNeeded(GameSession current,VoyageScope scope)
    {
        if(active!=null && active.Scope!=scope)active=null;
        if(active!=null)return;
        lastMotion=lastRoute=lastGoal=null;
        calibrated=false;
        active=new(new(Guid.NewGuid().ToString("N"),Clip(level?.StartLocation?.DisplayName.Value??current.StartLocation?.DisplayName.Value??"JournalStart"),
            Clip(level?.EndLocation?.DisplayName.Value??current.EndLocation?.DisplayName.Value??"RouteEnd"),
            current==startingSession?realStart:DateTimeOffset.UtcNow.AddSeconds(-Elapsed),
            Elapsed,"JournalInProgress"),new(),scope);
        Add("JournalStarted");
    }

    private static bool DockedAtDestination(Submarine vessel) =>
        level?.EndOutpost is {} destination && DockingPort.List.Any(port=>port.Docked &&
            port.Item.Submarine==vessel && port.DockingTarget?.Item.Submarine==destination);

    internal static void Observe(Steering helm,ConsoleSnapshot snapshot,MotionStatus motion,bool calibrationActive)
    {
        if(!PrototypeRuntime.IsAuthority || helm.ControlledSub==null || helm.ControlledSub!=Submarine.MainSub)return;
        Prepare();
        if(session is not {IsRunning:true} current || !CanRecord(current) ||
            CurrentScope(helm.ControlledSub) is not {} scope)return;
        double now=Timing.TotalTime;
        if(now<nextUpdate)return;
        nextUpdate=now+.5;
        StartIfNeeded(current,scope);
        if(active is not {Header.State:"JournalInProgress"})return;
        UpdateHeader(active.Header with{Duration=Elapsed});
        if(calibrationActive!=calibrated)
        {
            calibrated=calibrationActive;
            Add(calibrated?"AnalysisCalibrationApplied":"JournalCalibrationLost");
        }
        if(PrototypeRuntime.Selected(helm) && snapshot.Goal!="—" && snapshot.Goal!=lastGoal)
        {
            lastGoal=snapshot.Goal;
            Add("JournalDestination|"+Clip(snapshot.Goal));
        }
        // Debounce dynamic text such as docking countdowns and planning percentages.
        string category=motion.Kind.ToString();
        if(motion.Kind is MotionKind.ControlProblem or MotionKind.Sonar or MotionKind.Ice)category+=":"+motion.Detail;
        if(lastMotion!=category)
        {
            lastMotion=category;
            Add(motion.ToProtocolText());
        }
        if(snapshot.Mission!=lastRoute)
        {
            lastRoute=snapshot.Mission;
            if(PrototypeRuntime.Selected(helm))
            {
                Add(snapshot.Mission);
                }
        }
    }

    private static int Elapsed=>(int)Math.Clamp(session?.RoundDuration??0,0,int.MaxValue);
    private static void Add(string message)
    {
        if(active is not {} voyage || string.IsNullOrWhiteSpace(message) || message=="—" ||
            voyage.Events.LastOrDefault()?.Message==message)return;
        voyage.Events.Add(new(Elapsed,Clip(message)));
    }
    private static void UpdateHeader(VoyageHeader header)
    {
        if(active==null)return;
        active=active with{Header=header};
    }

    private static IEnumerable<RecordedVoyage> ForTerminal(Steering helm)
    {
        Prepare();
        if(CurrentScope(helm.ControlledSub) is not {} scope)yield break;
        if(active is {Header.State:"JournalInProgress"} && active.Scope==scope)yield return active;
        for(int i=records.Count-1;i>=0;i--)
            if(records[i].Scope==scope)yield return records[i];
    }

    internal static JournalView Read(Steering helm,string id)
    {
        var visible=ForTerminal(helm);
        if(id.Length==0)return new(visible.Select(voyage=>voyage.Header).ToArray(),[],false,storageFault);
        var selected=visible.FirstOrDefault(voyage=>voyage.Header.Id==id);
        return selected==null?new([],[],false,storageFault):new([selected.Header],selected.Events.AsEnumerable().Reverse().ToArray(),false,storageFault);
    }

    internal static bool DeleteAll()
    {
        if(!StoredModData.DeleteCampaignFiles("Journals",".json",includePractice:true))return false;
        records.Clear();
        active=null;
        unsaved.Clear();
        storageFault=false;
        nextUpdate=nextSave=0;
        clearedSession=GameMain.GameSession;
        clearedLevel=Level.Loaded;
        return true;
    }

    internal static void FinishRound(GameSession current,bool progressed)
    {
        if(current!=GameMain.GameSession)return;
        Prepare();
        if(progressed && CanRecord(current) && Submarine.MainSub is {} vessel && CurrentScope(vessel) is {} scope)
        {
            StartIfNeeded(current,scope);
            if(active is {Header.State:"JournalInProgress"})
                Complete(DockedAtDestination(vessel)?"JournalDocked":"JournalCompleted");
        }
        Finish();
    }

    internal static void Finish()
    {
        if(active!=null)
        {
            clearedSession=session;
            clearedLevel=level;
        }
        if(storageFault && (collection!=null && unsaved.ContainsKey(collection) || Timing.TotalTime>=nextSave))Synchronize();
        active=null;
        nextUpdate=0;
    }

    private static void Complete(string eventKey)
    {
        if(active==null || collection==null)return;
        Add(eventKey);
        UpdateHeader(active.Header with{Duration=Math.Max(active.Header.Duration,Elapsed),State="JournalCompleted"});
        if(!unsaved.TryGetValue(collection,out var list))unsaved[collection]=list=[];
        list.Add(active);
        Synchronize();
    }
}
