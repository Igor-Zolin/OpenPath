using System.ComponentModel;
using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using OpenPath.Core;
using Windows.Graphics;

namespace OpenPath.WinUI;

public sealed partial class MainWindow : Window
{
    private const int MinimumWindowWidth = 540;
    private const int MinimumWindowHeight = 480;

    private readonly ProfileStore store = new();
    private readonly DesktopProfiles profiles;
    private readonly DependencyInstaller dependencies = new();
    private readonly TunnelSession session = new();
    private readonly BoundedLogBuffer logs = new();
    private readonly DispatcherQueueTimer logTimer;
    private readonly Queue<int> renderedLogLines = new();
    private LogColor? logForeground;
    private bool logRenderStale;
    private readonly Dictionary<string, int?> amneziaLatency = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int?> sshLatency = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int?> vlessLatency = new(StringComparer.OrdinalIgnoreCase);
    private readonly SolidColorBrush successfulPingBrush = new(Windows.UI.Color.FromArgb(255, 0, 255, 0));
    private readonly SolidColorBrush failedPingBrush = new(Windows.UI.Color.FromArgb(255, 255, 0, 0));
    private readonly Dictionary<(VlessProfile Profile, ConnectionMode Mode), string> protocolLabels = [];
    private readonly TrayIcon tray;
    private readonly nint windowHandle;

    private CancellationTokenSource? operationCancellation;
    private CancellationTokenSource? connectionCancellation;
    private Task<int>? connectionTask;
    private Task? operationTask;
    private ContentDialog? activeDialog;
    private ConnectionMode sshMode = ConnectionMode.Socks;
    private ConnectionMode vlessMode = ConnectionMode.SingBoxTun;
    private bool updatingControls;
    private bool closing;
    private bool allowClose;
    private bool busy;
    private bool pinging;
    private bool loadingProtocolLabels;
    private int protocolLabelsVersion;
    private ProfileItem[] profileRows = [];
    private readonly HashSet<string> collapsedGroups = [];
    private readonly Microsoft.UI.Xaml.Data.CollectionViewSource groupedProfiles = new() { IsSourceGrouped = true, ItemsPath = new PropertyPath(nameof(ProfileGroup.VisibleMembers)) };
    private ProfileGroup[] profileGroups = [];

