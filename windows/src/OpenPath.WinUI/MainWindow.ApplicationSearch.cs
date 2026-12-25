using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using OpenPath.Core;

namespace OpenPath.WinUI;

public sealed partial class MainWindow
{
    private sealed class ApplicationSearch
    {
        private IReadOnlyList<InstalledApplication> catalog = [];
        private bool scanning;

        public AutoSuggestBox Box { get; }

        public void Clear()
        {
            Box.Text = "";
            Box.ItemsSource = null;
            Box.IsSuggestionListOpen = false;
        }

        public string? ResolveName()
        {
            var query = Box.Text.Trim();
            return catalog.FirstOrDefault(app => SameName(app.ProcessName, query) || SameName(app.DisplayName, query))?.ProcessName
                ?? (query.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? query : null);
        }

        public ApplicationSearch(InfoBar feedback, Action<string> add)
        {
            var box = Box = new AutoSuggestBox
            {
                Header = L("RoutingConditionValue"),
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
                if (scanning) return;
                scanning = true;
                try
                {
                    catalog = await Task.Run(InstalledApplicationCatalog.FindInstalledApplications);
                }
                catch (Exception error)
                {
                    SetDialogError(feedback, new InvalidOperationException(L("RefreshApplicationsFailed"), error));
                }
                finally
                {
                    scanning = false;
                }
                UpdateSuggestions();
            };
            box.TextChanged += (_, args) =>
            {
                if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput) UpdateSuggestions();
            };
            box.QuerySubmitted += (_, args) =>
            {
                var name = (args.ChosenSuggestion as InstalledApplication)?.ProcessName ?? ResolveName();
                if (name is null) return;

                try
                {
                    add(name);
                    Clear();
                    feedback.IsOpen = false;
                    feedback.Visibility = Visibility.Collapsed;
                }
                catch (ArgumentException error)
                {
                    SetDialogError(feedback, error);
                }
            };
        }
    }
}
