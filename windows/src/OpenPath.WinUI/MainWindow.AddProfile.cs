using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace OpenPath.WinUI;

public sealed partial class MainWindow
{
    // Validate while the dialog is open, then apply the captured values after it closes.
    private sealed record ProfileForm(StackPanel Panel, Func<Func<Task>> Prepare)
    {
        public static ProfileForm Create<T>(StackPanel panel, Func<T> validate, Action<T> apply) =>
            new(panel, () =>
            {
                var value = validate();
                return () =>
                {
                    apply(value);
                    return Task.CompletedTask;
                };
            });
    }

    private async Task ShowProfileEditorAsync(ProfileItem item, Func<ProfileItem?, InfoBar, ProfileForm> build)
    {
        var feedback = CreateDialogFeedback();
        var form = build(item, feedback);
        var apply = await ShowFormAsync(L("Edit"), form.Panel, feedback, L("Save"), form.Prepare, profileEditor: true);
        if (apply is not null) await apply();
    }

    private async void ManualProfileClicked(object sender, RoutedEventArgs args) => await RunActionAsync(AddProfileAsync);

    private async void ClipboardProfileClicked(object sender, RoutedEventArgs args) =>
        await RunActionAsync(async () =>
        {
            var data = Clipboard.GetContent();
            if (!data.Contains(StandardDataFormats.Text)) throw new InvalidDataException(L("ClipboardEmpty"));
            await ImportClipboardTextAsync(await data.GetTextAsync());
        });

    private async Task ImportClipboardTextAsync(string text)
    {
        var value = text.Trim().TrimStart('\uFEFF').TrimStart();
        if (value.Length == 0) throw new InvalidDataException(L("ClipboardEmpty"));
        if (value.StartsWith("vless://", StringComparison.OrdinalIgnoreCase) ||
            Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http")
        {
            await ImportLinkAsync(value);
            return;
        }

        var lines = value.ReplaceLineEndings("\n").Split('\n');
        if (value.StartsWith("vpn://", StringComparison.OrdinalIgnoreCase) ||
            lines.Any(line => line.Split('#', 2)[0].Trim().Equals("[Interface]", StringComparison.OrdinalIgnoreCase)))
        {
            AddAmneziaProfile(ValidateAmneziaInput(value, "AmneziaWG"));
            return;
        }

        var ssh = ProfileStore.ParseOpenSshConfig(lines);
        if (ssh.Count == 0) throw new InvalidDataException(L("ClipboardUnknown"));
        ApplySshImport(ssh);
    }

    private async Task AddProfileAsync()
    {
        var feedback = CreateDialogFeedback();
        var ssh = new SelectorBarItem { Text = "SSH" };
        var vless = new SelectorBarItem { Text = "VLESS" };
        var awg = new SelectorBarItem { Text = "AmneziaWG" };
        var protocols = new SelectorBar { Items = { ssh, vless, awg }, SelectedItem = ssh };
        AutomationProperties.SetName(protocols, L("ProfileProtocol"));

        var method = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(method, L("EntryMethod"));
        var header = new Grid
        {
            ColumnSpacing = 12,
            Margin = new Thickness(0, 0, 0, 12),
            ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition() },
            RowDefinitions = { new RowDefinition { Height = GridLength.Auto }, new RowDefinition { Height = GridLength.Auto } },
            Children = { protocols, method }
        };

        // Side by side when the dialog is wide enough, which leaves more height for the fields.
        void ArrangeHeader(bool wide)
        {
            header.RowSpacing = wide ? 0 : 8;
            Grid.SetColumnSpan(protocols, wide ? 1 : 2);
            Grid.SetRow(method, wide ? 0 : 1);
            Grid.SetColumn(method, wide ? 1 : 0);
            Grid.SetColumnSpan(method, wide ? 1 : 2);
        }

        ArrangeHeader(false);
        header.SizeChanged += (_, args) => ArrangeHeader(args.NewSize.Width >= 540);
        var body = new StackPanel();
        var drafts = new Dictionary<(SelectorBarItem, int), ProfileForm>();
        var methods = new Dictionary<SelectorBarItem, int>();
        ProfileForm? current = null;

        void ShowFields()
        {
            var protocol = protocols.SelectedItem;
            var index = method.SelectedIndex;
            if (protocol is null || index < 0) return;
            methods[protocol] = index;
            if (!drafts.TryGetValue((protocol, index), out current))
            {
                current = protocol == ssh ? (index == 0 ? BuildSshForm(null, feedback) : BuildSshImportForm(feedback))
                    : protocol == vless ? (index == 0 ? BuildLinkForm(feedback) : BuildVlessForm(null, feedback))
                    : BuildAmneziaForm(feedback);
                drafts.Add((protocol, index), current);
            }
            feedback.IsOpen = false;
            feedback.Visibility = Visibility.Collapsed;
            body.Children.Clear();
            body.Children.Add(current.Panel);
        }

        void ShowMethods()
        {
            var protocol = protocols.SelectedItem;
            if (protocol is null) return;
            var index = methods.GetValueOrDefault(protocol);
            method.SelectionChanged -= MethodChanged;
            method.ItemsSource = protocol == ssh ? new[] { L("ManualEntry"), L("ImportSshConfig") }
                : protocol == vless ? new[] { L("KeyOrSubscription"), L("ManualSingBoxConfig") }
                : new[] { "AmneziaWG" };
            method.Visibility = protocol == awg ? Visibility.Collapsed : Visibility.Visible;
            method.SelectedIndex = index;
            method.SelectionChanged += MethodChanged;
            ShowFields();
        }

        void MethodChanged(object sender, SelectionChangedEventArgs args) => ShowFields();

        ShowMethods();
        protocols.SelectionChanged += (_, _) => ShowMethods();
        var apply = await ShowFormAsync(L("AddProfile"), body, feedback, L("AddProfile"), () => current!.Prepare(), header: header, profileEditor: true);
        if (apply is not null) await apply();
    }

    private ProfileForm BuildSshImportForm(InfoBar feedback)
    {
        var panel = new StackPanel { Spacing = 12 };
        var defaultPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "config");
        var file = AddDialogFileBox(panel, L("ImportSshConfig"), File.Exists(defaultPath) ? defaultPath : null, feedback);
        return new ProfileForm(panel, () =>
        {
            var path = DialogRequired(file);
            if (!File.Exists(path)) throw new FileNotFoundException(L("SshConfigMissing"), path);
            return () => RunOperationAsync(token => ImportSshProfilesAsync(path, token));
        });
    }
}