    public MainWindow()
    {
        InitializeComponent();
        ElevationNotice.IsOpen = !Administrator;
        try
        {
            profiles = store.Load();
        }
        catch (Exception exception)
        {
            profiles = new DesktopProfiles();
            logs.Enqueue(exception.Message);
        }

        sshMode = profiles.LastSshMode is ConnectionMode.Socks or ConnectionMode.Route
            ? profiles.LastSshMode.Value : IsVless ? ConnectionMode.Socks : profiles.Mode;
        vlessMode = profiles.LastVlessMode is ConnectionMode.SingBoxTun or ConnectionMode.SystemProxy
            ? profiles.LastVlessMode.Value : IsVless ? profiles.Mode : ConnectionMode.SingBoxTun;
        EnsureActiveProfile();
        windowHandle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        UpdateMinimumWindowSize();
        Root.Loaded += AttachWindowScaleHandler;
        AppWindow.Resize(new SizeInt32(680, 600));
        AppWindow.Closing += (sender, args) =>
        {
            if (!allowClose)
            {
                args.Cancel = true;
                DispatcherQueue.TryEnqueue(() => _ = RequestCloseAsync());
            }
        };
        tray = new TrayIcon(
            windowHandle,
            RestoreWindow,
            () => _ = ChangeConnectionAsync(connectionTask is null),
            () => _ = ExitAsync());

        session.Log += logs.Enqueue;
        logTimer = DispatcherQueue.CreateTimer();
        logTimer.Interval = TimeSpan.FromMilliseconds(150);
        logTimer.IsRepeating = false;
        logTimer.Tick += (_, _) => FlushLogs();
        logs.EntriesAvailable += ScheduleLogFlush;
        ScheduleLogFlush();
        Activated += (_, args) =>
        {
            if (args.WindowActivationState != WindowActivationState.Deactivated && !closing)
            {
                FlushLogs();
            }
        };
        ClearLogsButton.Click += (_, _) =>
        {
            logs.Clear();
            renderedLogLines.Clear();
            logForeground = null;
            logRenderStale = false;
            LogBox.Inlines.Clear();
        };
        ToggleLogsButton.Click += (_, _) =>
        {
            logs.IsEnabled = !logs.IsEnabled;
            UpdateLogToggleLabel();
            FlushLogs();
        };

        Navigation.SelectionChanged += (_, _) => UpdatePage();
        ConnectionSwitch.Toggled += (_, _) =>
        {
            if (!updatingControls)
            {
                _ = ChangeConnectionAsync(ConnectionSwitch.IsOn);
            }
        };
        ModeCombo.SelectionChanged += (_, _) =>
        {
            if (ModeCombo.SelectedItem is ComboBoxItem { Tag: ConnectionMode mode })
            {
                ChangeMode(mode);
            }
        };
        PingButton.Click += async (_, _) => await MeasureProfilesAsync(profileRows);
        ProfileList.Loaded += (_, _) => ScrollToSelectedProfile();
        ProfileList.ItemClick += (_, args) =>
        {
            if (args.ClickedItem is ProfileItem item)
            {
                DispatcherQueue.TryEnqueue(() => ActivateProfile(item));
            }
        };
        ThemeCombo.SelectionChanged += (_, _) => UpdatePreference(ThemeCombo, value =>
        {
            profiles.Theme = value;
            ApplyTheme();
        });
        LanguageCombo.SelectionChanged += (_, _) => UpdatePreference(LanguageCombo, value =>
        {
            profiles.Language = value;
            ApplyLanguage();
            Refresh();
        });
        CloseBehaviorCombo.SelectionChanged += (_, _) => UpdatePreference(CloseBehaviorCombo, value => profiles.CloseBehavior = value);
        ExclusionSettingsButton.Click += (_, _) => OpenTunnelingSettings(EditExclusions);
        RoutingRulesButton.Click += (_, _) => OpenTunnelingSettings(EditRoutingRules);
        FragmentationSettingsButton.Click += (_, _) => OpenTunnelingSettings(EditFragmentation);
        TunnelingBackButton.Click += (_, _) => CloseTunnelingEditor();
        TunnelingCancelButton.Click += (_, _) => CloseTunnelingEditor();
        TunnelingSaveButton.Click += (_, _) => SaveTunnelingEditor();
        CheckSshButton.Click += async (_, _) => await RunOperationAsync(async cancellation =>
        {
            var version = await TunnelSession.GetSshVersionAsync(cancellation);
            logs.Enqueue(version);
            Notify(version);
        });
        InstallDependenciesButton.Click += async (_, _) => await RunActionAsync(InstallDependenciesAsync);
        RemoveDependenciesButton.Click += async (_, _) => await RunActionAsync(RemoveDependenciesAsync);
        RepairWintunButton.Click += async (_, _) => await RunActionAsync(RepairWintunAsync);
        ElevationRestartButton.Click += async (_, _) => await RunActionAsync(RestartAsAdminAsync);
        RestartAsAdminButton.Click += async (_, _) => await RunActionAsync(RestartAsAdminAsync);

        RequireAdminSwitch.IsOn = Program.RequireAdministrator;
        AutoServerSwitch.IsOn = profiles.AutoSelectServer;
        TunnelSelectedSwitch.IsOn = profiles.TunnelSelectedOnly;
        TunnelSelectedSwitch.Toggled += (_, _) => ChangeTunnelSelectionMode();
        FallbackSwitch.IsOn = profiles.FallbackEnabled;
        StartAtSignInSwitch.IsOn = profiles.StartOnSignIn;
        StartInTrayCheck.IsChecked = profiles.StartInTray;
        StartInTrayCheck.IsEnabled = StartAtSignInSwitch.IsOn;
        AutoServerSwitch.Toggled += (_, _) => SaveServerPreference(AutoServerSwitch, automatic: true);
        FallbackSwitch.Toggled += (_, _) => SaveServerPreference(FallbackSwitch, automatic: false);
        StartAtSignInSwitch.Toggled += (_, _) => SaveStartupPreference();
        StartInTrayCheck.Click += (_, _) => SaveStartInTrayPreference();
        RequireAdminSwitch.Toggled += (_, _) => Program.RequireAdministrator = RequireAdminSwitch.IsOn;
        if (profiles.StartOnSignIn)
        {
            ApplyStartupRegistration();
        }
        CheckUpdatesButton.Click += async (_, _) => await CheckForUpdatesAsync();
        DownloadUpdateLink.Click += async (_, _) => await OfferUpdateAsync();
        ApplyTheme();
        ApplyLanguage();
        Refresh();
        Root.Loaded += CheckSubscriptionsOnStartup;
        Navigation.SelectedItem = HomeNav;
        UpdatePage();
    }

    private bool IsVless => profiles.Mode is ConnectionMode.SingBoxTun or ConnectionMode.SystemProxy;

    private SshProfile? ActiveSsh => profiles.Ssh.Find(profile => SameName(profile.Name, profiles.SelectedSsh));
    private VlessProfile? ActiveVless => profiles.Vless.Find(profile => SameName(profile.Name, profiles.SelectedVless));
    private string? ActiveName => IsVless ? ActiveVless?.Name : ActiveSsh?.Name;
    private string? selectedAmneziaKey
    {
        get => profiles.SelectedAmneziaKey;
        set => profiles.SelectedAmneziaKey = value;
    }
    private readonly Dictionary<string, (string Name, string Protocol)> amneziaLabels = new();
    private string? amneziaConnection;
    private bool amneziaReady;
    private bool Administrator { get; } = TunnelSession.IsWindowsAdministrator();

