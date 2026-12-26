using Barotrauma;
using EnhancedAutopilot.Prototype;
using Microsoft.Xna.Framework;

namespace EnhancedAutopilot;

// Both previews are immutable. Never query live state again during export.
internal sealed class DiagnosticReportView : IDisposable
{
    private readonly GUIFrame frame;
    private readonly DiagnosticReport current;
    private readonly DiagnosticReport? previous;
    private DiagnosticReport snapshot;
    private readonly GUITextBlock hint;
    private readonly GUIButton? switchReport;
    private GUIListBox? list;
    private string otherDescription="";
    private readonly GUITextBox description;
    private readonly GUITextBox? nickname;
    private readonly GUITextBlock result;
    private readonly GUIButton save;
    private readonly GUIButton? send;
    private GUIMessageBox? confirmation;
    private Task<ReportDelivery.Result>? sending;
    // Accessed only by the UI thread. Keep the receipt across menu changes, never the view.
    private static Task<ReportDelivery.Result>? lastDelivery;
    private static DateTime lastCapture;
    private bool observingPrevious;
    private int issueNumber;
    private bool closed;

    private static string T(string key)=>TerminalText.Get("Report."+key);
    private static string PlayerNickname()
    {
        try
        {
            string? name=GameMain.Client?.Name;
            if(string.IsNullOrWhiteSpace(name) && Barotrauma.Steam.SteamManager.IsInitialized)
                name=Barotrauma.Steam.SteamManager.GetUsername();
            return ReportDelivery.TitleName(name);
        }
        catch(Exception){return "";}
    }
    private RectTransform Area(float x,float y,float width,float height)=>
        new(new Vector2(width,height),frame.RectTransform){RelativeOffset=new Vector2(x,y)};

    internal DiagnosticReportView(RectTransform parent,Action back)
    {
        current=snapshot=DiagnosticReport.Capture(DiagnosticCommands.ReportHelm());
        previous=DiagnosticReport.Previous();
        frame=new GUIFrame(new RectTransform(new Vector2(.60f,.80f),parent,Anchor.Center)
        {
            MinSize=new Point(GUI.IntScale(520),GUI.IntScale(480)),
            MaxSize=new Point(GUI.IntScale(940),GUI.IntScale(780))
        }){UserData="ea_report.preview"};
        try
        {
            var accent=new Color(255,209,97);
            _=new GUITextBlock(Area(.05f,.025f,previous==null?.90f:.52f,.07f),T("Open"),textColor:accent){AutoScaleHorizontal=true};
            if(previous!=null)
            {
                switchReport=new GUIButton(Area(.59f,.025f,.36f,.07f),T("Previous"),style:"GUIButtonSmall")
                    {UserData="ea_report.Toggle",OnClicked=(_,_)=>SwitchReport()};
                switchReport.TextBlock.AutoScaleHorizontal=true;
            }
            bool online=ReportDelivery.Endpoint!=null;
            _=new GUITextBlock(Area(.05f,.095f,.90f,.09f),T(online?"Share":"Local"),wrap:true){AutoScaleVertical=true};
            _=new GUITextBlock(Area(.05f,.19f,.90f,.05f),T("Description")){AutoScaleHorizontal=true};
            description=new GUITextBox(Area(.05f,.245f,.90f,.13f),"",wrap:true,font:GUIStyle.SmallFont,
                style:"GUITextBoxNoBorder",textAlignment:Alignment.TopLeft,createPenIcon:false)
                {UserData="ea_report.description",MaxTextLength=600};
            description.TextBlock.AutoScaleVertical=true;
            if(online)
            {
                _=new GUITextBlock(Area(.05f,.385f,.48f,.065f),T("Nickname")){AutoScaleHorizontal=true};
                nickname=new GUITextBox(Area(.54f,.385f,.41f,.065f),PlayerNickname(),font:GUIStyle.SmallFont,
                    createPenIcon:false){UserData="ea_report.nickname",MaxTextLength=32};
            }
            hint=new GUITextBlock(Area(.05f,online?.455f:.385f,.90f,.075f),"",textColor:accent,wrap:true){AutoScaleVertical=true};
            Render();
            result=new GUITextBlock(Area(.05f,.78f,.90f,.105f),"",font:GUIStyle.SmallFont,wrap:true)
                {AutoScaleVertical=true,UserData="ea_report.result"};
            Button(.05f,online ? .15f : .20f,"Back",back);
            Button(online ? .21f : .27f,online ? .25f : .33f,"Copy",Copy);
            save=Button(online ? .47f : .62f,online ? .23f : .33f,"Save",Save);
            if(online)
            {
                send=Button(.71f,.24f,"Send",ConfirmSend);
                send.TextColor=accent;
                RestoreReceipt();
                _=new GUICustomComponent(new RectTransform(Vector2.Zero,frame.RectTransform),onUpdate:(_,_)=>CheckDelivery());
            }
            description.OnTextChanged+=(_,_)=>{if(sending==null)result.Text="";save.Enabled=true;return true;};
        }
        catch
        {
            frame.RectTransform.Parent=null;
            throw;
        }
    }

