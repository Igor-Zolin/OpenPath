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
    private const double ProfileFormMaxWidth = 640;
    private const double ProfileFormMaxHeight = 680;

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
        if (profile.AmneziaKey is { } key)
        {
            var copy = new MenuFlyoutItem { Text = UiText.Language == UiLanguage.Russian ? "Скопировать" : "Copy", Icon = new SymbolIcon(Symbol.Copy) };
            copy.Click += async (_, _) => await RunActionAsync(() =>
            {
                var data = new DataPackage();
                data.SetText(ProfileStore.UnprotectPassword(key));
                Clipboard.SetContent(data);
                return Task.CompletedTask;
            });
            menu.Items.Add(copy);
        }
        else AddCommand("Edit", Symbol.Edit, CanEditProfile(profile), () => RunActionAsync(() => EditProfileAsync(profile)));
        AddCommand("Connect", Symbol.Play, CanConnectProfile(profile), () => TransitionConnectionAsync(profile));
        AddCommand("Delete", Symbol.Delete, CanDeleteProfile(profile), () => RunActionAsync(() => DeleteProfileAsync(profile)));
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
        { IsVless: true } when CanEditProfile(item) => ShowProfileEditorAsync(item, BuildVlessForm),
        { IsVless: false } when CanEditProfile(item) => ShowProfileEditorAsync(item, BuildSshForm),
        _ => Task.CompletedTask
    };

    private ProfileForm BuildSshForm(ProfileItem? item, InfoBar feedback)
    {
        var index = item is null ? -1 : profiles.Ssh.FindIndex(profile => SameName(profile.Name, item.Name));
        var existing = index < 0 ? new SshProfile { User = Environment.UserName } : profiles.Ssh[index];
        var form = new StackPanel { Spacing = 12 };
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
        var detectedTun2Socks = dependencies.Check().Tun2SocksPath;
        var tun2socks = AddDialogFileBox(advanced, L("Tun2SocksExecutable"), existing.Tun2SocksPath, feedback, ".exe", detectedTun2Socks);
        IReadOnlyList<Ipv4Adapter> adapters = [];
        var gatewayDraft = new GatewayDraft(existing.PrimaryGateway);
        var interfaceMenu = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight };
        var chooseInterface = new DropDownButton { Content = L("ChooseInterface"), Flyout = interfaceMenu };
        AutomationProperties.SetName(chooseInterface, $"{L("ChooseInterface")} · {L("PrimaryInterface")}");
        var primaryInterface = AddDialogTextBox(advanced, L("PrimaryInterface"), existing.PrimaryInterface, _ => chooseInterface);
        var gateway = AddDialogTextBox(advanced, L("PrimaryGateway"), gatewayDraft.Gateway);
        var gatewayNote = AddDialogNote(advanced, string.Empty);
        var tunName = AddDialogTextBox(advanced, L("TunName"), existing.TunName);
        var tunAddress = AddDialogTextBox(advanced, L("TunAddress"), existing.TunAddress);
        var dns = AddDialogTextBox(advanced, "DNS", existing.DnsServer);

        FillInterfaceMenu();
        gatewayDraft.InterfaceEdited(adapters, existing.PrimaryInterface);
        ShowGateway();
        interfaceMenu.Opening += (_, _) => FillInterfaceMenu();
        primaryInterface.TextChanged += (_, _) =>
        {
            gatewayDraft.InterfaceEdited(adapters, primaryInterface.Text);
            ShowGateway();
        };
        gateway.TextChanged += (_, _) =>
        {
            gatewayDraft.Edit(gateway.Text);
            ShowGateway();
        };

        return ProfileForm.Create(form, Validate, Apply);

        void FillInterfaceMenu()
        {
            adapters = ReadPrimaryAdapters(tunName.Text);
            var automatic = PrimaryNetwork.FindPrimary(adapters) is { } primary
                ? $"{L("InterfaceAutomatic")} · {primary.Name}"
                : L("InterfaceAutomatic");
            var selected = DialogOptional(primaryInterface);
            primaryInterface.PlaceholderText = automatic;
            interfaceMenu.Items.Clear();
            AddInterfaceChoice(automatic, null, selected is null);
            interfaceMenu.Items.Add(new MenuFlyoutSeparator());
            foreach (var adapter in adapters)
            {
                var choice = AddInterfaceChoice($"{adapter.Name} · {adapter.Gateway?.ToString() ?? L("InterfaceNoGateway")}",
                    adapter.Name, SameName(adapter.Name, selected));
                ToolTipService.SetToolTip(choice, adapter.Description);
            }

            if (adapters.Count == 0)
            {
                interfaceMenu.Items.Add(new MenuFlyoutItem { Text = L("InterfaceNoneFound"), IsEnabled = false });
            }
        }

        ToggleMenuFlyoutItem AddInterfaceChoice(string text, string? interfaceName, bool selected)
        {
            var choice = new ToggleMenuFlyoutItem { Text = text, IsChecked = selected };
            choice.Click += (_, _) =>
            {
                // Choosing an interface is an explicit switch, so its gateway replaces a pinned one.
                gatewayDraft.InterfaceChosen(adapters, interfaceName);
                primaryInterface.Text = interfaceName ?? string.Empty;
                ShowGateway();
            };
            interfaceMenu.Items.Add(choice);
            return choice;
        }

        void ShowGateway()
        {
            if (gateway.Text.Trim() != gatewayDraft.Gateway)
            {
                gateway.Text = gatewayDraft.Gateway;
            }

            var selected = DialogOptional(primaryInterface);
            gatewayNote.Text = gatewayDraft.IsPinned ? L("GatewayPinned")
                : gatewayDraft.Gateway.Length > 0 ? L("GatewayAuto")
                : selected is null ? L("GatewayNoAdapter")
                : string.Format(L("GatewayMissing"), selected);
            AutomationProperties.SetHelpText(gateway, gatewayNote.Text);
        }

        SshProfile Validate()
        {
            gatewayDraft.Edit(gateway.Text);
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
                Tun2SocksPath = DialogPath(tun2socks, existing.Tun2SocksPath, detectedTun2Socks),
                PrimaryInterface = DialogOptional(primaryInterface),
                PrimaryGateway = gatewayDraft.Pinned,
                TunName = DialogOptional(tunName) ?? "wintun",
                TunAddress = DialogOptional(tunAddress) ?? "192.168.123.1",
                DnsServer = DialogOptional(dns) ?? "1.1.1.1"
            };
        }

        void Apply(SshProfile edited)
        {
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
    }

    private ProfileForm BuildVlessForm(ProfileItem? item, InfoBar feedback)
    {
        var index = item is null ? -1 : profiles.Vless.FindIndex(profile => SameName(profile.Name, item.Name));
        var existing = index < 0 ? new VlessProfile(string.Empty, null, null) : profiles.Vless[index];
        var form = new StackPanel { Spacing = 12 };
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
        var detectedSingBox = dependencies.Check().SingBoxPath;
        var executable = AddDialogFileBox(files, L("SingBoxExecutable"), existing.SingBoxPath, feedback, ".exe", detectedSingBox);

        return ProfileForm.Create(form, Validate, Apply);

        VlessConfigRevision Validate()
        {
            var newName = DialogRequired(name);
            ValidateProfileName(newName, item, profiles.Vless.Select(profile => profile.Name));
            var localPort = DialogPort(port);
            var tunPath = DialogOptional(tun);
            var proxyPath = DialogOptional(proxy);
            var editedProfile = new VlessProfile(newName, tunPath, proxyPath, localPort,
                DialogPath(executable, existing.SingBoxPath, detectedSingBox));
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
        }

        void Apply(VlessConfigRevision revision)
        {
            var edited = revision.Profile;
            var previousSelection = (profiles.SelectedSsh, profiles.SelectedVless, profiles.Mode);
            var previousRoutingRules = profiles.RoutingRules;
            if (index < 0)
            {
                profiles.Vless.Add(edited);
            }
            else
            {
                profiles.Vless[index] = edited;
                RetargetRoutingRules(existing.Name, edited.Name);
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
            profiles.RoutingRules = previousRoutingRules;
            VlessConfigRevision.Discard(revision.Files);
        }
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

    private ProfileForm BuildLinkForm(InfoBar feedback)
    {
        var form = new StackPanel { Spacing = 12 };
        form.Children.Add(new TextBlock { Text = L("VlessHelp"), TextWrapping = TextWrapping.Wrap });
        var link = AddDialogTextBox(form, L("VlessLink"));
        return new ProfileForm(form, () =>
        {
            var value = DialogRequired(link);
            return () => ImportLinkAsync(value);
        });

    }

    private Task ImportLinkAsync(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http"
            ? DownloadSubscriptionAsync(SubscriptionInfo.GetId(uri), uri.Host, value, refresh: false)
            : RunOperationAsync(cancellation => ImportVlessProfilesAsync(value, cancellation));

    private async Task ImportSshProfilesAsync(string path, CancellationToken cancellation)
    {
        var imported = await Task.Run(() => ProfileStore.ReadOpenSshConfig(path), cancellation);
        cancellation.ThrowIfCancellationRequested();
        ApplySshImport(imported);
    }

    private void ApplySshImport(IReadOnlyList<SshProfile> imported)
    {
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
    private readonly HashSet<string> deletedSubscriptionIds = new(StringComparer.Ordinal);

    private async void CheckSubscriptionsOnStartup(object sender, RoutedEventArgs args)
    {
        Root.Loaded -= CheckSubscriptionsOnStartup;
        foreach (var batch in profiles.Subscriptions.Values.ToArray().Chunk(MaxConcurrentBackgroundJobs))
        {
            if (closing) break;
            var previousRefresh = Task.CompletedTask;
            foreach (var saved in batch)
            {
                previousRefresh = RefreshSavedAsync(saved, previousRefresh);
            }

            await previousRefresh;
        }

        async Task RefreshSavedAsync(SavedSubscription saved, Task previousRefresh)
        {
            try
            {
                await DownloadSubscriptionAsync(saved.Info.Id, saved.Info.Host,
                    ProfileStore.UnprotectPassword(saved.ProtectedUrl), refresh: true, previousRefresh: previousRefresh);
            }
            catch (Exception error) { ReportError(error); }
            finally { await previousRefresh; }
        }
    }

    private async Task DownloadSubscriptionAsync(string id, string host, string url, bool refresh, bool notify = false, Task? previousRefresh = null)
    {
        if (closing || subscriptionDownloads.ContainsKey(id)) return;
        var token = subscriptionShutdown.Token;
        var download = ImportVlessProfilesAsync(url, token, refresh, notify, backgroundDownload: true, previousRefresh: previousRefresh);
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

    private void SubscriptionActionsClicked(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: ProfileGroup group } target || group.Id.Length == 0)
        {
            return;
        }

        var menu = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight };
        var balance = new MenuFlyoutItem
        {
            Text = L("RoundBalance"),
            Icon = new SymbolIcon(Symbol.Switch),
            IsEnabled = CanBalanceSubscription(group)
        };
        balance.Click += async (_, _) => await RunActionAsync(() => ConnectBalancedAsync(group));
        menu.Items.Add(balance);
        menu.Items.Add(new MenuFlyoutSeparator());
        var delete = new MenuFlyoutItem
        {
            Text = L("DeleteSubscription"),
            Icon = new SymbolIcon(Symbol.Delete),
            IsEnabled = CanDeleteSubscription(group)
        };
        delete.Click += async (_, _) => await RunActionAsync(() => DeleteSubscriptionAsync(group));
        menu.Items.Add(delete);
        menu.ShowAt(target);
    }

    private VlessProfile[] BalanceCandidates(string subscriptionId) => profiles.Vless
        .Where(profile => string.Equals(profile.Subscription?.Id, subscriptionId, StringComparison.Ordinal) &&
            (ExistingFile(profile.TunConfigPath) is not null || ExistingFile(profile.SystemProxyConfigPath) is not null))
        .ToArray();

    private bool CanBalanceSubscription(ProfileGroup group) =>
        !busy && !transitioning && !closing && activeDialog is null && BalanceCandidates(group.Id).Length >= 2;

    private async Task ConnectBalancedAsync(ProfileGroup group)
    {
        if (busy || transitioning || closing)
        {
            return;
        }

        var candidates = BalanceCandidates(group.Id);
        var distinct = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in candidates
            .Select(profile => ExistingFile(profile.TunConfigPath) ?? ExistingFile(profile.SystemProxyConfigPath))
            .OfType<string>())
        {
            if (SingBoxBalancer.ReadPeerOutbound(path) is { } peer)
            {
                distinct.Add(peer.Key);
            }
        }

        if (distinct.Count < 2)
        {
            Notify(L("BalanceNeedsServers"), InfoBarSeverity.Warning);
            return;
        }

        var anchor = connectionTask is null
            ? candidates.FirstOrDefault(profile => SameName(profile.Name, profiles.SelectedVless)) ?? candidates[0]
            : candidates.FirstOrDefault(profile => !SameName(profile.Name, ActiveVless?.Name)) ?? candidates[0];
        var item = profileRows.FirstOrDefault(row => row.AmneziaKey is null && row.IsVless &&
            string.Equals(row.GroupId, group.Id, StringComparison.Ordinal) && SameName(row.Name, anchor.Name));
        if (item is null || !CanConnectProfile(item))
        {
            return;
        }

        await TransitionConnectionAsync(item, balanced: true);
    }

    private bool CanDeleteSubscription(ProfileGroup group) =>
        !busy && !transitioning && !closing && !SubscriptionHostsConnection(group.Id);

    private bool SubscriptionHostsConnection(string id)
    {
        if (connectionTask is null)
        {
            return false;
        }

        if (selectedAmneziaKey is { } key)
        {
            return profiles.Subscriptions.TryGetValue(id, out var saved) && saved.ProtectedAmneziaKeys.Contains(key);
        }

        return IsVless && string.Equals(ActiveVless?.Subscription?.Id, id, StringComparison.Ordinal);
    }

    private async Task DeleteSubscriptionAsync(ProfileGroup group)
    {
        var id = group.Id;
        if (id.Length == 0 || closing || busy || transitioning)
        {
            return;
        }

        var content = new TextBlock
        {
            Text = string.Format(L("DeleteSubscriptionQuestion"), group.Title),
            TextWrapping = TextWrapping.Wrap
        };
        var dialog = CreateDialog(L("DeleteSubscription"), content, L("Delete"));
        dialog.DefaultButton = ContentDialogButton.Close;
        if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary || busy || transitioning || closing)
        {
            return;
        }

        if (SubscriptionHostsConnection(id))
        {
            Notify(L("SubscriptionInUse"), InfoBarSeverity.Warning);
            return;
        }

        deletedSubscriptionIds.Add(id);
        var saved = profiles.Subscriptions.GetValueOrDefault(id);
        var before = profiles.Vless;
        var previousSelection = (profiles.SelectedSsh, profiles.SelectedVless, profiles.SelectedAmneziaKey, profiles.Mode);
        var removed = before.Where(profile => profile.Subscription?.Id == id).ToArray();
        profiles.Subscriptions.Remove(id);
        profiles.Vless = before.Where(profile => profile.Subscription?.Id != id).ToList();
        foreach (var profile in removed)
        {
            vlessLatency.Remove(profile.Name);
        }

        if (saved is not null && profiles.SelectedAmneziaKey is { } key && saved.ProtectedAmneziaKeys.Contains(key))
        {
            selectedAmneziaKey = null;
        }

        collapsedGroups.Remove(id);
        EnsureActiveProfile();
        InvalidateProtocolLabels();
        if (Save())
        {
            Refresh();
            Notify(string.Format(L("SubscriptionDeleted"), group.Title), InfoBarSeverity.Success);
            return;
        }

        profiles.Vless = before;
        (profiles.SelectedSsh, profiles.SelectedVless, profiles.SelectedAmneziaKey, profiles.Mode) = previousSelection;
        if (saved is not null)
        {
            profiles.Subscriptions[id] = saved;
        }

        deletedSubscriptionIds.Remove(id);
    }

    private ProfileForm BuildAmneziaForm(InfoBar feedback)
    {
        var form = new StackPanel { Spacing = 10 };
        var field = AddDialogTextBox(form, "vpn:// / .conf");
        field.AcceptsReturn = true;
        var name = "AmneziaWG";
        form.Children.Add(CreateDialogAction(UiText.Language == UiLanguage.Russian ? "Открыть .conf" : "Open .conf", feedback, async () =>
        {
            var path = await PickDialogFileAsync("AmneziaWG", ".conf");
            if (path is null) return;
            if (new FileInfo(path).Length > AmneziaWgConfig.MaxBytes) throw new InvalidDataException("Configuration is too large.");
            field.Text = await File.ReadAllTextAsync(path);
            name = Path.GetFileNameWithoutExtension(path);
        }));
        return ProfileForm.Create(form, () => ValidateAmneziaInput(DialogRequired(field), name), AddAmneziaProfile);
    }

    private static string ValidateAmneziaInput(string input, string name)
    {
        var config = AmneziaWgConfig.Parse(input, name);
        return input.StartsWith("vpn://", StringComparison.OrdinalIgnoreCase) ? input : $"# OpenPath-Name: {config.Name}\n{config.Config}";
    }

    private void AddAmneziaProfile(string value)
    {
        if (profiles.LocalAmneziaKeys.Any(key => ProfileStore.UnprotectPassword(key) == value)) return;
        var previous = profiles.LocalAmneziaKeys;
        profiles.LocalAmneziaKeys = [.. previous, ProfileStore.ProtectPassword(value)];
        EnsureActiveProfile();
        if (!Save()) profiles.LocalAmneziaKeys = previous;
        Refresh();
    }

    private async Task ImportVlessProfilesAsync(string value, CancellationToken cancellation, bool refresh = false, bool notify = false,
        bool backgroundDownload = false, Task? previousRefresh = null)
    {
        const int port = 2080;
        var imported = await SingBoxProfileImporter.ImportLinkAsync(value, store.ConfigDirectory, port, cancellation);
        if (previousRefresh is not null) await previousRefresh.WaitAsync(cancellation);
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
        if (current is not null && backgroundDownload && deletedSubscriptionIds.Contains(current.Id))
        {
            // The subscription was deleted while this download was in flight.
            return;
        }

        if (current is not null && !backgroundDownload)
        {
            deletedSubscriptionIds.Remove(current.Id);
        }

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
            var existing = (previous?.ProtectedAmneziaKeys ?? []).ToLookup(ProfileStore.UnprotectPassword, StringComparer.Ordinal);
            var keys = imported.AmneziaKeys.Select(raw => existing[raw].FirstOrDefault() ?? ProfileStore.ProtectPassword(raw)).ToArray();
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
        if (item is null || !CanDeleteProfile(item))
        {
            return;
        }

        var content = new TextBlock
        {
            Text = item.AmneziaKey is not null ? item.Name : string.Format(L(item.IsVless ? "DeleteVlessQuestion" : "DeleteSshQuestion"), item.Name),
            TextWrapping = TextWrapping.Wrap
        };
        var dialog = CreateDialog(item.AmneziaKey is not null ? L("Delete") : L(item.IsVless ? "DeleteVlessConfig" : "DeleteSshConfig"), content, L("Delete"));
        dialog.DefaultButton = ContentDialogButton.Close;
        if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary || !CanDeleteProfile(item))
        {
            return;
        }

        if (item.AmneziaKey is { } key)
        {
            var previous = profiles.LocalAmneziaKeys;
            profiles.LocalAmneziaKeys = previous.Where(entry => entry != key).ToArray();
            if (!Save()) profiles.LocalAmneziaKeys = previous;
            Refresh();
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

    private void EditExclusions()
    {
        var selectedOnly = profiles.TunnelSelectedOnly;
        var current = selectedOnly ? profiles.TunnelSelection : profiles.DirectRules;
        var importLabel = L(selectedOnly ? "Import" : "ImportExclusions");
        var exportLabel = L(selectedOnly ? "TunnelExport" : "ExportExclusions");
        var form = new StackPanel { Spacing = 12 };
        var feedback = CreateDialogFeedback();
        if (selectedOnly)
            form.Children.Add(new TextBlock { Text = L("TunnelSelectionHelp"), TextWrapping = TextWrapping.Wrap });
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
        var processes = new RuleListEditor(appsPanel, feedback, applications: true, tileStyle: (Style)Root.Resources["CardStyle"]);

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

        SetEditors(current);
        if (selectedOnly) tabs.SelectedIndex = 2;
        appsPanel.Children.Add(CreateDialogAction(L("BrowseExe"), feedback, async () =>
        {
            var picker = new FileOpenPicker(AppWindow.Id);
            picker.FileTypeFilter.Add(".exe");
            var files = await picker.PickMultipleFilesAsync();
            processes.AddApplications(files.Select(file => Path.GetFileName(file.Path)));
        }));

        var fileActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        fileActions.Children.Add(CreateDialogAction(importLabel, feedback, async () =>
        {
            var path = await PickDialogFileAsync(importLabel, ".json");
            if (path is not null)
            {
                SetEditors(SingBoxConfigDirectRules.Import(path));
            }
        }));
        fileActions.Children.Add(CreateDialogAction(exportLabel, feedback, async () =>
        {
            var rules = ReadEditors();
            var picker = new FileSavePicker(AppWindow.Id)
            {
                Title = exportLabel,
                SuggestedFileName = selectedOnly ? "openpath-tunnel-selection" : "ssh-env-exclusions"
            };
            picker.FileTypeChoices.Add("JSON", new[] { ".json" });
            var selected = await picker.PickSaveFileAsync();
            if (selected is not null)
            {
                SingBoxConfigDirectRules.Export(selected.Path, rules);
            }
        }));
        form.Children.Add(fileActions);

        OpenTunnelingEditor(L(selectedOnly ? "TunnelSelectionTitle" : "TunExclusions"), form, feedback,
            L(selectedOnly ? "Save" : "SaveExclusions"), ExclusionSettingsButton, () =>
        {
            var updated = ReadEditors().ToList();
            if (selectedOnly && updated.Any(rule => rule.Type == "strict_route"))
                throw new ArgumentException(L("TunnelInvalidOption"));
            if (!SaveTunnelingSetting(current, updated, value =>
                {
                    if (selectedOnly) profiles.TunnelSelection = value;
                    else profiles.DirectRules = value;
                })) return false;

            UpdateTunnelSelection();
            if (connectionTask is not null) Notify(L("RoutingApplyNextConnection"));
            return true;
        });
    }

    private void EditFragmentation()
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
        SingBoxTlsFragmentOptions? ReadOptions()
        {
            if (mode.SelectedIndex <= 0)
            {
                return null;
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

            return new SingBoxTlsFragmentOptions(rules, fragmentTcp, fallback);
        }

        OpenTunnelingEditor(L("FragmentationTitle"), form, feedback, L("Save"), FragmentationSettingsButton, () =>
        {
            var saved = SaveTunnelingSetting(profiles.TlsFragmentation, ReadOptions(), value => profiles.TlsFragmentation = value);
            if (saved) UpdateFragmentationStatus();
            return saved;
        });
    }

    private void UpdateFragmentationStatus()
    {
        var options = profiles.TlsFragmentation;
        FragmentationStatus.Text = options is null
            ? L("FragmentationOff")
            : string.Format(L("FragmentationEnabled"), L(options.FragmentTcp ? "FragmentationTcp" : "FragmentationRecords"),
                options.Domains.Count);
    }

    private async Task<T?> ShowFormAsync<T>(
        string title, StackPanel form, InfoBar feedback, string primaryButtonText, Func<T> validate,
        FrameworkElement? header = null, bool profileEditor = false) where T : class
    {
        var scroll = new ScrollViewer
        {
            Content = form,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        if (profileEditor)
        {
            // Keep the buttons beside the fields clear of the scroll bar.
            scroll.Padding = new Thickness(0, 0, 16, 0);
        }
        else
        {
            scroll.MaxHeight = 390;
        }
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
        if (header is not null)
        {
            content.RowDefinitions.Insert(0, new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(feedback, 1);
            Grid.SetRow(scroll, 2);
            content.Children.Add(header);
        }
        var dialog = CreateDialog(title, content, primaryButtonText);
        if (profileEditor)
        {
            // The stock dialog limits are narrower than the profile forms.
            dialog.Resources["ContentDialogMaxWidth"] = ProfileFormMaxWidth + 108;
            dialog.Resources["ContentDialogMaxHeight"] = ProfileFormMaxHeight + 208;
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

        void SizeProfileForm()
        {
            // Leave room for the dialog title, action buttons and window margins.
            content.Width = Math.Clamp(Root.ActualWidth - 108, 0, ProfileFormMaxWidth);
            var height = Math.Clamp(Root.ActualHeight - 208, 0, ProfileFormMaxHeight);
            if (header is null)
            {
                // An editor is only as tall as its fields; the add dialog keeps one size across protocols.
                content.MaxHeight = height;
            }
            else
            {
                content.Height = height;
            }
        }

        void OnWindowSizeChanged(object sender, SizeChangedEventArgs args) => SizeProfileForm();
        if (profileEditor)
        {
            SizeProfileForm();
            Root.SizeChanged += OnWindowSizeChanged;
        }
        try
        {
            var result = await ShowDialogAsync(dialog);
            return result == ContentDialogResult.Primary && !closing ? value : null;
        }
        finally
        {
            if (profileEditor) Root.SizeChanged -= OnWindowSizeChanged;
        }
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

    private static TextBox AddDialogTextBox(Panel parent, string label, string? value, Func<TextBox, FrameworkElement> createAction)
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
        var box = AddDialogTextBox(row, label, value);
        var action = createAction(box);
        action.VerticalAlignment = VerticalAlignment.Bottom;
        Grid.SetColumn(action, 1);
        row.Children.Add(action);
        parent.Children.Add(row);
        return box;
    }

    private TextBlock AddDialogNote(Panel parent, string text)
    {
        var note = new TextBlock
        {
            Text = text,
            FontSize = 12,
            Margin = new Thickness(0, -8, 0, 0),
            Style = (Style)Root.Resources["SecondaryTextStyle"]
        };
        parent.Children.Add(note);
        return note;
    }

    private TextBox AddDialogFileBox(
        Panel parent, string label, string? path, InfoBar feedback, string? extension = null, string? detected = null)
    {
        var inferred = string.IsNullOrWhiteSpace(path) && detected is not null;
        var box = AddDialogTextBox(parent, label, inferred ? detected : path, field =>
        {
            var browse = CreateDialogAction(L("Browse"), feedback, async () =>
            {
                var selected = await PickDialogFileAsync(label, extension);
                if (selected is not null)
                {
                    field.Text = selected;
                }
            });
            AutomationProperties.SetName(browse, $"{L("Browse")} · {label}");
            return browse;
        });
        if (inferred)
        {
            var note = AddDialogNote(parent, L("DetectedPathNote"));
            AutomationProperties.SetHelpText(box, note.Text);
            box.TextChanged += (_, _) =>
            {
                var unchanged = SameName(box.Text.Trim(), detected);
                note.Visibility = VisibilityFor(unchanged);
                AutomationProperties.SetHelpText(box, unchanged ? note.Text : string.Empty);
            };
        }

        return box;
    }

    // A detected path is displayed without being saved, so the profile keeps following dependency updates.
    private static string? DialogPath(TextBox box, string? saved, string? detected) =>
        DialogOptional(box) is { } path && (!string.IsNullOrWhiteSpace(saved) || !SameName(path, detected)) ? path : null;

    private static IReadOnlyList<Ipv4Adapter> ReadPrimaryAdapters(string tunName)
    {
        try
        {
            // The profile's own TUN adapter can never carry the route to the SSH server.
            return PrimaryNetwork.GetAdapters().Where(adapter => !SameName(adapter.Name, tunName.Trim())).ToArray();
        }
        catch (System.Net.NetworkInformation.NetworkInformationException)
        {
            return [];
        }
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
