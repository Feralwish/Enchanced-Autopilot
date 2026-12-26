using Barotrauma;

namespace EnhancedAutopilot;

internal static class NativeDialogs
{
    // A modal can outlive the terminal that created it. Remove our callbacks
    // before Close since an animated dialog may stay in MessageBoxes for frames.
    internal static void ClosePending()
    {
        var assembly=typeof(Mod).Assembly;
        foreach (var dialog in GUIMessageBox.MessageBoxes.OfType<GUIMessageBox>().ToArray())
        {
            bool ours=false;
            foreach (var button in dialog.Buttons)
            {
                if(button.OnClicked is not {} action)continue;
                foreach (var handler in action.GetInvocationList())
                {
                    if (handler.Method.Module.Assembly!=assembly)continue;
                    button.OnClicked-= (GUIButton.OnClickedHandler)handler;
                    ours=true;
                }
            }
            if(ours)dialog.Close();
        }
    }
}