    private bool SwitchReport()
    {
        if(closed || !Mod.Active || previous==null || sending!=null || issueNumber!=0 ||
            confirmation!=null && GUIMessageBox.MessageBoxes.Contains(confirmation))return false;
        description.Deselect();
        nickname?.Deselect();
        (description.Text,otherDescription)=(otherDescription,description.Text);
        snapshot=ReferenceEquals(snapshot,current)?previous:current;
        switchReport!.Text=T(ReferenceEquals(snapshot,current)?"Previous":"Current");
        result.Text="";
        save.Enabled=true;
        Render();
        RestoreReceipt();
        return true;
    }

    private void RestoreReceipt()
    {
        if(send==null || lastDelivery==null)return;
        observingPrevious=true;
        sending=lastDelivery;
        send.Enabled=false;
        result.Text=T("Sending");
        CheckDelivery();
    }

    private void Render()
    {
        hint.Text=snapshot.Source switch
        {
            "saved"=>T("SavedIncident")+" "+snapshot.CapturedUtc.ToLocalTime().ToString("g")+
                (IncidentReports.SaveFailed?" "+T("MemoryOnly"):""),
            "last"=>T("LastHelm"),"onboard"=>T("OnlyHelm"),"automatic"=>T("AutoHelm"),
            "none"=>T("MissingHelm"),"vessel"=>T("Vessel"),_=>T("Preview")
        };
        if(list!=null)
        {
            list.Visible=list.Enabled=false;
            list.RemoveFromGUIUpdateList();
            list.RectTransform.Parent=null;
        }
        float offset=nickname==null?0:.07f;
        list=new GUIListBox(Area(.05f,.465f+offset,.90f,.305f-offset)){UserData="ea_report.lines"};
        using var lines=new StringReader(snapshot.Text);
        int group=snapshot.Text.Length>12000?8:1;
        while(lines.ReadLine() is {} line)
        {
            for(int i=1;i<group && lines.ReadLine() is {} next;i++)line+=Environment.NewLine+next;
            var row=new GUITextBlock(new RectTransform(new Vector2(.98f,0),list.Content.RectTransform),
                line,font:GUIStyle.SmallFont,wrap:true){CanBeFocused=false};
            row.CalculateHeightFromText(GUI.IntScale(6));
        }
    }

    private GUIButton Button(float x,float width,string key,Action action)
    {
        var button=new GUIButton(Area(x,.895f,width,.07f),T(key),style:"GUIButtonSmall")
        {
            UserData="ea_report."+key,
            OnClicked=(b,_)=>{if(closed || !Mod.Active || !b.Enabled)return false;action();return true;}
        };
        button.TextBlock.AutoScaleHorizontal=true;
        return button;
    }

