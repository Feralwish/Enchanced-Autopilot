using Barotrauma;
using Microsoft.Xna.Framework;
using EnhancedAutopilot.Prototype;

namespace EnhancedAutopilot;

public static partial class PrototypeGui
{
    private sealed partial class Terminal
    {
        private readonly Dictionary<GUIComponent,(bool Visible,bool Enabled,bool Focus)> interactionMask = new();
        private bool UpdateInteractionGate()
        {
            // Native repair/wiring HUDs have priority over Steering. The selected-item update
            // still runs our fallback hook, so do not resurrect the navigation window
            // while the game has selected a maintenance HUD instead.
            bool maintenance = helm.Item.ActiveHUDs.Any(component =>
                component is Barotrauma.Items.Components.Repairable or Barotrauma.Items.Components.ConnectionPanel &&
                component.GuiFrame?.Visible == true);
            if (maintenance)
            {
                if (interactionMask.Count == 0)
                {
                    foreach(var input in colorInputs)input.Deselect();delayInput?.Deselect();volumeInput?.Deselect();
                    foreach (var component in frame.GetAllChildren().Prepend(frame))
                    {
                        interactionMask[component]=(component.Visible,component.Enabled,component.CanBeFocused);
                        // Native registration queues may already contain this frame's children.
                        // Mask every entry as well as removing the current registered tree.
                        component.Visible=false;component.Enabled=false;component.CanBeFocused=false;
                    }
                }
                // Entries registered before the priority change must stop intercepting clicks
                // during this same GUI refresh, including all navigation child buttons.
                frame.RemoveFromGUIUpdateList();
                return false;
            }
            foreach (var entry in interactionMask)
            {
                entry.Key.Visible=entry.Value.Visible;entry.Key.Enabled=entry.Value.Enabled;
                entry.Key.CanBeFocused=entry.Value.Focus;
            }
            interactionMask.Clear();
            return true;
        }
        private bool UpdatePowerGate()
        {
            bool powered = helm.HasPower;
            double now = Timing.TotalTime;
            homeReveal=0;
            // CreateGUI also runs on unattended helms. Only start the display for its operator.
            bool selected = Character.Controlled is { } user &&
                (user.SelectedItem==helm.Item || user.SelectedSecondaryItem==helm.Item);
            if (!powered)
            {
                EndStartup();
                MaskForPower();
                bootDisplay.Visible = false;
                return false;
            }
            if(selected && !folded)(bootStarted,bootHealth)=PassageDisplay.Startup(helm);
            if (!double.IsNaN(bootStarted) && now - bootStarted < StartupDuration)
            {
                MaskForPower();
                var bounds=interior.Rect;
                PlaceControl(bootDisplay,bounds.X-frame.Rect.X,bounds.Y-frame.Rect.Y,bounds.Width,bounds.Height);
                bootDisplay.Visible = !folded;
                if(!folded && screen==TerminalScreen.Home)
                    homeReveal=(float)Math.Clamp((now-bootStarted-RevealStart)/RevealDuration,0,1);
                return false;
            }
            EndStartup();
            bootDisplay.Visible = false;
            if (powerMasked)
            {
                foreach (var entry in powerMask)
                {
                    entry.Key.Enabled=entry.Value.Enabled;
                    entry.Key.AutoDraw=entry.Value.AutoDraw;
                }
                powerMask.Clear();
                powerMasked = false;
                interior.Enabled = interior.Visible = true;
            }
            return true;
        }
        private void EndStartup()
        {
            if(double.IsNaN(bootStarted))return;
            bootStarted=double.NaN;
        }
        private void MaskForPower()
        {
            if (powerMasked) return;
            powerMasked = true;
            foreach(var input in colorInputs)input.Deselect();
            delayInput?.Deselect();
            volumeInput?.Deselect();
            // Disable actual controls as well as hiding their parent: a native update list
            // may still contain the previously focused child until the next refresh.
            foreach (var component in interior.GetAllChildren().Prepend(interior))
                powerMask[component]=(component.Enabled,component.AutoDraw);
            foreach (var component in powerMask.Keys)
            {
                component.Enabled=false;
                component.AutoDraw=false;
            }
            interior.Visible = false;
        }
        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            void RestorePart(Action restore)
            {
                try { restore(); }
                catch(Exception error){ Mod.Log("Terminal console restore: "+error.Message); }
            }
            RestorePart(DetachControls);
            RestorePart(()=>frame.RectTransform.Parent=null);
            RestorePart(()=>nativeHelmFrame.CanBeFocused=nativeHelmFrameFocusable);
            foreach (var original in nativeOverlap) RestorePart(()=>original.Key.AllowUIOverlap=original.Value);
            nativeOverlap.Clear();
            if(helm.Item.Removed)return;
            RestorePart(RestoreDocking);
            RestorePart(RestoreControls);
            foreach(var original in originals)RestorePart(original.Restore);
            if(telemetryCaptions!=null)
                foreach(var caption in telemetryCaptions)RestorePart(caption.Restore);
        }
        private void DetachControls()
        {
            foreach(var input in colorInputs)input.Deselect();delayInput?.Deselect();volumeInput?.Deselect();
            frame.RemoveFromGUIUpdateList();
            foreach(var component in frame.GetAllChildren().Prepend(frame))
            {component.Visible=false;component.Enabled=false;component.CanBeFocused=false;}
        }
        private void RestoreDocking()
        {
            foreach (var child in dockingChildren) child.Component.Visible = child.Visible;
            helm.dockingContainer.Color=dockingColors.Normal;helm.dockingContainer.HoverColor=dockingColors.Hover;
            helm.dockingContainer.PressedColor=dockingColors.Pressed;helm.dockingContainer.SelectedColor=dockingColors.Selected;
            helm.statusContainer.Visible=statusVisible;
            helm.dockingContainer.CanBeFocused=dockingFocusable;
        }
        private void RestoreControls()
        {
            helm.levelStartTickBox.Visible = startVisible; helm.levelEndTickBox.Visible = endVisible;
            helm.levelStartTickBox.Text = startText; helm.levelStartTickBox.ToolTip = startTip;
            helm.levelEndTickBox.Text = endText; helm.levelEndTickBox.ToolTip = endTip;
            helm.autoPilotLevelStartTip = nativeStartTip; helm.autoPilotLevelEndTip = nativeEndTip;
            helm.tipContainer.Visible = tipVisible;
            helm.levelStartTickBox.TextBlock.Wrap = startFlags.Wrap; helm.levelStartTickBox.TextBlock.AutoScaleHorizontal = startFlags.Horizontal; helm.levelStartTickBox.TextBlock.AutoScaleVertical = startFlags.Vertical;
            helm.levelEndTickBox.TextBlock.Wrap = endFlags.Wrap; helm.levelEndTickBox.TextBlock.AutoScaleHorizontal = endFlags.Horizontal; helm.levelEndTickBox.TextBlock.AutoScaleVertical = endFlags.Vertical;
            helm.levelStartTickBox.TextBlock.TextScale=startFlags.Scale;helm.levelEndTickBox.TextBlock.TextScale=endFlags.Scale;
            helm.maintainPosTickBox.TextBlock.Wrap=holdFlags.Wrap;
            helm.maintainPosTickBox.TextBlock.AutoScaleHorizontal=holdFlags.Horizontal;
            helm.maintainPosTickBox.TextBlock.AutoScaleVertical=holdFlags.Vertical;
            helm.maintainPosTickBox.TextBlock.TextScale=holdFlags.Scale;
        }
    }
}
