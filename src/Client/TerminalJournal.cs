using System.Globalization;
using Barotrauma;
using EnhancedAutopilot.Prototype;
using Microsoft.Xna.Framework;

namespace EnhancedAutopilot;

public static partial class PrototypeGui
{
    private sealed partial class Terminal
    {
        private string journalSelection="";
        private JournalView? journalView;
        private string journalSignature="";
        private double nextJournalRead;
        private void RefreshJournal()
        {
            if(journalView!=null && Timing.TotalTime<nextJournalRead)return;
            journalView=VoyageJournalNetwork.Read(helm,journalSelection);
            journalSignature=journalView.Signature;
            nextJournalRead=Timing.TotalTime+.5;
        }

        private void BuildJournal()
        {
            RefreshJournal();
            var data=journalView!;
            int width=Math.Max(1,menu.Content.Rect.Width);
            int row=InfoRowHeight;
            string Time(int seconds)=>TimeSpan.FromSeconds(seconds).ToString(seconds>=3600?@"hh\:mm\:ss":@"mm\:ss",CultureInfo.InvariantCulture);
            string Translate(string text)=>TerminalCatalog.Default.Has(text)?TerminalText.Get(text):TerminalText.State(text);
            GUIFrame MakeRow(int h)=>new TerminalRow(menu,h);
            void TextRow(string text)
            {
                int h=TextHeight(text,width);
                Label(MakeRow(h).RectTransform,0,0,1,1,text).TextScale=terminalScale;
            }
            if(data.Pending){TextRow("> "+TerminalText.Get("AnalysisSync"));return;}
            if(data.StoragePending)
            {
                TextRow("> "+TerminalText.Get("JournalStoragePending"));
                if(data.Headers.Length==0)return;
            }
            if(screen==TerminalScreen.JournalVoyage)
            {
                var header=data.Headers.FirstOrDefault(x=>x.Id==journalSelection);
                if(header==null){TextRow("> "+TerminalText.Get("JournalEmpty"));return;}
                TextRow(Translate(header.Start)+" → "+Translate(header.End));
                TextRow("> "+Translate(header.State));
                foreach(var entry in data.Events)
                {
                    string[] parts=entry.Message.Split('|',2);
                    string message=parts.Length==2?Translate(parts[0])+": "+Translate(parts[1]):Translate(entry.Message);
                    TextRow("["+Time(entry.Seconds)+"] "+message);
                }
                return;
            }
            if(data.Headers.Length==0){TextRow("> "+TerminalText.Get("JournalEmpty"));return;}
            string[] samples={"[00.00.0000","00:00","00:00:00]"};
            int[] size=samples.Select(text=>(int)Math.Ceiling(TerminalText.Font.MeasureString(text).X*terminalScale)+GUI.IntScale(5)).ToArray();
            int dateLeft=Math.Max(width/4,width-size.Sum());
            int routeWidth=Math.Max(1,dateLeft-GUI.IntScale(8));
            foreach(var header in data.Headers)
            {
                string route=Translate(header.Start)+" → "+Translate(header.End);
                if(header.State=="JournalInterrupted")route+=" ("+Translate(header.State)+")";
                int h=TextHeight(route,routeWidth);
                var entry=MakeRow(h);
                var link=Link(entry.RectTransform,0,0,1,1,"",()=>
                {
                    journalSelection=header.Id;
                    Navigate(TerminalScreen.JournalVoyage);
                });
                var routeLabel=Label(link.RectTransform,0,0,1,1,route);
                PlaceControl(routeLabel,0,0,routeWidth,h);
                routeLabel.TextScale=terminalScale;
                var start=header.Started.ToLocalTime();
                string[] values={"["+start.ToString("dd.MM.yyyy",CultureInfo.InvariantCulture),
                    start.ToString("HH:mm",CultureInfo.InvariantCulture),
                    TimeSpan.FromSeconds(header.Duration).ToString(@"hh\:mm\:ss",CultureInfo.InvariantCulture)+"]"};
                int left=dateLeft;
                for(int i=0;i<values.Length;i++)
                {
                    var column=Label(link.RectTransform,0,0,1,1,values[i]);
                    column.TextScale=terminalScale;
                    column.Wrap=false;
                    column.TextAlignment=Alignment.CenterRight;
                    PlaceControl(column,left,0,size[i],row);
                    left+=size[i];
                }
            }
        }
    }
}