    private void AttachWindowScaleHandler(object sender, RoutedEventArgs args)
    {
        Root.Loaded -= AttachWindowScaleHandler;
        _ = CheckForUpdatesAsync();
        if (Root.XamlRoot is { } xamlRoot)
        {
            xamlRoot.Changed += (_, _) => UpdateMinimumWindowSize();
            UpdateMinimumWindowSize();
        }
    }

    private void UpdateMinimumWindowSize()
    {
        if (AppWindow.Presenter is not OverlappedPresenter presenter)
        {
            return;
        }

        var scale = Root.XamlRoot?.RasterizationScale ?? 1;
        var width = (int)Math.Ceiling(MinimumWindowWidth * scale);
        var height = (int)Math.Ceiling(MinimumWindowHeight * scale);
        if (presenter.PreferredMinimumWidth != width)
        {
            presenter.PreferredMinimumWidth = width;
        }
        if (presenter.PreferredMinimumHeight != height)
        {
            presenter.PreferredMinimumHeight = height;
        }
    }

    private void UpdatePage()
    {
        var selected = (Navigation.SelectedItem as NavigationViewItem)?.Tag as string;
        HomePage.Visibility = VisibilityFor(selected is null or "Home");
        LogsPage.Visibility = VisibilityFor(selected == "Logs");
        var editorOpen = TunnelingEditorScroll.Content is not null;
        TunnelingPage.Visibility = VisibilityFor(selected == "Tunneling" && !editorOpen);
        TunnelingEditorPage.Visibility = VisibilityFor(selected == "Tunneling" && editorOpen);
        SettingsPage.Visibility = VisibilityFor(selected == "Settings");
        if (selected == "Logs")
        {
            FlushLogs();
        }
    }

    private void ChangeMode(ConnectionMode mode)
    {
        if (updatingControls || connectionTask is not null || transitioning || busy || mode == profiles.Mode)
        {
            return;
        }

        profiles.Mode = mode;
        RememberMode();
        Save();
        Refresh();
    }

    private void RememberMode()
    {
        if (IsVless)
        {
            vlessMode = profiles.Mode;
        }
        else
        {
            sshMode = profiles.Mode;
        }
    }

    private void Refresh()
    {
        if (selectedAmneziaKey is { } key && connectionTask is null && !profiles.LocalAmneziaKeys.Contains(key) &&
            !profiles.Subscriptions.Values.Any(saved => saved.ProtectedAmneziaKeys.Contains(key)))
        {
            selectedAmneziaKey = null;
            EnsureActiveProfile();
        }
        updatingControls = true;
        try
        {
            var modes = new List<(ConnectionMode Mode, string Label)>();
            if (selectedAmneziaKey is not null)
                modes.Add((profiles.Mode, "AmneziaWG TUN"));
            else if (IsVless && ActiveVless is { } vless)
            {
                if (!string.IsNullOrWhiteSpace(vless.TunConfigPath))
                {
                    modes.Add((ConnectionMode.SingBoxTun, "TUN"));
                }

                if (!string.IsNullOrWhiteSpace(vless.SystemProxyConfigPath))
                {
                    modes.Add((ConnectionMode.SystemProxy, L("SystemProxyMode")));
                }
            }
            else if (ActiveSsh is not null && !IsVless)
            {
                modes.Add((ConnectionMode.Socks, L("SocksMode")));
                modes.Add((ConnectionMode.Route, "tun2socks"));
            }

            var displayedModes = ModeCombo.Items.OfType<ComboBoxItem>()
                .Select(item => ((ConnectionMode)item.Tag, (string)item.Content));
            if (!displayedModes.SequenceEqual(modes))
            {
                ModeCombo.Items.Clear();
                foreach (var (mode, label) in modes)
                {
                    ModeCombo.Items.Add(new ComboBoxItem { Content = label, Tag = mode });
                }
            }

            ModeCombo.SelectedItem = ModeCombo.Items.OfType<ComboBoxItem>()
                .FirstOrDefault(item => item.Tag is ConnectionMode mode && mode == profiles.Mode);
            SetSelection(ThemeCombo, profiles.Theme);
            SetSelection(LanguageCombo, profiles.Language);
            SetSelection(CloseBehaviorCombo, profiles.CloseBehavior);

            RefreshProfileList();
            UpdatePingResult();
        }
        finally
        {
            updatingControls = false;
        }

        UpdateConnectionControls();
        UpdateRoutingRulesStatus();
        _ = LoadProtocolLabelsAsync();
    }

