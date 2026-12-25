using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using OpenPath.Core;
using Windows.System;

namespace OpenPath.WinUI;

public sealed partial class MainWindow
{
    private sealed class RoutingRulesException(string message) : InvalidOperationException(message);

    private List<SingBoxRoutingRule> RoutingRules => profiles.RoutingRules ??= [];

    private void EditRoutingRules()
    {
        var form = new StackPanel { Spacing = 12 };
        var feedback = CreateDialogFeedback();
        form.Children.Add(new TextBlock { Text = L(profiles.TunnelSelectedOnly ? "SelectedRulesHelp" : "RoutingRulesHelp"), TextWrapping = TextWrapping.Wrap });
        form.Children.Add(new TextBlock { Text = L("RoutingModeLimits"), TextWrapping = TextWrapping.Wrap, Opacity = 0.75 });
        var unsupportedMode = selectedAmneziaKey is not null ? "AmneziaWG" : !IsVless && ActiveSsh is not null ? "SSH" : null;
        if (unsupportedMode is not null)
        {
            form.Children.Add(new InfoBar
            {
                Severity = InfoBarSeverity.Warning,
                IsClosable = false,
                IsOpen = true,
                Message = string.Format(L("RoutingModeUnsupported"), unsupportedMode)
            });
        }

        var targets = RoutingTargets();
        var editor = new RoutingRulesEditor(form, feedback, RoutingRules, targets,
            target => DescribeRoutingTarget(target, targets),
            AppWindow.Id);
        editor.FileActions.Children.Add(CreateDialogAction(L("Import"), feedback, async () =>
        {
            var path = await PickDialogFileAsync(L("Import"), ".json");
            if (path is not null)
            {
                editor.Append(SingBoxRoutingRules.Import(path));
            }
        }));
        editor.FileActions.Children.Add(CreateDialogAction(L("RoutingExport"), feedback, async () =>
        {
            var rules = editor.Read();
            var picker = new FileSavePicker(AppWindow.Id)
            {
                Title = L("RoutingExport"),
                SuggestedFileName = "openpath-routing-rules"
            };
            picker.FileTypeChoices.Add("JSON", new[] { ".json" });
            var selected = await picker.PickSaveFileAsync();
            if (selected is not null)
            {
                SingBoxRoutingRules.Export(selected.Path, rules);
            }
        }));

        OpenTunnelingEditor(L("RoutingRulesTitle"), form, feedback, L("Save"), RoutingRulesButton, () =>
        {
            if (!SaveTunnelingSetting(profiles.RoutingRules, editor.Read().ToList(), value => profiles.RoutingRules = value))
            {
                return false;
            }

            if (connectionTask is not null)
            {
                Notify(L("RoutingApplyNextConnection"));
            }

            UpdateRoutingRulesStatus();
            return true;
        });
    }

    private void UpdateRoutingRulesStatus()
    {
        var rules = RoutingRules.Where(rule => rule is not null).ToArray();
        if (rules.Length == 0)
        {
            RoutingRulesStatus.Text = L(profiles.TunnelSelectedOnly ? "SelectedRulesNone" : "RoutingRulesNone");
            return;
        }

        var broken = rules.Count(rule => rule.Enabled && rule.Action == SingBoxRoutingAction.Outbound &&
            RoutingTargetMembers(rule.Target).Length == 0);
        var status = string.Format(L("RoutingRulesSummary"), rules.Count(rule => rule.Enabled), rules.Length);
        RoutingRulesStatus.Text = broken == 0 ? status : $"{status} · {string.Format(L("RoutingRulesBroken"), broken)}";
    }

