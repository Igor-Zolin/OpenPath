using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using OpenPath.Core;
using Windows.Foundation;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.System;

namespace OpenPath.WinUI;

public sealed partial class MainWindow
{
    private sealed class RuleListEditor
    {
        private readonly List<SingBoxDirectRule> rules = [];
        private readonly List<Button> removeButtons = [];
        private readonly Panel entries;
        private readonly Grid noMatches = new() { Height = 150, Visibility = Visibility.Collapsed };
        private readonly TextBox filter;
        private readonly Style? tileStyle;
        private readonly TextBox? address;
        private readonly AutoSuggestBox? search;
        private IReadOnlyList<InstalledApplication> catalog = [];
        private readonly Dictionary<string, InstalledApplication> applicationsByProcess = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Task<BitmapImage?>> icons = new(StringComparer.OrdinalIgnoreCase);
        private readonly SemaphoreSlim iconRequests = new(4);
        private BitmapImage? defaultApplicationIcon;
        private Task? catalogScan;

        public RuleListEditor(StackPanel panel, InfoBar feedback, bool applications, Style? tileStyle = null)
        {
            this.tileStyle = tileStyle;
            var listName = L(applications ? "Applications" : "Addresses");
            entries = applications
                ? new ExclusionTilePanel
                {
                    Margin = new Thickness(0, 0, 12, 0),
                    XYFocusKeyboardNavigation = Microsoft.UI.Xaml.Input.XYFocusKeyboardNavigationMode.Enabled
                }
                : new StackPanel { Spacing = 4 };
            AutomationProperties.SetName(entries, listName);

            filter = new TextBox
            {
                PlaceholderText = L(applications ? "SearchAddedApplications" : "SearchAddedAddresses"),
                VerticalAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetName(filter, filter.PlaceholderText);
            filter.TextChanged += (_, _) => Render();
            var clear = new HyperlinkButton { Content = L("ClearSearch"), HorizontalAlignment = HorizontalAlignment.Center };
            clear.Click += (_, _) =>
            {
                filter.Text = "";
                filter.Focus(FocusState.Programmatic);
            };
            noMatches.Children.Add(new StackPanel
            {
                Spacing = 4,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new TextBlock { Text = L("NoRuleMatches"), HorizontalAlignment = HorizontalAlignment.Center, Opacity = 0.7 },
                    clear
                }
            });
            if (applications)
            {
                search = CreateApplicationSearch(feedback);
                filter.Loaded += async (_, _) =>
                {
                    if (rules.Count > 0 && applicationsByProcess.Count == 0)
                    {
                        await UpdateApplicationCatalogAsync(feedback);
                    }
                };
                panel.Children.Add(search);
            }
            else
            {
                address = new TextBox { PlaceholderText = "example.com, 10.0.0.0/8", MinHeight = 42, VerticalContentAlignment = VerticalAlignment.Center };
                AutomationProperties.SetName(address, L("Addresses"));
                panel.Children.Add(CreateAddressField(address, feedback));
            }
            panel.Children.Add(filter);
            panel.Children.Add(entries);
            panel.Children.Add(noMatches);
        }

        private Grid CreateAddressField(TextBox input, InfoBar feedback)
        {
            void CommitInput()
            {
                Add(Pending());
                input.Text = "";
                input.Focus(FocusState.Programmatic);
            }

            var add = CreateDialogAction(L("AddRule"), feedback, () =>
            {
                CommitInput();
                return Task.CompletedTask;
            });
            input.KeyDown += (_, args) =>
            {
                if (args.Key != VirtualKey.Enter) return;
                args.Handled = true;
                try
                {
                    CommitInput();
                    feedback.IsOpen = false;
                    feedback.Visibility = Visibility.Collapsed;
                }
                catch (ArgumentException error)
                {
                    SetDialogError(feedback, error);
                }
            };
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(add, 1);
            row.Children.Add(input);
            row.Children.Add(add);
            return row;
        }

