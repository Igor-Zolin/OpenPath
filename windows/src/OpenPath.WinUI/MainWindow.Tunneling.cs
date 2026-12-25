using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace OpenPath.WinUI;

public sealed partial class MainWindow
{
    private Func<bool>? applyTunnelingEditor;
    private Control? tunnelingEditorEntry;

    private void ChangeTunnelSelectionMode()
    {
        if (TunnelSelectedSwitch.IsOn == profiles.TunnelSelectedOnly) return;
        if (!SaveTunnelingSetting(profiles.TunnelSelectedOnly, TunnelSelectedSwitch.IsOn,
                value => profiles.TunnelSelectedOnly = value))
        {
            TunnelSelectedSwitch.IsOn = profiles.TunnelSelectedOnly;
            return;
        }

        UpdateTunnelSelection();
        UpdateRoutingRulesStatus();
        if (connectionTask is not null) Notify(L("RoutingApplyNextConnection"));
    }

    private void UpdateTunnelSelection()
    {
        var selected = profiles.TunnelSelectedOnly;
        ExclusionSettingsButton.Content = L(selected ? "ChooseTunnelTraffic" : "ManageExclusions");
        TunnelModeHelp.Text = !selected ? L("TunnelAllHelp")
            : profiles.TunnelSelection.Count == 0 ? L("TunnelEmptyHelp")
            : string.Format(L("TunnelSelectedHelp"), profiles.TunnelSelection.Count);
    }

    private void OpenTunnelingSettings(Action open)
    {
        if (closing || activeDialog is not null)
        {
            return;
        }

        try
        {
            open();
        }
        catch (Exception exception)
        {
            ReportError(exception);
        }
    }

    private void OpenTunnelingEditor(string title, StackPanel form, InfoBar feedback, string saveLabel,
        Control entry, Func<bool> apply)
    {
        applyTunnelingEditor = apply;
        tunnelingEditorEntry = entry;
        TunnelingEditorTitle.Text = title;
        TunnelingBackLabel.Text = L("BackToTunneling");
        AutomationProperties.SetName(TunnelingBackButton, TunnelingBackLabel.Text);
        TunnelingCancelButton.Content = L("Cancel");
        TunnelingSaveButton.Content = saveLabel;
        TunnelingEditorFeedback.Content = feedback;
        TunnelingEditorScroll.Content = form;
        UpdatePage();
        TunnelingEditorScroll.ChangeView(null, 0, null, disableAnimation: true);
        TunnelingBackButton.Focus(FocusState.Programmatic);
    }

    private void SaveTunnelingEditor()
    {
        if (closing || applyTunnelingEditor is null)
        {
            return;
        }

        try
        {
            if (applyTunnelingEditor())
            {
                CloseTunnelingEditor();
            }
        }
        catch (Exception exception)
        {
            if (TunnelingEditorFeedback.Content is InfoBar feedback)
            {
                SetDialogError(feedback, exception);
            }
        }
    }

    private void CloseTunnelingEditor()
    {
        var entry = tunnelingEditorEntry;
        applyTunnelingEditor = null;
        tunnelingEditorEntry = null;
        TunnelingEditorScroll.Content = null;
        TunnelingEditorFeedback.Content = null;
        UpdatePage();
        entry?.Focus(FocusState.Programmatic);
    }

    private bool SaveTunnelingSetting<T>(T previous, T updated, Action<T> assign)
    {
        assign(updated);
        if (Save())
        {
            return true;
        }

        assign(previous);
        return false;
    }
}