    private void RefreshProfileList()
    {
        var selected = ProfileList.SelectedItem as ProfileItem;
        var activeName = ActiveName;
        var entries = new List<(string Name, bool IsVless, string Protocol, SubscriptionInfo? Subscription, string? Key)>();
        entries.AddRange(profiles.Ssh.Select(p => (p.Name, false, "SSH", (SubscriptionInfo?)null, (string?)null)));
        entries.AddRange(profiles.Vless.Select(p => (p.Name, true, protocolLabels.GetValueOrDefault((p, vlessMode), "VLESS"), p.Subscription, (string?)null)));
        var currentKeys = new HashSet<string>();
        AddAmneziaRows(profiles.LocalAmneziaKeys, null);
        foreach (var saved in profiles.Subscriptions.Values)
            AddAmneziaRows(saved.ProtectedAmneziaKeys, saved.Info);
        foreach (var removed in amneziaLabels.Keys.Where(k => !currentKeys.Contains(k)).ToArray())
        {
            amneziaLabels.Remove(removed);
            amneziaLatency.Remove(removed);
        }

        void AddAmneziaRows(string[] keys, SubscriptionInfo? subscription)
        {
            foreach (var key in keys)
            {
                currentKeys.Add(key);
                if (!amneziaLabels.TryGetValue(key, out var label))
                {
                    try
                    {
                        var config = AmneziaWgConfig.Parse(ProfileStore.UnprotectPassword(key), "AmneziaWG");
                        label = (config.Name, "AmneziaWG");
                    }
                    catch (Exception)
                    {
                        label = ("Amnezia", "vpn://");
                    }
                    amneziaLabels[key] = label;
                }
                entries.Add((label.Name, false, label.Protocol, subscription, key));
            }
        }

        var items = entries
            .OrderBy(item => item.Subscription is not null)
            .ThenBy(item => item.Subscription?.Host, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Subscription?.Id, StringComparer.Ordinal)
            .ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(item => item.IsVless)
            .ToArray();
        var replaceRows = !profileRows.Select(row => (row.Name, row.IsVless, row.AmneziaKey, row.GroupId))
            .SequenceEqual(items.Select(item => (item.Name, item.IsVless, item.Key, item.Subscription?.Id)));
        if (replaceRows)
        {
            profileRows = items.Select(item => new ProfileItem(item.Name, item.IsVless, item.Key, item.Subscription?.Id)).ToArray();
        }

        for (var index = 0; index < items.Length; index++)
        {
            var item = items[index];
            var (text, brush) = GetPingResult(profileRows[index]);
            var active = item.Key is not null ? item.Key == selectedAmneziaKey : selectedAmneziaKey is null && item.IsVless == IsVless && SameName(item.Name, activeName);
            profileRows[index].Update(active, item.Protocol, text, brush);
        }

        var russian = UiText.Language == UiLanguage.Russian;
        var members = items.Select((item, index) => (item.Subscription, Row: profileRows[index]))
            .GroupBy(entry => entry.Subscription?.Id ?? string.Empty)
            .ToDictionary(group => group.Key, group => group.Select(entry => entry.Row).ToArray());
        var subscriptions = profiles.Subscriptions.Values.Select(saved => saved.Info)
            .Concat(profiles.Vless.Select(profile => profile.Subscription).OfType<SubscriptionInfo>())
            .DistinctBy(info => info.Id).OrderBy(info => info.Host, StringComparer.OrdinalIgnoreCase).ThenBy(info => info.Id);
        var groups = new List<ProfileGroup>();
        if (members.TryGetValue(string.Empty, out var local))
            groups.Add(new ProfileGroup("", russian ? "Локальные серверы" : "Local servers", "", !collapsedGroups.Contains(""), local));
        foreach (var info in subscriptions)
        {
            groups.Add(new ProfileGroup(info.Id, info.Host, info.DescribeUsage(russian), !collapsedGroups.Contains(info.Id),
                members.GetValueOrDefault(info.Id) ?? []));
        }
        if (replaceRows || !profileGroups.Select(g => g.Layout).SequenceEqual(groups.Select(g => g.Layout)))
        {
            profileGroups = groups.ToArray();
            foreach (var group in profileGroups)
                group.SetRefreshing(subscriptionDownloads.ContainsKey(group.Id));
            groupedProfiles.Source = profileGroups;
            ProfileList.ItemsSource = groupedProfiles.View;
            var highlighted = selected is null
                ? null
                : profileRows.FirstOrDefault(item => item.AmneziaKey == selected.AmneziaKey && item.GroupId == selected.GroupId && item.IsVless == selected.IsVless && SameName(item.Name, selected.Name));
            var target = highlighted ?? profileRows.FirstOrDefault(item => item.IsActive);
            ProfileList.SelectedItem = target is not null && ProfileList.Items.Contains(target) ? target : null;
            ScrollToSelectedProfile();
        }

        ProfilesEmptyText.Visibility = VisibilityFor(groups.Count == 0);
    }