        private AutoSuggestBox CreateApplicationSearch(InfoBar feedback)
        {
            var box = new AutoSuggestBox
            {
                PlaceholderText = L("SearchApplications"),
                MinHeight = 42,
                UpdateTextOnSelect = false
            };
            AutomationProperties.SetName(box, L("SearchApplications"));
            bool hasFocus = false;

            void UpdateSuggestions()
            {
                var query = box.Text.Trim();
                var matches = query.Length == 0 ? [] : catalog.Where(app =>
                    app.DisplayName.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                    app.ProcessName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    app.ExecutablePath.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
                box.ItemsSource = matches;
                box.IsSuggestionListOpen = matches.Length > 0 && hasFocus;
            }

            box.LostFocus += (_, _) => hasFocus = false;
            box.GotFocus += async (_, _) =>
            {
                hasFocus = true;
                await UpdateApplicationCatalogAsync(feedback);
                UpdateSuggestions();
            };
            box.TextChanged += (_, args) =>
            {
                if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput) UpdateSuggestions();
            };
            box.QuerySubmitted += (_, args) =>
            {
                var name = (args.ChosenSuggestion as InstalledApplication)?.ProcessName;
                if (name is null)
                {
                    name = catalog.FirstOrDefault(app =>
                        SameName(app.DisplayName, args.QueryText.Trim()) || SameName(app.ProcessName, args.QueryText.Trim()))?.ProcessName;
                    if (name is null && args.QueryText.Trim().EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                        name = args.QueryText.Trim();
                }
                if (name is null) return;

                try
                {
                    AddApplications([name]);
                    box.Text = "";
                    box.IsSuggestionListOpen = false;
                    feedback.IsOpen = false;
                    feedback.Visibility = Visibility.Collapsed;
                }
                catch (ArgumentException error)
                {
                    SetDialogError(feedback, error);
                }
            };
            return box;
        }

        private async Task UpdateApplicationCatalogAsync(InfoBar feedback)
        {
            if (catalogScan is not null)
            {
                await catalogScan;
                return;
            }

            catalogScan = LoadAsync();
            try
            {
                await catalogScan;
            }
            finally
            {
                catalogScan = null;
            }

            async Task LoadAsync()
            {
                try
                {
                    catalog = await Task.Run(InstalledApplicationCatalog.FindInstalledApplications);
                    applicationsByProcess.Clear();
                    foreach (var application in catalog)
                    {
                        applicationsByProcess.TryAdd(application.ProcessName, application);
                    }

                    Render();
                }
                catch (Exception error)
                {
                    SetDialogError(feedback, error);
                }
            }
        }

        private string Display(SingBoxDirectRule rule)
        {
            if (rule.Type != "process_name")
            {
                return SingBoxConfigDirectRules.Format(rule);
            }

            var process = rule.Value ?? string.Empty;
            return applicationsByProcess.TryGetValue(process, out var application)
                ? application.DisplayName
                : process;
        }

        private bool Matches(SingBoxDirectRule rule)
        {
            var query = filter.Text.Trim();
            return Display(rule).Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                (rule.Type == "process_name" && rule.Value?.Contains(query, StringComparison.OrdinalIgnoreCase) == true);
        }

        private IReadOnlyList<SingBoxDirectRule> Pending()
        {
            var rules = SingBoxConfigDirectRules.Parse(address?.Text);
            if (rules.Any(rule => rule.Type is "process_name" or "preset"))
                throw new ArgumentException(L("AddressRulesOnly"));
            return rules;
        }

        public IEnumerable<SingBoxDirectRule> Read() => rules.Concat(Pending());

        public void Replace(IEnumerable<SingBoxDirectRule> replacement)
        {
            var items = replacement.ToArray();
            rules.Clear();
            rules.AddRange(items);
            if (address is not null) address.Text = "";
            if (search is not null) search.Text = "";
            filter.Text = "";
            Render();
        }

        public void AddApplications(IEnumerable<string> names) =>
            Add(names.Select(name => new SingBoxDirectRule("process_name", name)));

        private void Add(IEnumerable<SingBoxDirectRule> additions)
        {
            var merged = SingBoxConfigDirectRules.Normalize(rules.Concat(additions));
            var existing = rules.ToHashSet();
            var added = merged.Where(rule => !existing.Contains(rule)).ToArray();
            rules.RemoveAll(rule => !merged.Contains(rule));
            rules.AddRange(added);
            if (!added.All(Matches)) filter.Text = "";
            Render();
        }

        private void Render()
        {
            entries.Children.Clear();
            removeButtons.Clear();
            var visible = rules.Where(Matches);
            if (search is not null)
            {
                visible = visible.OrderBy(Display, StringComparer.CurrentCultureIgnoreCase)
                    .ThenBy(rule => rule.Value, StringComparer.OrdinalIgnoreCase);
            }

            foreach (var rule in visible) Show(rule);
            UpdateViews();
        }

        private void UpdateViews()
        {
            var noMatch = removeButtons.Count == 0 && filter.Text.Trim().Length > 0;
            noMatches.Visibility = VisibilityFor(noMatch);
            entries.Visibility = VisibilityFor(!noMatch);
        }

        private void Show(SingBoxDirectRule rule)
        {
            var name = Display(rule);
            var label = new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center };
            var remove = new Button();
            var actionName = $"{L("Delete")} {name}";
            AutomationProperties.SetName(remove, actionName);
            ToolTipService.SetToolTip(remove, actionName);
            remove.Content = L("Delete");
            if (rule.Type == "process_name")
            {
                ToolTipService.SetToolTip(label, SameName(name, rule.Value) ? name : $"{name} ({rule.Value})");
            }

            FrameworkElement element;
            if (search is not null)
            {
                label.TextTrimming = TextTrimming.CharacterEllipsis;
                label.TextAlignment = TextAlignment.Center;
                remove.HorizontalAlignment = HorizontalAlignment.Center;
                element = new Border
                {
                    Style = tileStyle,
                    Padding = new Thickness(12, 14, 12, 12),
                    Child = new StackPanel
                    {
                        Spacing = 8,
                        Children = { CreateApplicationIcon(rule), label, remove }
                    }
                };
            }
            else
            {
                var row = new Grid { ColumnSpacing = 8, Padding = new Thickness(12, 6, 12, 6) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                Grid.SetColumn(remove, 1);
                row.Children.Add(label);
                row.Children.Add(remove);
                label.TextWrapping = TextWrapping.Wrap;
                element = row;
            }
            entries.Children.Add(element);
            remove.Click += (_, _) => Remove(rule, element, remove);
            removeButtons.Add(remove);
        }

        private Grid CreateApplicationIcon(SingBoxDirectRule rule)
        {
            var slot = new Grid { Width = 44, Height = 44, HorizontalAlignment = HorizontalAlignment.Center };
            var image = new Image { Source = defaultApplicationIcon ??= LoadDefaultApplicationIcon() };
            slot.Children.Add(image);
            if (rule.Value is not { } process ||
                !applicationsByProcess.TryGetValue(process, out var application) ||
                string.IsNullOrEmpty(application.ExecutablePath))
            {
                return slot;
            }

            var path = application.ExecutablePath;
            slot.Loaded += LoadIcon;
            return slot;

            async void LoadIcon(object sender, RoutedEventArgs args)
            {
                slot.Loaded -= LoadIcon;
                if (!icons.TryGetValue(path, out var pending))
                {
                    pending = ReadIconAsync(path);
                    icons.Add(path, pending);
                }

                if (await pending is { } icon)
                {
                    image.Source = icon;
                }
            }
        }

        private static BitmapImage LoadDefaultApplicationIcon()
        {
            using var png = typeof(MainWindow).Assembly.GetManifestResourceStream("OpenPath.WinUI.DefaultApplicationIcon.png")
                ?? throw new InvalidOperationException("The default application icon is missing.");
            using var source = png.AsRandomAccessStream();
            var icon = new BitmapImage();
            icon.SetSource(source);
            return icon;
        }

        private async Task<BitmapImage?> ReadIconAsync(string path)
        {
            await iconRequests.WaitAsync();
            try
            {
                var file = await StorageFile.GetFileFromPathAsync(path);
                using var thumbnail = await file.GetThumbnailAsync(ThumbnailMode.SingleItem, 64, ThumbnailOptions.UseCurrentScale);
                if (thumbnail is null) return null;
                var icon = new BitmapImage();
                await icon.SetSourceAsync(thumbnail);
                return icon;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
                System.Runtime.InteropServices.COMException)
            {
                return null;
            }
            finally
            {
                iconRequests.Release();
            }
        }

        private void Remove(SingBoxDirectRule rule, FrameworkElement element, Button remove)
        {
            var index = rules.FindIndex(candidate => ReferenceEquals(candidate, rule));
            var position = removeButtons.IndexOf(remove);
            if (index < 0 || position < 0) return;
            var keyboard = remove.FocusState == FocusState.Keyboard;
            rules.RemoveAt(index);
            removeButtons.RemoveAt(position);
            entries.Children.Remove(element);
            UpdateViews();
            if (!keyboard) return;
            var next = removeButtons.Count > 0 ? removeButtons[Math.Min(position, removeButtons.Count - 1)] : null;
            if (next?.Focus(FocusState.Keyboard) != true) filter.Focus(FocusState.Keyboard);
        }
    }