    private SingBoxAdvancedRouting? BuildAdvancedRouting(bool useTun)
    {
        var enabledRules = RoutingRules.Where(rule => rule is { Enabled: true }).ToArray();
        var selectedOnly = useTun && profiles.TunnelSelectedOnly;
        if (!selectedOnly && enabledRules.Length == 0)
        {
            return null;
        }

        try
        {
            enabledRules = SingBoxRoutingRules.Normalize(enabledRules).ToArray();
        }
        catch (ArgumentException error)
        {
            throw new RoutingRulesException(error.Message);
        }

        var known = RoutingTargets();
        var targets = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var rule in enabledRules.Where(candidate => candidate.Action == SingBoxRoutingAction.Outbound))
        {
            var target = rule.Target ?? string.Empty;
            if (targets.ContainsKey(target))
            {
                continue;
            }

            var paths = RoutingTargetMembers(target)
                .Select(profile => ExistingFile(profile.TunConfigPath) ?? ExistingFile(profile.SystemProxyConfigPath))
                .OfType<string>()
                .Where(path => SingBoxBalancer.ReadPeerOutbound(path) is not null)
                .ToArray();
            if (paths.Length == 0)
            {
                throw new RoutingRulesException(
                    string.Format(L("RoutingTargetMissing"), rule.Name, DescribeRoutingTarget(target, known)));
            }

            targets.Add(target, paths);
        }