    private void ProfileGroupClicked(object sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: ProfileGroup group })
        {
            if (!collapsedGroups.Add(group.Id)) collapsedGroups.Remove(group.Id);
            group.SetExpanded(!collapsedGroups.Contains(group.Id));
        }
    }

    private void ScrollToSelectedProfile()
    {
        if (ProfileList.IsLoaded && ProfileList.SelectedItem is ProfileItem selected)
        {
            ProfileList.ScrollIntoView(selected);
        }
    }

    private async Task LoadProtocolLabelsAsync()
    {
        if (loadingProtocolLabels)
        {
            return;
        }

        loadingProtocolLabels = true;
        try
        {
            while (!closing)
            {
                var mode = vlessMode;
                var version = protocolLabelsVersion;
                var missing = profiles.Vless.Where(profile => !protocolLabels.ContainsKey((profile, mode))).ToArray();
                if (missing.Length == 0)
                {
                    return;
                }

                var descriptions = await Task.Run(() => missing.Select(profile => ProfileProtocol.Describe(profile, mode)).ToArray());
                if (closing)
                {
                    return;
                }

                if (version != protocolLabelsVersion)
                {
                    continue;
                }

                for (var index = 0; index < missing.Length; index++)
                {
                    protocolLabels[(missing[index], mode)] = descriptions[index];
                }

                RefreshProfileList();
            }
        }
        finally
        {
            loadingProtocolLabels = false;
        }
    }

    private void InvalidateProtocolLabels()
    {
        protocolLabels.Clear();
        protocolLabelsVersion++;
    }

    private Dictionary<string, int?> PingResults(ProfileItem profile) =>
        profile.AmneziaKey is not null ? amneziaLatency : profile.IsVless ? vlessLatency : sshLatency;

    private (string Text, Brush? Brush) GetPingResult(ProfileItem? profile)
    {
        if (profile is null || !PingResults(profile).TryGetValue(profile.AmneziaKey ?? profile.Name, out var milliseconds))
        {
            return (string.Empty, null);
        }

        return milliseconds is int value
            ? (string.Format(L(profile.AmneziaKey is null ? "PingResult" : "PeerPingResult"), value), successfulPingBrush)
            : (L(profile.AmneziaKey is null ? "PingFailed" : "PeerPingFailed"), failedPingBrush);
    }

    private void UpdatePingResult()
    {
        var active = profileRows.FirstOrDefault(item => item.IsActive);
        var (text, brush) = active is not null && pingQueue?.Any(item => item.IsVless == active.IsVless &&
            item.AmneziaKey == active.AmneziaKey && SameName(item.Name, active.Name)) == true
            ? (L("Pinging"), (Brush?)null)
            : GetPingResult(active);
        PingResultText.Text = text;
        if (brush is null)
        {
            PingResultText.ClearValue(TextBlock.ForegroundProperty);
        }
        else
        {
            PingResultText.Foreground = brush;
        }
    }

    private void UpdateConnectionControls()
    {
        var connected = connectionTask is not null;
        var stopping = connected && connectionCancellation?.IsCancellationRequested == true;
        var available = !busy && !transitioning && !closing;
        var editable = !connected && available;
        var canToggle = available && !stopping && (connected || profileRows.Any(row => row.IsActive && row.CanStart));

        updatingControls = true;
        try
        {
            ConnectionSwitch.IsOn = connected && !stopping;
        }
        finally
        {
            updatingControls = false;
        }

        var status = stopping || transitioning || autoSelecting ? "Working" : !connected ? "Disconnected"
            : connectionHealthy switch { true => "Connected", false => "ConnectionLost", null => "CheckingConnection" };
        StatusText.Text = amneziaConnection is null ? L(status) : $"{L(status)} · AmneziaWG · {amneziaConnection}";
        ConnectionHealthNotice.Message = L("ConnectionLost");
        ConnectionHealthNotice.IsOpen = status == "ConnectionLost";
        ConnectionSwitch.IsEnabled = canToggle;
        ModeCombo.IsEnabled = editable && selectedAmneziaKey is null && ActiveName is not null;
        ProfileList.IsItemClickEnabled = available;
        AddProfileButton.IsEnabled = available;
        TunnelSelectedSwitch.IsEnabled = available;
        ExclusionSettingsButton.IsEnabled = available;
        RoutingRulesButton.IsEnabled = available;
        FragmentationSettingsButton.IsEnabled = available;
        InstallDependenciesButton.IsEnabled = editable;
        RemoveDependenciesButton.IsEnabled = editable && !pinging;
        RepairWintunButton.IsEnabled = editable && Administrator;
        RestartAsAdminButton.IsEnabled = editable && !Administrator;
        ElevationRestartButton.IsEnabled = RestartAsAdminButton.IsEnabled;
        CheckSshButton.IsEnabled = available;
        PingButton.IsEnabled = profileRows.Length > 0 && !pinging && !busy && !closing;
        tray.Update(L("OpenApp"), StatusText.Text, L(connected ? "Disconnect" : "Connect"), L("Exit"), canToggle);
    }

    private void SaveServerPreference(ToggleSwitch toggle, bool automatic)
    {
        if (updatingControls)
        {
            return;
        }

        if (automatic)
        {
            profiles.AutoSelectServer = toggle.IsOn;
        }
        else
        {
            profiles.FallbackEnabled = toggle.IsOn;
        }

        Save();
    }

    private void SaveStartupPreference()
    {
        profiles.StartOnSignIn = StartAtSignInSwitch.IsOn;
        StartInTrayCheck.IsEnabled = StartAtSignInSwitch.IsOn;
        Save();
        ApplyStartupRegistration();
    }

    private void SaveStartInTrayPreference()
    {
        profiles.StartInTray = StartInTrayCheck.IsChecked == true;
        Save();
    }

    private void ApplyStartupRegistration()
    {
        var executablePath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(executablePath))
        {
            return;
        }

        try
        {
            WindowsStartupRegistration.SetEnabled(profiles.StartOnSignIn, executablePath);
        }
        catch (Exception exception)
        {
            logs.Enqueue($"Startup registration failed: {exception.Message}");
        }
    }

    internal bool StartHiddenInTray => profiles.StartInTray && tray.IsAvailable;

    internal void HideToTray() => AppWindow.Hide();

    private bool CanEditProfile(ProfileItem item) => item.AmneziaKey is null && CanDeleteProfile(item);

    private bool CanDeleteProfile(ProfileItem item) => (item.AmneziaKey is null || item.GroupId is null) &&
        !busy && !transitioning && !closing && (connectionTask is null || !item.IsActive) && profileRows.Contains(item);

    private void ActivateProfile(ProfileItem item)
    {
        if (closing || connectionTask is not null || transitioning || busy || activeDialog is not null ||
            !profileRows.Contains(item) ||
            item.IsActive)
        {
            return;
        }

        SelectProfile(item);
        Save();
        Refresh();
    }

    private void HighlightProfile(bool isVless, string name)
    {
        var item = profileRows
            .FirstOrDefault(row => row.AmneziaKey is null && row.IsVless == isVless && SameName(row.Name, name));
        if (item is not null)
        {
            var group = profileGroups.FirstOrDefault(group => group.Members.Contains(item));
            if (group is not null && collapsedGroups.Remove(group.Id)) group.SetExpanded(true);
            ProfileList.SelectedItem = item;
            ScrollToSelectedProfile();
        }
    }

    private void SelectProfile(ProfileItem item)
    {
        if (item.AmneziaKey is { } key) selectedAmneziaKey = key;
        else SelectProfile(item.IsVless, item.Name);
    }

    private void SelectProfile(bool isVless, string name)
    {
        selectedAmneziaKey = null;
        if (isVless)
        {
            profiles.SelectedVless = name;
            profiles.Mode = ActiveVless is { } vless ? AvailableVlessMode(vless, vlessMode) : vlessMode;
        }
        else
        {
            profiles.SelectedSsh = name;
            profiles.Mode = sshMode;
        }
    }

    private void EnsureActiveProfile()
    {
        if (selectedAmneziaKey is not null) return;
        if (ActiveName is not null)
        {
            if (IsVless && ActiveVless is { } active)
            {
                profiles.Mode = AvailableVlessMode(active, profiles.Mode);
            }

            return;
        }

        var ssh = ActiveSsh ?? profiles.Ssh.FirstOrDefault();
        var vless = ActiveVless ?? profiles.Vless.FirstOrDefault();
        if (vless is not null && (IsVless || ssh is null))
        {
            SelectProfile(true, vless.Name);
        }
        else if (ssh is not null)
        {
            SelectProfile(false, ssh.Name);
        }
        else
        {
            selectedAmneziaKey = profiles.LocalAmneziaKeys.FirstOrDefault() ?? profiles.Subscriptions.Values.SelectMany(s => s.ProtectedAmneziaKeys).FirstOrDefault();
        }
    }

    private static ConnectionMode AvailableVlessMode(VlessProfile profile, ConnectionMode preferred)
    {
        return (string.IsNullOrWhiteSpace(profile.TunConfigPath), string.IsNullOrWhiteSpace(profile.SystemProxyConfigPath)) switch
        {
            (true, false) => ConnectionMode.SystemProxy,
            (false, true) => ConnectionMode.SingBoxTun,
            _ => preferred
        };
    }
    private async Task RunActionAsync(Func<Task> action)
    {
        if (closing || activeDialog is not null)
        {
            return;
        }

        try
        {
            await action();
        }
        catch (Exception exception)
        {
            ReportError(exception);
        }
    }

    private async Task RunOperationAsync(Func<CancellationToken, Task> action)
    {
        if (busy || transitioning || closing)
        {
            return;
        }

        using var cancellation = new CancellationTokenSource();
        operationCancellation = cancellation;
        busy = true;
        UpdateConnectionControls();
        try
        {
            operationTask = action(cancellation.Token);
            await operationTask;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            logs.Enqueue(L("OperationCanceled"));
        }
        catch (Exception exception)
        {
            ReportError(exception);
        }
        finally
        {
            operationTask = null;
            operationCancellation = null;
            busy = false;
            if (!closing)
            {
                UpdateConnectionControls();
            }
        }
    }

    private void ScheduleLogFlush() => DispatcherQueue.TryEnqueue(() =>
    {
        if (!closing && !logTimer.IsRunning)
        {
            logTimer.Start();
        }
    });

    private void FlushLogs()
    {
        var changed = logs.TryDrain(out var appended, out var trimmed);
        if (LogsPage.Visibility != Visibility.Visible || !AppWindow.IsVisible ||
            AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized })
        {
            logRenderStale |= changed;
            return;
        }

        if (!changed && !logRenderStale)
        {
            return;
        }

        var inlines = LogBox.Inlines;
        if (logRenderStale)
        {
            inlines.Clear();
            renderedLogLines.Clear();
            logForeground = null;
            appended = logs.GetSnapshot();
            trimmed = 0;
            logRenderStale = false;
        }

        for (; trimmed > 0; trimmed--)
        {
            for (var count = renderedLogLines.Dequeue(); count > 0; count--)
            {
                inlines.RemoveAt(0);
            }
        }

        foreach (var line in appended)
        {
            var runs = AnsiLogText.Parse(line + Environment.NewLine, logForeground, out logForeground);
            foreach (var segment in runs)
            {
                var run = new Run { Text = segment.Text };
                if (segment.Foreground is { } color)
                {
                    run.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, color.Red, color.Green, color.Blue));
                }

                inlines.Add(run);
            }

            renderedLogLines.Enqueue(runs.Count);
        }

        LogScroll.UpdateLayout();
        LogScroll.ChangeView(null, LogScroll.ScrollableHeight, null, disableAnimation: true);
    }

    private void UpdateLogToggleLabel() =>
        ToggleLogsButton.Content = L(logs.IsEnabled ? "DisableLogging" : "EnableLogging");

    private void Notify(string message, InfoBarSeverity severity = InfoBarSeverity.Informational)
    {
        if (!closing)
        {
            Notice.Message = message;
            Notice.Severity = severity;
            Notice.IsOpen = true;
        }
    }

    private void ReportError(Exception exception)
    {
        logs.Enqueue(exception.Message);
        Notify(exception.Message, InfoBarSeverity.Error);
    }

    private bool Save()
    {
        try
        {
            profiles.LastSshMode = sshMode;
            profiles.LastVlessMode = vlessMode;
            store.Save(profiles);
            return true;
        }
        catch (Exception exception)
        {
            ReportError(exception);
            return false;
        }
    }

    private void ApplyTheme()
    {
        Root.RequestedTheme = profiles.Theme switch
        {
            "Light" => ElementTheme.Light,
            "Dark" => ElementTheme.Dark,
            _ => ElementTheme.Default
        };
        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            AppWindow.TitleBar.PreferredTheme = profiles.Theme switch
            {
                "Light" => TitleBarTheme.Light,
                "Dark" => TitleBarTheme.Dark,
                _ => TitleBarTheme.UseDefaultAppMode
            };
        }
    }

    private void UpdatePreference(ComboBox combo, Action<string> change)
    {
        if (!updatingControls && combo.SelectedItem is ComboBoxItem { Tag: string value })
        {
            change(value);
            Save();
        }
    }

    internal void RestoreWindow()
    {
        AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter presenter &&
            presenter.State == OverlappedPresenterState.Minimized)
        {
            presenter.Restore();
        }
        Activate();
    }

    private async Task RequestCloseAsync()
    {
        if (closing || activeDialog is not null)
        {
            return;
        }

        if (profiles.CloseBehavior == "Exit" || !tray.IsAvailable)
        {
            await ExitAsync();
            return;
        }

        if (profiles.CloseBehavior == "MinimizeToTray")
        {
            AppWindow.Hide();
            return;
        }

        await RunActionAsync(async () =>
        {
            var remember = new CheckBox { Content = L("RememberChoice"), Margin = new Thickness(0, 8, 0, 0) };
            var content = new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = L(connectionTask is null ? "CloseMessage" : "CloseActiveMessage"), TextWrapping = TextWrapping.Wrap },
                    remember
                }
            };
            var dialog = CreateDialog(L("CloseTitle"), content, L("MinimizeToTray"));
            dialog.SecondaryButtonText = L("ExitApplication");
            var result = await ShowDialogAsync(dialog);
            if (result == ContentDialogResult.None)
            {
                return;
            }

            if (remember.IsChecked == true)
            {
                profiles.CloseBehavior = result == ContentDialogResult.Primary ? "MinimizeToTray" : "Exit";
                Save();
                Refresh();
            }

            if (result == ContentDialogResult.Primary)
            {
                AppWindow.Hide();
            }
            else
            {
                await ExitAsync();
            }
        });
    }

    private async Task ExitAsync()
    {
        if (closing)
        {
            return;
        }

        closing = true;
        updateCancellation.Cancel();
        subscriptionShutdown.Cancel();
        operationCancellation?.Cancel();
        pingCancellation?.Cancel();
        transitionCancellation?.Cancel();
        autoSelectCancellation?.Cancel();
        connectionCancellation?.Cancel();
        activeDialog?.Hide();
        await WaitForWorkAsync([connectionTask, operationTask, pingTask, transitionTask, .. subscriptionDownloads.Values]);
        subscriptionShutdown.Dispose();

        tray.Dispose();
        session.Dispose();
        logs.EntriesAvailable -= ScheduleLogFlush;
        logTimer.Stop();
        allowClose = true;
        Close();
    }

    private static async Task WaitForWorkAsync(params Task?[] tasks)
    {
        try
        {
            await Task.WhenAll(tasks.OfType<Task>());
        }
        catch (Exception)
        {
            // Each operation reports its own result.
        }
    }

    private async Task RestartAsAdminAsync()
    {
        try
        {
            Program.StartElevated();
            await ExitAsync();
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode == 1223)
        {
        }
    }

    private static bool SameName(string? first, string? second) =>
        string.Equals(first, second, StringComparison.OrdinalIgnoreCase);

    private static void SetSelection(ComboBox combo, string value)
    {
        combo.SelectedItem = combo.Items.OfType<ComboBoxItem>().FirstOrDefault(item => item.Tag as string == value);
    }

    private static Visibility VisibilityFor(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
}