    private sealed partial class ExclusionTilePanel : Panel
    {
        private const double MinTileWidth = 168;
        private const double Spacing = 6;

        protected override Size MeasureOverride(Size availableSize)
        {
            var width = double.IsInfinity(availableSize.Width) ? MinTileWidth : availableSize.Width;
            var (columns, tileWidth) = Fit(width);
            var rowHeight = 0d;
            foreach (var child in Children)
            {
                child.Measure(new Size(tileWidth, double.PositiveInfinity));
                rowHeight = Math.Max(rowHeight, child.DesiredSize.Height);
            }
            var rowCount = (Children.Count + columns - 1) / columns;
            return new Size(width, rowCount * rowHeight + Math.Max(0, rowCount - 1) * Spacing);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            var (columns, tileWidth) = Fit(finalSize.Width);
            var rowHeight = Children.Count == 0 ? 0 : Children.Max(child => child.DesiredSize.Height);
            for (var index = 0; index < Children.Count; index++)
            {
                Children[index].Arrange(new Rect(
                    index % columns * (tileWidth + Spacing), index / columns * (rowHeight + Spacing), tileWidth, rowHeight));
            }
            return finalSize;
        }

        private static (int Columns, double TileWidth) Fit(double width)
        {
            var columns = Math.Max(1, (int)((width + Spacing) / (MinTileWidth + Spacing)));
            return (columns, Math.Max(0, (width - (columns - 1) * Spacing) / columns));
        }
    }

    private static Expander CreatePresetPreview(string id, InfoBar feedback)
    {
        var filter = new TextBox { PlaceholderText = L("FilterRules") };
        AutomationProperties.SetName(filter, L("FilterRules"));
        var list = new ListView { Height = 200 };
        AutomationProperties.SetName(list, L($"ExclusionPreset_{id}"));
        var status = new TextBlock();
        var preview = new Expander
        {
            Header = L("PresetPreview"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = new StackPanel { Spacing = 6, Children = { filter, status, list } }
        };
        IReadOnlyList<string>? entries = null;
        void Filter()
        {
            if (entries is null) return;
            var query = filter.Text.Trim();
            var matches = query.Length == 0 ? entries : entries.Where(entry => entry.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
            list.ItemsSource = matches;
            status.Text = matches.Count == 0 ? L("NoRuleMatches") : $"{matches.Count:N0} / {entries.Count:N0}";
        }

        preview.Expanding += (_, _) =>
        {
            try
            {
                entries ??= SingBoxConfigDirectRules.GetPresetEntries(id);
                Filter();
            }
            catch (Exception error)
            {
                SetDialogError(feedback, error);
            }
        };
        filter.TextChanged += (_, _) => Filter();
        return preview;
    }
}