        return new SingBoxAdvancedRouting(enabledRules, targets)
        {
            TunnelSelection = selectedOnly ? profiles.TunnelSelection.ToArray() : null
        };
    }

    private List<(string Key, string Label)> RoutingTargets()
    {
        var result = profiles.Vless
            .Where(profile => (ExistingFile(profile.TunConfigPath) ?? ExistingFile(profile.SystemProxyConfigPath)) is not null)
            .Select(profile => (Key: SingBoxRoutingRules.ProfileTarget(profile.Name), Label: profile.Name))
            .ToList();
        foreach (var info in profiles.Vless.Select(profile => profile.Subscription).OfType<SubscriptionInfo>()
                     .DistinctBy(subscription => subscription.Id))
        {
            if (BalanceCandidates(info.Id).Length > 0)
            {
                result.Add((SingBoxRoutingRules.GroupTarget(info.Id), string.Format(L("RoutingTargetGroup"), info.Host)));
            }
        }

        return result;
    }

    private VlessProfile[] RoutingTargetMembers(string? target)
    {
        if (target is null)
        {
            return [];
        }

        if (target.StartsWith(SingBoxRoutingRules.ProfileTargetPrefix, StringComparison.Ordinal))
        {
            var name = target[SingBoxRoutingRules.ProfileTargetPrefix.Length..];
            return profiles.Vless
                .Where(profile => SameName(profile.Name, name) &&
                    (ExistingFile(profile.TunConfigPath) ?? ExistingFile(profile.SystemProxyConfigPath)) is not null)
                .Take(1)
                .ToArray();
        }

        return target.StartsWith(SingBoxRoutingRules.GroupTargetPrefix, StringComparison.Ordinal)
            ? BalanceCandidates(target[SingBoxRoutingRules.GroupTargetPrefix.Length..])
            : [];
    }

    private static string DescribeRoutingTarget(string? target, IReadOnlyList<(string Key, string Label)> known)
    {
        foreach (var (key, label) in known)
        {
            if (SameName(key, target))
            {
                return label;
            }
        }

        var name = target is not null && target.StartsWith(SingBoxRoutingRules.ProfileTargetPrefix, StringComparison.Ordinal)
            ? target[SingBoxRoutingRules.ProfileTargetPrefix.Length..]
            : L("RoutingTargetGroupName");
        return string.Format(L("RoutingTargetUnavailable"), name);
    }

    private void RetargetRoutingRules(string previousName, string newName)
    {
        var previous = SingBoxRoutingRules.ProfileTarget(previousName);
        bool Renamed(SingBoxRoutingRule? rule) =>
            rule is { Action: SingBoxRoutingAction.Outbound } && SameName(rule.Target, previous);

        if (string.Equals(previousName, newName, StringComparison.Ordinal) || !RoutingRules.Any(Renamed))
        {
            return;
        }

        profiles.RoutingRules = RoutingRules
            .Select(rule => Renamed(rule) ? rule with { Target = SingBoxRoutingRules.ProfileTarget(newName) } : rule)
            .ToList();
    }

    private sealed class RoutingRulesEditor
    {
        private static readonly string[] ConditionKinds =
            ["domain_suffix", "domain", "domain_keyword", "domain_regex", "ip_cidr", "process_name", "port", "network", "preset"];

        private readonly List<SingBoxRoutingRule> rules;
        private readonly IReadOnlyList<(string Key, string Label)> targets;
        private readonly Func<string?, string> describeTarget;
        private readonly InfoBar feedback;
        private readonly StackPanel listPanel = new() { Spacing = 10 };
        private readonly StackPanel rows = new() { Spacing = 8 };
        private readonly TextBlock empty = new() { Text = L("RoutingRulesEmpty"), TextWrapping = TextWrapping.Wrap, Opacity = 0.7 };
        private readonly StackPanel editorPanel = new() { Spacing = 10, Visibility = Visibility.Collapsed };
        private readonly TextBlock editorTitle = new() { FontWeight = FontWeights.SemiBold };
        private readonly TextBox name = new() { Header = L("RoutingRuleName"), MaxLength = SingBoxRoutingRules.MaxNameLength };
        private readonly CheckBox enabled = new() { Content = L("RoutingRuleEnabled") };
        private readonly ComboBox action = CreateCombo("RoutingAction");
        private readonly ComboBox target = CreateCombo("RoutingTarget");
        private readonly ComboBox match = CreateCombo("RoutingMatch");
        private readonly ComboBox conditionKind = CreateCombo("RoutingConditionType");
        private readonly ComboBox conditionChoice = CreateCombo("RoutingConditionValue");
        private readonly TextBox conditionValue = new() { Header = L("RoutingConditionValue") };
        private readonly StackPanel conditionRows = new() { Spacing = 4 };
        private readonly List<SingBoxDirectRule> conditions = [];
        private readonly ApplicationSearch applications;
        private readonly Button browse;
        private int editingIndex = -1;
        private bool editing;

        public RoutingRulesEditor(
            StackPanel panel,
            InfoBar feedback,
            IEnumerable<SingBoxRoutingRule> source,
            IReadOnlyList<(string Key, string Label)> targets,
            Func<string?, string> describeTarget,
            Microsoft.UI.WindowId owner)
        {
            this.feedback = feedback;
            this.targets = targets;
            this.describeTarget = describeTarget;
            rules = source.Where(rule => rule is not null).ToList();

            var add = new Button { Content = L("RoutingAddRule") };
            add.Click += (_, _) => Run(() => OpenEditor(-1));
            listPanel.Children.Add(rows);
            listPanel.Children.Add(empty);
            listPanel.Children.Add(add);
            listPanel.Children.Add(FileActions);

            foreach (var (value, label) in new[]
                     {
                         (SingBoxRoutingAction.Direct, "RoutingActionDirect"),
                         (SingBoxRoutingAction.Proxy, "RoutingActionProxy"),
                         (SingBoxRoutingAction.Block, "RoutingActionBlock"),
                         (SingBoxRoutingAction.Outbound, "RoutingActionOutbound")
                     })
            {
                action.Items.Add(new ComboBoxItem { Content = L(label), Tag = value });
            }

            match.Items.Add(new ComboBoxItem { Content = L("RoutingMatchAll"), Tag = SingBoxRoutingMatch.All });
            match.Items.Add(new ComboBoxItem { Content = L("RoutingMatchAny"), Tag = SingBoxRoutingMatch.Any });
            foreach (var kind in ConditionKinds)
            {
                conditionKind.Items.Add(new ComboBoxItem { Content = L($"RoutingKind_{kind}"), Tag = kind });
            }

            conditionKind.SelectedIndex = 0;
            applications = new ApplicationSearch(feedback, process =>
                MergeConditions([new SingBoxDirectRule("process_name", process)]));
            browse = CreateDialogAction(L("BrowseExe"), feedback, async () =>
            {
                try
                {
                    var selected = await PickApplicationsAsync(owner);
                    if (selected.Count == 0) return;
                    MergeConditions(selected);
                    applications.Clear();
                }
                catch (OperationCanceledException) { }
                catch (Exception error) when (string.IsNullOrWhiteSpace(error.Message))
                {
                    throw new InvalidOperationException(string.Format(L("RoutingPickerError"), error.HResult), error);
                }
            });
            var addCondition = CreateDialogAction(L("RoutingAddCondition"), feedback, () =>
            {
                AddPendingCondition();
                return Task.CompletedTask;
            });
            addCondition.VerticalAlignment = VerticalAlignment.Bottom;
            conditionValue.KeyDown += (_, args) =>
            {
                if (args.Key != VirtualKey.Enter) return;
                args.Handled = true;
                Run(AddPendingCondition);
            };
            var inputRow = new Grid { ColumnSpacing = 8 };
            inputRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            inputRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(addCondition, 1);
            inputRow.Children.Add(conditionValue);
            inputRow.Children.Add(conditionChoice);
            inputRow.Children.Add(applications.Box);
            inputRow.Children.Add(addCondition);

            var apply = new Button { Content = L("RoutingApplyRule") };
            apply.Click += (_, _) => Run(CommitEditor);
            var back = new Button { Content = L("RoutingBackToList") };
            back.Click += (_, _) => Run(CloseEditor);

            editorPanel.Children.Add(editorTitle);
            editorPanel.Children.Add(name);
            editorPanel.Children.Add(enabled);
            editorPanel.Children.Add(action);
            editorPanel.Children.Add(target);
            editorPanel.Children.Add(CreateHelp("RoutingActionHelp"));
            editorPanel.Children.Add(match);
            editorPanel.Children.Add(CreateHelp("RoutingGroupingHelp"));
            editorPanel.Children.Add(new TextBlock { Text = L("RoutingConditions"), FontWeight = FontWeights.SemiBold });
            editorPanel.Children.Add(conditionKind);
            editorPanel.Children.Add(inputRow);
            editorPanel.Children.Add(browse);
            editorPanel.Children.Add(conditionRows);
            editorPanel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { apply, back } });

            action.SelectionChanged += (_, _) => UpdateTargetField();
            conditionKind.SelectionChanged += (_, _) => UpdateConditionInput();
            panel.Children.Add(listPanel);
            panel.Children.Add(editorPanel);
            UpdateConditionInput();
            RenderRules();
        }

        public StackPanel FileActions { get; } = new() { Orientation = Orientation.Horizontal, Spacing = 8 };

        private static async Task<List<SingBoxDirectRule>> PickApplicationsAsync(Microsoft.UI.WindowId owner)
        {
            FileOpenPicker CreatePicker()
            {
                var picker = new FileOpenPicker(owner);
                picker.FileTypeFilter.Add(".exe");
                return picker;
            }

            try
            {
                var files = await CreatePicker().PickMultipleFilesAsync();
                var selected = new List<SingBoxDirectRule>();
                if (files is null) return selected;
                foreach (var file in files)
                {
                    selected.Add(new SingBoxDirectRule("process_name", Path.GetFileName(file.Path)));
                }
                return selected;
            }
            catch (Exception error) when (error is not OperationCanceledException &&
                (error is System.Runtime.InteropServices.COMException || string.IsNullOrWhiteSpace(error.Message)))
            {
                // The single-file picker does not need to marshal a WinRT collection.
                var file = await CreatePicker().PickSingleFileAsync();
                return file is null ? [] : [new SingBoxDirectRule("process_name", Path.GetFileName(file.Path))];
            }
        }

        public IReadOnlyList<SingBoxRoutingRule> Read()
        {
            if (editing)
            {
                CommitEditor();
            }

            return SingBoxRoutingRules.Normalize(rules);
        }

        public void Append(IEnumerable<SingBoxRoutingRule> imported)
        {
            var merged = SingBoxRoutingRules.Normalize(rules.Concat(imported));
            rules.Clear();
            rules.AddRange(merged);
            RenderRules();
        }

        private static ComboBox CreateCombo(string headerKey) =>
            new() { Header = L(headerKey), HorizontalAlignment = HorizontalAlignment.Stretch };

        private static TextBlock CreateHelp(string key) =>
            new() { Text = L(key), TextWrapping = TextWrapping.Wrap, Opacity = 0.7 };

        private static Button CreateIconButton(string glyph, string label)
        {
            var button = new Button
            {
                Content = new FontIcon { Glyph = glyph, FontSize = 14 },
                Padding = new Thickness(8, 6, 8, 6),
                MinWidth = 0,
                VerticalAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetName(button, label);
            ToolTipService.SetToolTip(button, label);
            return button;
        }

        private static string DescribeCondition(SingBoxDirectRule condition)
        {
            try
            {
                return condition.Type switch
                {
                    "preset" => L($"ExclusionPreset_{condition.Value}"),
                    "network" => condition.Value?.ToUpperInvariant() ?? string.Empty,
                    "process_name" => condition.Value ?? string.Empty,
                    _ => SingBoxConfigDirectRules.Format(condition)
                };
            }
            catch (ArgumentException)
            {
                return $"{condition.Type}:{condition.Value}";
            }
        }

        private void Run(Action operation)
        {
            try
            {
                operation();
                feedback.IsOpen = false;
                feedback.Visibility = Visibility.Collapsed;
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException)
            {
                SetDialogError(feedback, error);
            }
        }

        private void RenderRules()
        {
            rows.Children.Clear();
            for (var index = 0; index < rules.Count; index++)
            {
                rows.Children.Add(CreateRuleRow(index));
            }

            empty.Visibility = VisibilityFor(rules.Count == 0);
        }

        private Grid CreateRuleRow(int index)
        {
            var rule = rules[index];
            var title = new TextBlock
            {
                Text = $"{index + 1}. {rule.Name}",
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var summary = new TextBlock { Text = Summarize(rule), TextWrapping = TextWrapping.Wrap, Opacity = 0.7 };
            var text = new StackPanel
            {
                Spacing = 2,
                VerticalAlignment = VerticalAlignment.Center,
                Opacity = rule.Enabled ? 1 : 0.55,
                Children = { title, summary }
            };
            var toggle = new CheckBox { IsChecked = rule.Enabled, MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(toggle, $"{L("RoutingRuleEnabled")} · {rule.Name}");
            ToolTipService.SetToolTip(toggle, L("RoutingRuleEnabled"));
            toggle.Click += (_, _) =>
            {
                rules[index] = rules[index] with { Enabled = toggle.IsChecked == true };
                text.Opacity = toggle.IsChecked == true ? 1 : 0.55;
            };

            var up = CreateIconButton("\uE70E", $"{L("RoutingMoveUp")} · {rule.Name}");
            up.IsEnabled = index > 0;
            up.Click += (_, _) => Run(() => Move(index, -1));
            var down = CreateIconButton("\uE70D", $"{L("RoutingMoveDown")} · {rule.Name}");
            down.IsEnabled = index < rules.Count - 1;
            down.Click += (_, _) => Run(() => Move(index, 1));
            var edit = CreateIconButton("\uE70F", $"{L("Edit")} · {rule.Name}");
            edit.Click += (_, _) => Run(() => OpenEditor(index));
            var delete = CreateIconButton("\uE74D", $"{L("Delete")} · {rule.Name}");
            delete.Click += (_, _) => Run(() =>
            {
                rules.RemoveAt(index);
                RenderRules();
            });

            var row = new Grid { ColumnSpacing = 4 };
            var column = 0;
            foreach (var element in new FrameworkElement[] { toggle, text, up, down, edit, delete })
            {
                row.ColumnDefinitions.Add(new ColumnDefinition
                {
                    Width = ReferenceEquals(element, text) ? new GridLength(1, GridUnitType.Star) : GridLength.Auto
                });
                Grid.SetColumn(element, column++);
                row.Children.Add(element);
            }

            return row;
        }

        private string Summarize(SingBoxRoutingRule rule)
        {
            var listed = (rule.Conditions ?? []).Where(condition => condition is not null).ToArray();
            var shown = string.Join(", ", listed.Take(3).Select(DescribeCondition));
            if (listed.Length > 3)
            {
                shown += $" +{listed.Length - 3}";
            }

            var route = rule.Action switch
            {
                SingBoxRoutingAction.Direct => L("RoutingActionDirect"),
                SingBoxRoutingAction.Proxy => L("RoutingActionProxy"),
                SingBoxRoutingAction.Block => L("RoutingActionBlock"),
                _ => describeTarget(rule.Target)
            };
            var mode = L(rule.Match == SingBoxRoutingMatch.Any ? "RoutingMatchAnyShort" : "RoutingMatchAllShort");
            return $"{route} · {mode}: {shown}";
        }

        private void Move(int index, int offset)
        {
            var destination = index + offset;
            if (destination < 0 || destination >= rules.Count)
            {
                return;
            }

            (rules[index], rules[destination]) = (rules[destination], rules[index]);
            RenderRules();
        }

        private void OpenEditor(int index)
        {
            var rule = index >= 0 ? rules[index] : null;
            editingIndex = index;
            editing = true;
            editorTitle.Text = L(rule is null ? "RoutingNewRule" : "RoutingEditRule");
            name.Text = rule?.Name ?? string.Empty;
            enabled.IsChecked = rule?.Enabled ?? true;
            SelectTag(action, rule?.Action ?? SingBoxRoutingAction.Direct);
            SelectTag(match, rule?.Match ?? SingBoxRoutingMatch.All);

            target.Items.Clear();
            foreach (var (key, label) in targets)
            {
                target.Items.Add(new ComboBoxItem { Content = label, Tag = key });
            }

            if (rule?.Target is { } current)
            {
                if (!targets.Any(candidate => SameName(candidate.Key, current)))
                {
                    target.Items.Add(new ComboBoxItem { Content = describeTarget(current), Tag = current });
                }

                target.SelectedItem = target.Items.OfType<ComboBoxItem>()
                    .FirstOrDefault(item => item.Tag is string key && SameName(key, current));
            }

            conditions.Clear();
            conditions.AddRange((rule?.Conditions ?? []).Where(condition => condition is not null));
            conditionValue.Text = string.Empty;
            applications.Clear();
            RenderConditions();
            UpdateTargetField();
            listPanel.Visibility = Visibility.Collapsed;
            editorPanel.Visibility = Visibility.Visible;
            name.Focus(FocusState.Programmatic);
        }

        private void CommitEditor()
        {
            if (applications.Box.Visibility == Visibility.Visible && !string.IsNullOrWhiteSpace(applications.Box.Text) ||
                conditionValue.Visibility == Visibility.Visible && !string.IsNullOrWhiteSpace(conditionValue.Text))
            {
                AddPendingCondition();
            }

            if (string.IsNullOrWhiteSpace(name.Text))
            {
                throw new ArgumentException(L("RoutingNameRequired"));
            }

            if (conditions.Count == 0)
            {
                throw new ArgumentException(L("RoutingConditionRequired"));
            }

            var selectedAction = SelectedAction();
            string? targetKey = null;
            if (selectedAction == SingBoxRoutingAction.Outbound)
            {
                targetKey = (target.SelectedItem as ComboBoxItem)?.Tag as string;
                if (targetKey is null || !targets.Any(candidate => candidate.Key == targetKey))
                {
                    throw new ArgumentException(L("RoutingTargetRequired"));
                }
            }

            var rule = SingBoxRoutingRules.NormalizeRule(new SingBoxRoutingRule(
                editingIndex >= 0 ? rules[editingIndex].Id : string.Empty,
                name.Text,
                enabled.IsChecked == true,
                match.SelectedItem is ComboBoxItem { Tag: SingBoxRoutingMatch mode } ? mode : SingBoxRoutingMatch.All,
                conditions.ToArray(),
                selectedAction,
                targetKey));
            if (editingIndex >= 0)
            {
                rules[editingIndex] = rule;
            }
            else
            {
                rules.Add(rule);
            }

            CloseEditor();
        }

        private void CloseEditor()
        {
            editing = false;
            editorPanel.Visibility = Visibility.Collapsed;
            listPanel.Visibility = Visibility.Visible;
            RenderRules();
        }

        private SingBoxRoutingAction SelectedAction() =>
            action.SelectedItem is ComboBoxItem { Tag: SingBoxRoutingAction value } ? value : SingBoxRoutingAction.Direct;

        private string SelectedKind() =>
            (conditionKind.SelectedItem as ComboBoxItem)?.Tag as string ?? ConditionKinds[0];

        private static void SelectTag(ComboBox combo, object tag) =>
            combo.SelectedItem = combo.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, tag));

        private void UpdateTargetField() =>
            target.Visibility = VisibilityFor(SelectedAction() == SingBoxRoutingAction.Outbound);

        private void UpdateConditionInput()
        {
            var kind = SelectedKind();
            var choice = kind is "network" or "preset";
            applications.Clear();
            conditionValue.Visibility = VisibilityFor(!choice && kind != "process_name");
            conditionChoice.Visibility = VisibilityFor(choice);
            applications.Box.Visibility = browse.Visibility = VisibilityFor(kind == "process_name");
            conditionValue.PlaceholderText = kind switch
            {
                "domain" => "api.example.com",
                "domain_keyword" => "video",
                "domain_regex" => @"^cdn\d+\.example\.com$",
                "ip_cidr" => "203.0.113.0/24, 2001:db8::/32",
                "port" => "443, 8000-8100",
                _ => "example.com"
            };
            conditionChoice.Items.Clear();
            if (!choice)
            {
                return;
            }

            var options = kind == "network"
                ? new[] { (Value: "tcp", Label: "TCP"), (Value: "udp", Label: "UDP") }
                : SingBoxConfigDirectRules.PresetIds.Select(id => (Value: id, Label: L($"ExclusionPreset_{id}"))).ToArray();
            foreach (var (value, label) in options)
            {
                conditionChoice.Items.Add(new ComboBoxItem { Content = label, Tag = value });
            }

            conditionChoice.SelectedIndex = 0;
        }

        private void AddPendingCondition()
        {
            var kind = SelectedKind();
            var value = kind switch
            {
                "network" or "preset" => (conditionChoice.SelectedItem as ComboBoxItem)?.Tag as string,
                "process_name" => applications.ResolveName() ?? throw new ArgumentException(L("ChooseProcess")),
                _ => conditionValue.Text
            };
            MergeConditions(SingBoxRoutingRules.ParseConditions(kind, value));
            applications.Clear();
            conditionValue.Text = string.Empty;
        }

        private void MergeConditions(IEnumerable<SingBoxDirectRule> additions)
        {
            var merged = SingBoxConfigDirectRules.Normalize(conditions.Concat(additions));
            conditions.Clear();
            conditions.AddRange(merged);
            RenderConditions();
        }

        private void RenderConditions()
        {
            conditionRows.Children.Clear();
            foreach (var condition in conditions.ToArray())
            {
                var kind = condition.Type == "port_range" ? "port" : condition.Type;
                var description = DescribeCondition(condition);
                var label = new TextBlock
                {
                    Text = $"{L($"RoutingKind_{kind}")}: {description}",
                    TextWrapping = TextWrapping.Wrap,
                    VerticalAlignment = VerticalAlignment.Center
                };
                var remove = CreateIconButton("\uE74D", $"{L("Delete")} · {description}");
                remove.Click += (_, _) =>
                {
                    conditions.Remove(condition);
                    RenderConditions();
                };
                var row = new Grid { ColumnSpacing = 8 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                Grid.SetColumn(remove, 1);
                row.Children.Add(label);
                row.Children.Add(remove);
                conditionRows.Children.Add(row);
            }
        }
    }
}