    private void ConfirmSend()
    {
        if(ReportDelivery.Endpoint is not {} endpoint || sending!=null || issueNumber!=0 ||
            confirmation!=null && GUIMessageBox.MessageBoxes.Contains(confirmation))return;
        description.Deselect();
        nickname?.Deselect();
        if(snapshot.NeedsDescription(description.Text))
        {
            result.Text=T(previous==null?"NeedsDescription":"ChooseIncident");
            return;
        }
        string payload=snapshot.WithDescription(description.Text);
        string name=ReportDelivery.TitleName(nickname?.Text);
        string prompt=T("Confirm")+Environment.NewLine+T("TitleName")+" "+(name.Length>0?name:"—");
        var dialog=new GUIMessageBox(T("Open"),prompt,new LocalizedString[]{T("Send"),TextManager.Get("Cancel")},
            relativeSize:new Vector2(.44f,.33f),minSize:new Point(GUI.IntScale(420),GUI.IntScale(240))){DrawOnTop=true};
        confirmation=dialog;
        dialog.Buttons[0].OnClicked=(_,_)=>
        {
            if(closed || !Mod.Active || confirmation!=dialog || sending!=null)return false;
            confirmation=null;
            dialog.Close();
            send!.Enabled=false;
            if(switchReport!=null)switchReport.Enabled=false;
            description.Readonly=true;
            if(nickname!=null)nickname.Readonly=true;
            result.Text=T("Sending");
            // A confirmed request owns its timeout independently of the pause menu.
            lastCapture=snapshot.CapturedUtc;
            observingPrevious=false;
            lastDelivery=sending=ReportDelivery.Send(endpoint,payload,CancellationToken.None,nickname:name);
            return true;
        };
        dialog.Buttons[1].OnClicked=(_,_)=>{confirmation=null;dialog.Close();return true;};
    }

    // Apply the HTTP result only on the game's UI thread, while this preview is still open.
    private void CheckDelivery()
    {
        if(closed || sending is not {IsCompleted:true} task)return;
        sending=null;
        var response=task.IsCompletedSuccessfully?task.Result:new ReportDelivery.Result(ReportDelivery.Outcome.Unconfirmed);
        if(observingPrevious)
        {
            send!.Enabled=response.Number==0 || lastCapture!=snapshot.CapturedUtc;
            result.Text=response.Number>0?T("LastIssue")+response.Number:T(response.Status.ToString());
            return;
        }
        issueNumber=response.Number;
        send!.Enabled=issueNumber==0;
        if(switchReport!=null)switchReport.Enabled=issueNumber==0;
        description.Readonly=issueNumber!=0;
        if(nickname!=null)nickname.Readonly=issueNumber!=0;
        result.Text=issueNumber>0?T("Created")+issueNumber:T(response.Status.ToString());
    }

    private void Copy()
    {
        try
        {
            Clipboard.SetText(snapshot.WithDescription(description.Text));
            result.Text=T("Copied")+(issueNumber>0?" "+T("Created")+issueNumber:"");
        }
        catch(Exception ex)
        {
            Mod.Log($"ea_report copy failed ({ex.GetType().Name})");
            result.Text=T("CopyFailed");
        }
    }
    private void Save()
    {
        try
        {
            string path=snapshot.Save(description.Text);
            save.Enabled=false;
            result.Text=T("Saved")+" "+path;
            Mod.Log($"ea_report saved {path}");
        }
        catch(Exception ex)
        {
            Mod.Log($"ea_report save failed ({ex.GetType().Name})");
            result.Text=T("SaveFailed");
        }
    }
    public void Dispose()
    {
        if(closed)return;
        closed=true;
        confirmation?.Close();
        nickname?.Deselect();
        description.Deselect();
        frame.Visible=frame.Enabled=false;
        frame.RemoveFromGUIUpdateList();
        frame.RectTransform.Parent=null;
    }
}