[Microsoft.UI.Xaml.Data.Bindable]
public sealed class ProfileGroup(string id, string title, string usage, bool expanded, ProfileItem[] members) : INotifyPropertyChanged
{
    private bool isExpanded = expanded;
    public event PropertyChangedEventHandler? PropertyChanged;
    public string RefreshLabel => UiText.Language == UiLanguage.Russian ? "Обновить подписку" : "Refresh subscription";
    public string ActionsLabel => UiText.Language == UiLanguage.Russian ? "Действия с подпиской" : "Subscription actions";
    public bool CanRefresh { get; private set; } = true;
    internal void SetRefreshing(bool value)
    {
        if (CanRefresh == !value) return;
        CanRefresh = !value;
        PropertyChanged?.Invoke(this, new(nameof(CanRefresh)));
    }
    public Visibility RefreshVisibility => Id.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    public string Id => id;
    public string Title => title;
    public string Usage => usage;
    public Visibility UsageVisibility => usage.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    public string Chevron => isExpanded ? "\uE70D" : "\uE76C";
    public ProfileItem[] Members => members;
    public System.Collections.ObjectModel.ObservableCollection<ProfileItem> VisibleMembers { get; } = new(expanded ? members : []);
    public void SetExpanded(bool value)
    {
        if (isExpanded == value) return;
        isExpanded = value;
        if (value)
            foreach (var member in Members) VisibleMembers.Add(member);
        else
            VisibleMembers.Clear();
        PropertyChanged?.Invoke(this, new(nameof(Chevron)));
    }
    internal (string, string, string, bool, int) Layout => (id, title, usage, isExpanded, members.Length);
}

