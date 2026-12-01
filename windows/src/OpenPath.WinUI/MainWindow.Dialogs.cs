using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.Windows.Storage.Pickers;
using OpenPath.Core;
using Windows.ApplicationModel.DataTransfer;

namespace OpenPath.WinUI;

public sealed partial class MainWindow
{
    private ContentDialog CreateDialog(string title, FrameworkElement content, string primaryButtonText) =>
        new()
        {
            Title = title,
            Content = content,
            PrimaryButtonText = primaryButtonText,
            CloseButtonText = L("Cancel"),
            DefaultButton = ContentDialogButton.Primary
        };

    private async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog)
    {
        if (closing || activeDialog is not null)
        {
            return ContentDialogResult.None;
        }

        dialog.XamlRoot = Root.XamlRoot;
        dialog.RequestedTheme = Root.RequestedTheme;
        activeDialog = dialog;
        try
        {
            return await dialog.ShowAsync();
        }
        finally
        {
            activeDialog = null;
        }
    }

    private void UpdateProfileMenus()
    {
        AddProfileButton.Flyout = CreateProfileMenu(
            "AddSshConfig", () => EditSshProfileAsync(null),
            "AddVlessConfig", () => EditVlessProfileAsync(null));
        var importMenu = CreateProfileMenu(
            "ImportSshConfig", () => RunOperationAsync(ImportSshProfilesAsync),
            "VlessImport", ImportVlessLinkAsync);
        var awg = new MenuFlyoutItem { Text = "AmneziaWG (.conf / vpn://)" };
        awg.Click += async (_, _) => await RunActionAsync(ImportAmneziaAsync);
        importMenu.Items.Add(awg);
        ImportProfileButton.Flyout = importMenu;
    }

    private MenuFlyout CreateProfileMenu(
        string sshLabel, Func<Task> sshAction, string vlessLabel, Func<Task> vlessAction)
    {
        var ssh = new MenuFlyoutItem { Text = L(sshLabel) };
        ssh.Click += async (_, _) => await RunActionAsync(sshAction);
        var vless = new MenuFlyoutItem { Text = L(vlessLabel) };
        vless.Click += async (_, _) => await RunActionAsync(vlessAction);
        var menu = new MenuFlyout();
        menu.Items.Add(ssh);
        menu.Items.Add(vless);
        return menu;
    }

    private async void ProfileRowDoubleTapped(object sender, DoubleTappedRoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: ProfileItem profile } && CanConnectProfile(profile))
        {
            args.Handled = true;
            await TransitionConnectionAsync(profile);
        }
    }

    private void ProfileRowRightTapped(object sender, RightTappedRoutedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: ProfileItem profile } target)
        {
            return;
        }

        var menu = new MenuFlyout();
        AddCommand("Edit", Symbol.Edit, CanEditProfile(profile), () => RunActionAsync(() => EditProfileAsync(profile)));
        AddCommand("Connect", Symbol.Play, CanConnectProfile(profile), () => TransitionConnectionAsync(profile));
        AddCommand("Delete", Symbol.Delete, CanEditProfile(profile), () => RunActionAsync(() => DeleteProfileAsync(profile)));
        AddCommand("Ping", Symbol.Clock, !busy && !pinging && !closing, () => MeasureProfilesAsync([profile]));
        args.Handled = true;
        menu.ShowAt(target, args.GetPosition(target));

        void AddCommand(string key, Symbol symbol, bool enabled, Func<Task> action)
        {
            var item = new MenuFlyoutItem { Text = L(key), Icon = new SymbolIcon(symbol), IsEnabled = enabled };
            item.Click += async (_, _) => await action();
            menu.Items.Add(item);
        }
    }

    private Task EditProfileAsync(ProfileItem? item) => item switch
    {
        { IsVless: true } when CanEditProfile(item) => EditVlessProfileAsync(item),
        { IsVless: false } when CanEditProfile(item) => EditSshProfileAsync(item),
        _ => Task.CompletedTask
    };

    private async Task EditSshProfileAsync(ProfileItem? item)
    {
        var index = item is null ? -1 : profiles.Ssh.FindIndex(profile => SameName(profile.Name, item.Name));
        var existing = index < 0 ? new SshProfile { User = Environment.UserName } : profiles.Ssh[index];
        var form = new StackPanel { Spacing = 12 };
        var feedback = CreateDialogFeedback();
        var name = AddDialogTextBox(form, L("ProfileName"), existing.Name);
        var host = AddDialogTextBox(form, L("Host"), existing.Host);
        var user = AddDialogTextBox(form, L("User"), existing.User);
        var password = new PasswordBox { Header = L("Password") };
        form.Children.Add(password);
        var clearPassword = new CheckBox { Content = L("ClearSavedPassword") };
        if (!string.IsNullOrEmpty(existing.EncryptedPassword))
        {
            form.Children.Add(clearPassword);
        }

        var identity = AddDialogFileBox(form, L("PrivateKey"), existing.IdentityPath, feedback);
        var advanced = new StackPanel { Spacing = 12 };
        form.Children.Add(new Expander
        {
            Header = L("AdvancedSettings"),
            Content = advanced,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        });
        var sshPort = AddDialogTextBox(advanced, L("SshPort"), existing.SshPort.ToString());
        var localPort = AddDialogTextBox(advanced, L("LocalSocksPort"), existing.LocalPort.ToString());
        var executable = AddDialogFileBox(advanced, L("SshExecutable"), existing.SshPath, feedback, ".exe");
        var tun2socks = AddDialogFileBox(advanced, L("Tun2SocksExecutable"), existing.Tun2SocksPath, feedback, ".exe");
        var primaryInterface = AddDialogTextBox(advanced, L("PrimaryInterface"), existing.PrimaryInterface);
        var gateway = AddDialogTextBox(advanced, L("PrimaryGateway"), existing.PrimaryGateway);
        var tunName = AddDialogTextBox(advanced, L("TunName"), existing.TunName);
        var tunAddress = AddDialogTextBox(advanced, L("TunAddress"), existing.TunAddress);
        var dns = AddDialogTextBox(advanced, "DNS", existing.DnsServer);

        var edited = await ShowFormAsync(L(item is null ? "AddProfile" : "Edit"), form, feedback, L("Save"), () =>
        {
            var newName = DialogRequired(name);
            ValidateProfileName(newName, item, profiles.Ssh.Select(profile => profile.Name));
            var newHost = DialogRequired(host);
            var newUser = DialogRequired(user);
            var newSshPort = DialogPort(sshPort);
            var newLocalPort = DialogPort(localPort);
            var encryptedPassword = clearPassword.IsChecked == true
                ? null
                : string.IsNullOrEmpty(password.Password)
                    ? existing.EncryptedPassword
                    : ProfileStore.ProtectPassword(password.Password);
            return existing with
            {
                Name = newName,
                User = newUser,
                Host = newHost,
                SshPort = newSshPort,
                LocalPort = newLocalPort,
                EncryptedPassword = encryptedPassword,
                IdentityPath = DialogOptional(identity),
                SshPath = DialogOptional(executable),
                Tun2SocksPath = DialogOptional(tun2socks),
                PrimaryInterface = DialogOptional(primaryInterface),
                PrimaryGateway = DialogOptional(gateway),
                TunName = DialogOptional(tunName) ?? "wintun",
                TunAddress = DialogOptional(tunAddress) ?? "192.168.123.1",
                DnsServer = DialogOptional(dns) ?? "1.1.1.1"
            };
        });
        if (edited is null)
        {
            return;
        }

        if (index < 0)
        {
            profiles.Ssh.Add(edited);
        }
        else
        {
            profiles.Ssh[index] = edited;
            sshLatency.Remove(existing.Name);
        }

        CompleteProfileEdit(item, edited.Name, isVless: false);
    }

    private async Task EditVlessProfileAsync(ProfileItem? item)
    {
        var index = item is null ? -1 : profiles.Vless.FindIndex(profile => SameName(profile.Name, item.Name));
        var existing = index < 0 ? new VlessProfile(string.Empty, null, null) : profiles.Vless[index];
        var form = new StackPanel { Spacing = 12 };
        var feedback = CreateDialogFeedback();
        var name = AddDialogTextBox(form, L("ProfileName"), existing.Name);
        var originalSettings = ReadEditableVlessSettings(existing);
        var readSettings = originalSettings is null ? null : AddVlessSettingsEditor(form, originalSettings);
        if (index >= 0 && originalSettings is null)
        {
            form.Children.Add(new TextBlock { Text = L("VlessFieldsUnavailable"), TextWrapping = TextWrapping.Wrap });
        }

        var files = new StackPanel { Spacing = 12 };
        form.Children.Add(new Expander
        {
            Header = L("VlessFilesAndKey"),
            Content = files,
            IsExpanded = originalSettings is null,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        });
        var replacementKey = new PasswordBox
        {
            Header = L("ReplacementVlessKey"),
            PlaceholderText = "vless://…"
        };
        files.Children.Add(replacementKey);
        files.Children.Add(new TextBlock { Text = L("ReplacementVlessKeyHelp"), TextWrapping = TextWrapping.Wrap });
        var tun = AddDialogFileBox(files, L("TunConfig"), existing.TunConfigPath, feedback, ".json");
        var proxy = AddDialogFileBox(files, L("SystemProxyConfig"), existing.SystemProxyConfigPath, feedback, ".json");
        var port = AddDialogTextBox(files, L("LocalProxyPort"), existing.SystemProxyPort.ToString());
        var executable = AddDialogFileBox(files, L("SingBoxExecutable"), existing.SingBoxPath, feedback, ".exe");

        var revision = await ShowFormAsync(L(item is null ? "AddProfile" : "Edit"), form, feedback, L("Save"), () =>
        {
            var newName = DialogRequired(name);
            ValidateProfileName(newName, item, profiles.Vless.Select(profile => profile.Name));
            var localPort = DialogPort(port);
            var tunPath = DialogOptional(tun);
            var proxyPath = DialogOptional(proxy);
            var editedProfile = new VlessProfile(newName, tunPath, proxyPath, localPort, DialogOptional(executable));
            if (!string.IsNullOrWhiteSpace(replacementKey.Password))
            {
                var directory = Path.Combine(store.ConfigDirectory, "edited", Guid.NewGuid().ToString("N"));
                var generated = SingBoxProfileImporter.ImportVlessUriPair(replacementKey.Password, directory, localPort);
                return new VlessConfigRevision(editedProfile with
                {
                    TunConfigPath = generated.TunConfigPath,
                    SystemProxyConfigPath = generated.SystemProxyConfigPath
                }, [generated.TunConfigPath, generated.SystemProxyConfigPath]);
            }

            if (tunPath is null && proxyPath is null)
            {
                throw new ArgumentException(L("VlessConfigRequired"));
            }

            if (tunPath == existing.TunConfigPath && proxyPath == existing.SystemProxyConfigPath)
                editedProfile = editedProfile with { Subscription = existing.Subscription };
            return VlessConfigEditor.CreateRevision(editedProfile, originalSettings, readSettings?.Invoke(),
                index >= 0 && proxyPath is not null ? existing.SystemProxyPort : null);
        });
        if (revision is null)
        {
            return;
        }

        var edited = revision.Profile;
        var previousSelection = (profiles.SelectedSsh, profiles.SelectedVless, profiles.Mode);
        if (index < 0)
        {
            profiles.Vless.Add(edited);
        }
        else
        {
            profiles.Vless[index] = edited;
        }

        UpdateEditedProfileSelection(item, edited.Name, isVless: true);
        if (Save())
        {
            vlessLatency.Remove(existing.Name);
            InvalidateProtocolLabels();
            Refresh();
            HighlightProfile(isVless: true, edited.Name);
            return;
        }

        if (index < 0)
        {
            profiles.Vless.RemoveAt(profiles.Vless.Count - 1);
        }
        else
        {
            profiles.Vless[index] = existing;
        }

        (profiles.SelectedSsh, profiles.SelectedVless, profiles.Mode) = previousSelection;
        VlessConfigRevision.Discard(revision.Files);
    }

    private void ValidateProfileName(string name, ProfileItem? item, IEnumerable<string> names)
    {
        if (!SameName(name, item?.Name) && names.Any(existing => SameName(existing, name)))
        {
            throw new ArgumentException(string.Format(L("ProfileNameExists"), name));
        }
    }

    private void CompleteProfileEdit(ProfileItem? original, string name, bool isVless)
    {
        UpdateEditedProfileSelection(original, name, isVless);
        RefreshEditedProfiles(isVless, name);
    }

    private void UpdateEditedProfileSelection(ProfileItem? original, string name, bool isVless)
    {
        if (original?.IsActive == true || (selectedAmneziaKey is null && ActiveName is null))
        {
            SelectProfile(isVless, name);
        }
        else if (original is not null)
        {
            if (isVless && SameName(original.Name, profiles.SelectedVless))
            {
                profiles.SelectedVless = name;
            }
            else if (!isVless && SameName(original.Name, profiles.SelectedSsh))
            {
                profiles.SelectedSsh = name;
            }
        }

    }

    private bool RefreshEditedProfiles(bool isVless, string? highlightedName)
    {
        var saved = Save();
        Refresh();
        if (highlightedName is not null)
        {
            HighlightProfile(isVless, highlightedName);
        }

        return saved;
    }

    private async Task ImportVlessLinkAsync()
    {
        var form = new StackPanel { Spacing = 12 };
        var feedback = CreateDialogFeedback();
        form.Children.Add(new TextBlock { Text = L("VlessHelp"), TextWrapping = TextWrapping.Wrap });
        var link = AddDialogTextBox(form, L("VlessLink"));
        form.Children.Add(CreateDialogAction(L("ImportFromClipboard"), feedback, async () =>
        {
            var clipboard = Clipboard.GetContent();
            if (clipboard.Contains(StandardDataFormats.Text))
            {
                link.Text = await clipboard.GetTextAsync();
            }
        }));

        var value = await ShowFormAsync(L("VlessImport"), form, feedback, L("Import"), () => DialogRequired(link));
        if (value is not null)
        {
            if (Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http")
                await DownloadSubscriptionAsync(SubscriptionInfo.GetId(uri), uri.Host, value, refresh: false);
            else
                await RunOperationAsync(cancellation => ImportVlessProfilesAsync(value, cancellation));
        }
    }

    private async Task ImportSshProfilesAsync(CancellationToken cancellation)
    {
        var picker = new FileOpenPicker(AppWindow.Id) { Title = L("ImportSshConfig") };
        var sshDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
        if (Directory.Exists(sshDirectory))
        {
            picker.SuggestedStartFolder = sshDirectory;
        }

        var selected = await picker.PickSingleFileAsync();
        if (selected is null)
        {
            return;
        }

        var imported = await Task.Run(() => ProfileStore.ReadOpenSshConfig(selected.Path), cancellation);
        cancellation.ThrowIfCancellationRequested();
        if (imported.Count == 0)
        {
            Notify(L("NoSshProfilesFound"), InfoBarSeverity.Warning);
            return;
        }

        var activeSsh = connectionTask is not null && selectedAmneziaKey is null && !IsVless ? ActiveSsh : null;
        var candidates = imported.Where(p => !SameName(p.Name, activeSsh?.Name)).ToArray();
        foreach (var profile in candidates)
        {
            var index = profiles.Ssh.FindIndex(existing => SameName(existing.Name, profile.Name));
            if (index < 0)
            {
                profiles.Ssh.Add(profile);
            }
            else
            {
                var existing = profiles.Ssh[index];
                sshLatency.Remove(existing.Name);
                profiles.Ssh[index] = existing with
                {
                    Host = profile.Host,
                    User = profile.User,
                    SshPort = profile.SshPort,
                    IdentityPath = profile.IdentityPath ?? existing.IdentityPath
                };
            }
        }

        if (profiles.Ssh.All(profile => !SameName(profile.Name, profiles.SelectedSsh)))
        {
            profiles.SelectedSsh = imported[0].Name;
        }

        EnsureActiveProfile();
        if (RefreshEditedProfiles(false, candidates.FirstOrDefault()?.Name))
        {
            var message = string.Format(L("SshProfilesImported"), candidates.Length);
            if (candidates.Length != imported.Count)
                message += UiText.Language == UiLanguage.Russian ? " Активный профиль пропущен." : " Skipped the active profile.";
            Notify(message, InfoBarSeverity.Success);
        }
    }

    private readonly CancellationTokenSource subscriptionShutdown = new();
    private readonly Dictionary<string, Task> subscriptionDownloads = [];

    private async void CheckSubscriptionsOnStartup(object sender, RoutedEventArgs args)
    {
        Root.Loaded -= CheckSubscriptionsOnStartup;
        foreach (var saved in profiles.Subscriptions.Values.ToArray())
        {
            if (closing) break;
            try
            {
                await DownloadSubscriptionAsync(saved.Info.Id, saved.Info.Host,
                    ProfileStore.UnprotectPassword(saved.ProtectedUrl), refresh: true);
            }
            catch (Exception error) { ReportError(error); }
        }
    }

    private async Task DownloadSubscriptionAsync(string id, string host, string url, bool refresh, bool notify = false)
    {
        if (closing || subscriptionDownloads.ContainsKey(id)) return;
        var token = subscriptionShutdown.Token;
        var download = ImportVlessProfilesAsync(url, token, refresh, notify, backgroundDownload: true);
        subscriptionDownloads.Add(id, download);
        SetRefreshing(true);
        try { await download; }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { ReportError(new InvalidOperationException($"{host}: {error.Message}")); }
        finally
        {
            subscriptionDownloads.Remove(id);
            if (!closing) SetRefreshing(false);
        }

        void SetRefreshing(bool value)
        {
            var group = profileGroups.FirstOrDefault(g => g.Id == id);
            group?.SetRefreshing(value);
        }
    }

    private async void RefreshSubscriptionClicked(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: ProfileGroup group } || busy || transitioning || closing) return;
        await RunActionAsync(async () =>
        {
            string? url;
            if (profiles.Subscriptions.TryGetValue(group.Id, out var saved))
                url = ProfileStore.UnprotectPassword(saved.ProtectedUrl);
            else
            {
                var form = new StackPanel { Spacing = 8 };
                var input = AddDialogTextBox(form, L("VlessLink"));
                url = await ShowFormAsync(group.Title, form, CreateDialogFeedback(), L("Save"), () =>
                {
                    var value = DialogRequired(input);
                    if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") ||
                        SubscriptionInfo.GetId(uri) != group.Id)
                        throw new ArgumentException(UiText.Language == UiLanguage.Russian
                            ? "Введите исходную ссылку этой подписки." : "Enter the original URL for this subscription.");
                    return value;
                });
            }
            if (url is not null)
                await DownloadSubscriptionAsync(group.Id, group.Title, url, refresh: true, notify: true);
        });
    }

    private async Task ImportAmneziaAsync()
    {
        var form = new StackPanel { Spacing = 10 };
        if (AmneziaWgTunnel.FindEngine() is null)
            form.Children.Add(new HyperlinkButton
            {
                Content = UiText.Language == UiLanguage.Russian ? "Скачать AmneziaWG для Windows" : "Download AmneziaWG for Windows",
                NavigateUri = new Uri("https://github.com/amnezia-vpn/amneziawg-windows-client/releases/latest")
            });
        var field = AddDialogTextBox(form, "vpn:// / .conf");
        field.AcceptsReturn = true;
        var feedback = CreateDialogFeedback();
        var name = "AmneziaWG";
        form.Children.Add(CreateDialogAction(UiText.Language == UiLanguage.Russian ? "Открыть .conf" : "Open .conf", feedback, async () =>
        {
            var path = await PickDialogFileAsync("AmneziaWG", ".conf");
            if (path is null) return;
            if (new FileInfo(path).Length > AmneziaWgConfig.MaxBytes) throw new InvalidDataException("Configuration is too large.");
            field.Text = await File.ReadAllTextAsync(path);
            name = Path.GetFileNameWithoutExtension(path);
        }));
        var value = await ShowFormAsync("AmneziaWG", form, feedback, L("Import"), () =>
        {
            var input = DialogRequired(field);
            var config = AmneziaWgConfig.Parse(input, name);
            return input.StartsWith("vpn://", StringComparison.OrdinalIgnoreCase) ? input : $"# OpenPath-Name: {config.Name}\n{config.Config}";
        });
        if (value is null) return;
        if (profiles.LocalAmneziaKeys.Any(key => ProfileStore.UnprotectPassword(key) == value)) return;
        var previous = profiles.LocalAmneziaKeys;
        profiles.LocalAmneziaKeys = [.. previous, ProfileStore.ProtectPassword(value)];
        if (!Save()) profiles.LocalAmneziaKeys = previous;
        Refresh();
    }

    private void AmneziaProfilesClicked(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: ProfileGroup group } button) return;
        var menu = new MenuFlyout();
        for (var i = 0; i < group.Keys.Length; i++)
        {
            var key = group.Keys[i];
            var label = $"Amnezia {i + 1}";
            AmneziaWgConfig? config = null;
            string? problem = null;
            try { config = AmneziaWgConfig.Parse(ProfileStore.UnprotectPassword(key), label); }
            catch (Exception error) { problem = error.Message; }
            var item = new MenuFlyoutSubItem { Text = config?.Name ?? label };
            var connect = new MenuFlyoutItem { Text = L("Connect"), IsEnabled = connectionTask is null && !busy && !transitioning };
            connect.Click += async (_, _) => await RunActionAsync(() =>
            {
                if (config is null) throw new InvalidDataException(problem);
                StartAmnezia(config, key);
                return Task.CompletedTask;
            });
            item.Items.Add(connect);
            var copy = new MenuFlyoutItem { Text = UiText.Language == UiLanguage.Russian ? "Скопировать" : "Copy" };
            copy.Click += async (_, _) => await RunActionAsync(() =>
            {
                var data = new DataPackage();
                data.SetText(ProfileStore.UnprotectPassword(key));
                Clipboard.SetContent(data);
                return Task.CompletedTask;
            });
            item.Items.Add(copy);
            if (group.Id.Length == 0)
            {
                var remove = new MenuFlyoutItem { Text = L("Delete"), IsEnabled = connectionTask is null };
                remove.Click += (_, _) =>
                {
                    var previous = profiles.LocalAmneziaKeys;
                    profiles.LocalAmneziaKeys = previous.Where(entry => entry != key).ToArray();
                    if (!Save()) profiles.LocalAmneziaKeys = previous;
                    Refresh();
                };
                item.Items.Add(remove);
            }
            menu.Items.Add(item);
        }
        menu.ShowAt(button);
    }

    private void StartAmnezia(AmneziaWgConfig config, string key)
    {
        if (closing || busy || transitioning || connectionTask is not null) return;
        if (AmneziaWgTunnel.FindEngine() is null)
            throw new InvalidOperationException(UiText.Language == UiLanguage.Russian
                ? "Установите официальный AmneziaWG для Windows и повторите подключение."
                : "Install the official AmneziaWG for Windows and reconnect.");
        if (!Administrator) throw new InvalidOperationException(L("ElevationRequired"));
        var lifetime = new CancellationTokenSource();
        connectionCancellation = lifetime;
        selectedAmneziaKey = key;
        amneziaConnection = config.Name;
        amneziaReady = false;
        Notice.IsOpen = false;
        connectionTask = Task.Run(() => AmneziaWgTunnel.RunAsync(config, () => DispatcherQueue.TryEnqueue(() =>
        {
            if (connectionCancellation != lifetime || closing) return;
            amneziaReady = true;
            UpdateConnectionControls();
        }), lifetime.Token));
        _ = ObserveConnectionAsync(connectionTask, lifetime);
        Refresh();
    }

    private async Task ImportVlessProfilesAsync(string value, CancellationToken cancellation, bool refresh = false, bool notify = false, bool backgroundDownload = false)
    {
        const int port = 2080;
        var imported = await SingBoxProfileImporter.ImportLinkAsync(value, store.ConfigDirectory, port, cancellation);
        cancellation.ThrowIfCancellationRequested();
        // An editor or a connection switch can hold a reference into the old profile list.
        // Delay only the merge while that foreground operation owns it.
        while (backgroundDownload && (transitioning || activeDialog is not null || busy))
            await Task.Delay(100, cancellation);
        cancellation.ThrowIfCancellationRequested();
        var before = profiles.Vless;
        var previousSelection = profiles.SelectedVless;
        var previousMode = profiles.Mode;
        var current = imported.Subscription;
        var previous = current is null ? null : profiles.Subscriptions.GetValueOrDefault(current.Id);
        var owned = before.Where(p => p.Subscription?.Id == current?.Id).ToArray();
        var byPath = imported.Profiles.Select(pair => owned.FirstOrDefault(p =>
            SameName(p.TunConfigPath, pair.TunConfigPath) || SameName(p.SystemProxyConfigPath, pair.SystemProxyConfigPath))).ToArray();
        var unmatched = owned.Except(byPath.OfType<VlessProfile>()).ToList();
        var updated = new List<VlessProfile>();
        var reserved = before.Where(p => current is null || p.Subscription?.Id != current.Id || byPath.Contains(p))
            .Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < imported.Profiles.Count; i++)
        {
            var pair = imported.Profiles[i];
            var existing = byPath[i];
            if (current is not null && existing is null)
            {
                existing = unmatched.Find(p => SameName(p.ProviderName ?? p.Name, pair.Name));
                if (existing is not null) unmatched.Remove(existing);
            }
            var name = existing?.Name ?? pair.Name;
            if (existing is null || !byPath.Contains(existing))
            {
                var baseName = string.IsNullOrWhiteSpace(name) ? "VLESS" : name;
                name = baseName;
                for (var n = 2; !reserved.Add(name); n++) name = $"{baseName} ({n})";
            }
            updated.Add(new VlessProfile(name, pair.TunConfigPath, pair.SystemProxyConfigPath, port,
                existing?.SingBoxPath, current, pair.Name));
        }

        if (connectionTask is not null && selectedAmneziaKey is null && IsVless && current is not null && ActiveVless is { } active &&
            active.Subscription?.Id == current.Id && !updated.Any(p => SameName(p.Name, active.Name) &&
                SameName(p.TunConfigPath, active.TunConfigPath) && SameName(p.SystemProxyConfigPath, active.SystemProxyConfigPath)))
            throw new InvalidOperationException(UiText.Language == UiLanguage.Russian
                ? "Провайдер изменил активный сервер. Отключитесь и обновите подписку." :
                "The provider changed the active server. Disconnect and refresh the subscription.");

        if (current is not null)
        {
            var keys = previous?.ProtectedAmneziaKeys;
            if (keys is null || !keys.Select(ProfileStore.UnprotectPassword).SequenceEqual(imported.AmneziaKeys))
                keys = imported.AmneziaKeys.Select(ProfileStore.ProtectPassword).ToArray();
            profiles.Subscriptions[current.Id] = new SavedSubscription(current,
                previous?.ProtectedUrl ?? ProfileStore.ProtectPassword(value.Trim()), keys);
        }
        profiles.Vless = before.Where(p => current is null ? !byPath.Contains(p) : p.Subscription?.Id != current.Id)
            .Concat(updated).ToList();
        var firstName = updated.FirstOrDefault()?.Name;
        if (profiles.Vless.All(p => !SameName(p.Name, profiles.SelectedVless)))
            profiles.SelectedVless = firstName ?? profiles.Vless.FirstOrDefault()?.Name;
        EnsureActiveProfile();
        if (!Save())
        {
            profiles.Vless = before;
            profiles.SelectedVless = previousSelection;
            profiles.Mode = previousMode;
            if (current is not null)
            {
                if (previous is null) profiles.Subscriptions.Remove(current.Id);
                else profiles.Subscriptions[current.Id] = previous;
            }
            return;
        }
        foreach (var profile in updated.Where(p => !owned.Any(old => old.Name == p.Name && old.TunConfigPath == p.TunConfigPath)))
            vlessLatency.Remove(profile.Name);
        InvalidateProtocolLabels();
        Refresh();
        if (!refresh && firstName is not null) HighlightProfile(true, firstName);
        if (!refresh || notify)
            Notify(string.Format(L("VlessImportComplete"), updated.Count + imported.AmneziaKeys.Count, imported.SkippedEntries), InfoBarSeverity.Success);
    }

    private async Task DeleteProfileAsync(ProfileItem? item)
    {
        if (item is null || !CanEditProfile(item))
        {
            return;
        }

        var content = new TextBlock
        {
            Text = string.Format(L(item.IsVless ? "DeleteVlessQuestion" : "DeleteSshQuestion"), item.Name),
            TextWrapping = TextWrapping.Wrap
        };
        var dialog = CreateDialog(L(item.IsVless ? "DeleteVlessConfig" : "DeleteSshConfig"), content, L("Delete"));
        dialog.DefaultButton = ContentDialogButton.Close;
        if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary || !CanEditProfile(item))
        {
            return;
        }

        if (item.IsVless)
        {
            profiles.Vless.RemoveAll(profile => SameName(profile.Name, item.Name));
            vlessLatency.Remove(item.Name);
            InvalidateProtocolLabels();
            if (SameName(item.Name, profiles.SelectedVless))
            {
                profiles.SelectedVless = null;
            }
        }
        else
        {
            profiles.Ssh.RemoveAll(profile => SameName(profile.Name, item.Name));
            sshLatency.Remove(item.Name);
            if (SameName(item.Name, profiles.SelectedSsh))
            {
                profiles.SelectedSsh = null;
            }
        }

        EnsureActiveProfile();
        RefreshEditedProfiles(IsVless, ActiveName);
    }

    private async Task EditExclusionsAsync()
    {
        var form = new StackPanel { Spacing = 12 };
        var feedback = CreateDialogFeedback();
        var tabs = new Pivot();
        form.Children.Add(tabs);
        StackPanel AddTab(string label)
        {
            var panel = new StackPanel { Spacing = 10 };
            tabs.Items.Add(new PivotItem { Header = L(label), Content = panel });
            return panel;
        }

        var presets = AddTab("Presets");
        var switches = new Dictionary<string, ToggleSwitch>();
        foreach (var id in SingBoxConfigDirectRules.PresetIds)
        {
            var toggle = new ToggleSwitch { Header = L($"ExclusionPreset_{id}") };
            switches.Add(id, toggle);
            presets.Children.Add(toggle);
            presets.Children.Add(CreatePresetPreview(id, feedback));
        }

        var networkPanel = AddTab("Addresses");
        var appsPanel = AddTab("Applications");
        var network = new RuleListEditor(networkPanel, feedback, applications: false);
        var processes = new RuleListEditor(appsPanel, feedback, applications: true);

        void SetEditors(IEnumerable<SingBoxDirectRule> rules)
        {
            foreach (var (id, toggle) in switches)
                toggle.IsOn = rules.Contains(new SingBoxDirectRule("preset", id));

            network.Replace(rules.Where(rule => rule.Type is not ("process_name" or "preset")));
            processes.Replace(rules.Where(rule => rule.Type == "process_name"));
        }

        IReadOnlyList<SingBoxDirectRule> ReadEditors() => SingBoxConfigDirectRules.Normalize(
            network.Read().Concat(processes.Read())
                .Concat(switches.Where(pair => pair.Value.IsOn).Select(pair => new SingBoxDirectRule("preset", pair.Key))));

        SetEditors(profiles.DirectRules);
        appsPanel.Children.Add(CreateDialogAction(L("BrowseExe"), feedback, async () =>
        {
            var picker = new FileOpenPicker(AppWindow.Id);
            picker.FileTypeFilter.Add(".exe");
            var files = await picker.PickMultipleFilesAsync();
            processes.AddApplications(files.Select(file => Path.GetFileName(file.Path)));
        }));

        var fileActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        fileActions.Children.Add(CreateDialogAction(L("ImportExclusions"), feedback, async () =>
        {
            var path = await PickDialogFileAsync(L("ImportExclusions"), ".json");
            if (path is not null)
            {
                SetEditors(SingBoxConfigDirectRules.Import(path));
            }
        }));
        fileActions.Children.Add(CreateDialogAction(L("ExportExclusions"), feedback, async () =>
        {
            var rules = ReadEditors();
            var picker = new FileSavePicker(AppWindow.Id)
            {
                Title = L("ExportExclusions"),
                SuggestedFileName = "ssh-env-exclusions"
            };
            picker.FileTypeChoices.Add("JSON", new[] { ".json" });
            var selected = await picker.PickSaveFileAsync();
            if (selected is not null)
            {
                SingBoxConfigDirectRules.Export(selected.Path, rules);
            }
        }));
        form.Children.Add(fileActions);

        var updated = await ShowFormAsync(L("TunExclusions"), form, feedback, L("SaveExclusions"), ReadEditors, wide: true);
        if (updated is not null)
        {
            profiles.DirectRules = updated.ToList();
            Save();
        }
    }

    private async Task EditFragmentationAsync()
    {
        var form = new StackPanel { Spacing = 12 };
        var feedback = CreateDialogFeedback();
        form.Children.Add(new TextBlock { Text = L("FragmentationHelp"), TextWrapping = TextWrapping.Wrap });

        var current = profiles.TlsFragmentation;
        var mode = new ComboBox
        {
            Header = L("FragmentationMode"),
            Items = { L("FragmentationOff"), L("FragmentationRecords"), L("FragmentationTcp") },
            SelectedIndex = current is null ? 0 : current.FragmentTcp ? 2 : 1
        };
        form.Children.Add(mode);

        var domains = AddDialogTextBox(form, L("FragmentationDomains"),
            current is null ? null : string.Join(Environment.NewLine, current.Domains.Select(SingBoxConfigDirectRules.Format)));
        domains.AcceptsReturn = true;
        domains.Height = 96;
        domains.PlaceholderText = "example.com";
        var delay = AddDialogTextBox(form, L("FragmentationDelay"), current?.FallbackDelayMilliseconds?.ToString());
        delay.PlaceholderText = "500";

        void UpdateFields()
        {
            domains.IsEnabled = mode.SelectedIndex > 0;
            delay.IsEnabled = mode.SelectedIndex == 2;
        }

        mode.SelectionChanged += (_, _) => UpdateFields();
        UpdateFields();
        var updated = await ShowFormAsync(L("FragmentationTitle"), form, feedback, L("Save"), () =>
        {
            if (mode.SelectedIndex <= 0)
            {
                return new FragmentationDraft(null);
            }

            var rules = SingBoxConfigDirectRules.ParseTlsFragmentDomains(domains.Text);
            var fragmentTcp = mode.SelectedIndex == 2;
            int? fallback = null;
            if (fragmentTcp && DialogOptional(delay) is { } text)
            {
                if (!int.TryParse(text, out var milliseconds) || milliseconds <= 0)
                {
                    throw new ArgumentException(L("FragmentationDelayInvalid"));
                }

                fallback = milliseconds;
            }

            return new FragmentationDraft(new SingBoxTlsFragmentOptions(rules, fragmentTcp, fallback));
        });
        if (updated is not null)
        {
            profiles.TlsFragmentation = updated.Options;
            Save();
            UpdateFragmentationStatus();
        }
    }

    private void UpdateFragmentationStatus()
    {
        var options = profiles.TlsFragmentation;
        FragmentationStatus.Text = options is null
            ? L("FragmentationOff")
            : string.Format(L("FragmentationEnabled"), L(options.FragmentTcp ? "FragmentationTcp" : "FragmentationRecords"),
                options.Domains.Count);
    }

    private sealed record FragmentationDraft(SingBoxTlsFragmentOptions? Options);

    private async Task<T?> ShowFormAsync<T>(
        string title, StackPanel form, InfoBar feedback, string primaryButtonText, Func<T> validate, bool wide = false) where T : class
    {
        var scroll = new ScrollViewer
        {
            Content = form,
            MaxHeight = wide ? Math.Max(220, Root.ActualHeight - 190) : 390,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        var content = new Grid
        {
            RowDefinitions =
            {
                new RowDefinition { Height = GridLength.Auto },
                new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }
            },
            Children = { feedback, scroll }
        };
        Grid.SetRow(scroll, 1);
        var dialog = CreateDialog(title, content, primaryButtonText);
        if (wide)
        {
            dialog.Resources["ContentDialogMaxWidth"] = 820d;
            content.Width = Math.Clamp(Root.ActualWidth - 108, 220, 750);
            dialog.DefaultButton = ContentDialogButton.None;
        }
        T? value = null;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            try
            {
                value = validate();
            }
            catch (Exception exception)
            {
                args.Cancel = true;
                SetDialogError(feedback, exception);
            }
        };

        var result = await ShowDialogAsync(dialog);
        return result == ContentDialogResult.Primary && !closing ? value : null;
    }

    private static InfoBar CreateDialogFeedback() => new()
    {
        Severity = InfoBarSeverity.Error,
        IsClosable = false,
        Visibility = Visibility.Collapsed,
        Margin = new Thickness(0, 0, 0, 10)
    };

    private static void SetDialogError(InfoBar feedback, Exception exception)
    {
        feedback.Message = exception.Message;
        feedback.Visibility = Visibility.Visible;
        feedback.IsOpen = true;
    }

    private static Button CreateDialogAction(string label, InfoBar feedback, Func<Task> action)
    {
        var button = new Button { Content = label };
        button.Click += async (_, _) =>
        {
            button.IsEnabled = false;
            try
            {
                feedback.IsOpen = false;
                feedback.Visibility = Visibility.Collapsed;
                await action();
            }
            catch (Exception exception)
            {
                SetDialogError(feedback, exception);
            }
            finally
            {
                button.IsEnabled = true;
            }
        };
        return button;
    }

    private static TextBox AddDialogTextBox(Panel parent, string label, string? value = null)
    {
        var box = new TextBox { Header = label, Text = value ?? string.Empty };
        parent.Children.Add(box);
        return box;
    }

    private TextBox AddDialogFileBox(Panel parent, string label, string? path, InfoBar feedback, string? extension = null)
    {
        var row = new Grid
        {
            ColumnSpacing = 8,
            ColumnDefinitions =
            {
                new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) },
                new ColumnDefinition { Width = GridLength.Auto }
            }
        };
        var box = AddDialogTextBox(row, label, path);
        var browse = CreateDialogAction(L("Browse"), feedback, async () =>
        {
            var selected = await PickDialogFileAsync(label, extension);
            if (selected is not null)
            {
                box.Text = selected;
            }
        });
        AutomationProperties.SetName(browse, $"{L("Browse")} · {label}");
        browse.VerticalAlignment = VerticalAlignment.Bottom;
        Grid.SetColumn(browse, 1);
        row.Children.Add(browse);
        parent.Children.Add(row);
        return box;
    }

    private async Task<string?> PickDialogFileAsync(string label, string? extension)
    {
        var picker = new FileOpenPicker(AppWindow.Id) { Title = label };
        if (extension is not null)
        {
            picker.FileTypeFilter.Add(extension);
        }

        return (await picker.PickSingleFileAsync())?.Path;
    }

    private static string? DialogOptional(TextBox box) =>
        string.IsNullOrWhiteSpace(box.Text) ? null : box.Text.Trim();

    private static string DialogRequired(TextBox box) => DialogOptional(box)
        ?? throw new ArgumentException(string.Format(L("ProfileFieldRequired"), box.Header));

    private static int DialogPort(TextBox box)
    {
        if (int.TryParse(box.Text, out var port) && port is >= 1 and <= 65535)
        {
            return port;
        }

        throw new ArgumentException(string.Format(L("ProfilePortInvalid"), box.Header));
    }
}