public sealed class ProfileItem(string name, bool isVless, string? amneziaKey, string? groupId) : INotifyPropertyChanged
{
    public string Name { get; } = name;
    internal string? AmneziaKey => amneziaKey;
    internal string? GroupId => groupId;
    public bool IsVless { get; } = isVless;
    public bool IsActive { get; private set; }
    public string Protocol { get; private set; } = string.Empty;
    internal bool CanStart => AmneziaKey is null || Protocol == "AmneziaWG";
    public string Latency { get; private set; } = string.Empty;
    public Brush? LatencyBrush { get; private set; }
    public Visibility ActiveVisibility => IsActive ? Visibility.Visible : Visibility.Collapsed;
    public Visibility LatencyVisibility => string.IsNullOrEmpty(Latency) ? Visibility.Collapsed : Visibility.Visible;

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void Update(bool active, string protocol, string latency, Brush? latencyBrush)
    {
        if (IsActive != active)
        {
            IsActive = active;
            Notify(nameof(ActiveVisibility));
        }

        if (Protocol != protocol)
        {
            Protocol = protocol;
            Notify(nameof(Protocol));
        }

        UpdateLatency(latency, latencyBrush);
    }

    internal void UpdateLatency(string latency, Brush? latencyBrush)
    {
        if (Latency != latency || LatencyBrush != latencyBrush)
        {
            Latency = latency;
            LatencyBrush = latencyBrush;
            Notify(nameof(Latency));
            Notify(nameof(LatencyBrush));
            Notify(nameof(LatencyVisibility));
        }
    }

    private void Notify(string property) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));

    public override string ToString() => $"{Name}, {Protocol}";
}
