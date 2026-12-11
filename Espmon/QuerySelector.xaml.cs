using Espmon.Service;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Threading.Tasks;

namespace Espmon
{
    /// <summary>
    /// Edits one HWKit expression with a live preview, path completion and a
    /// suggestion menu. All of that is answered by the service
    /// (<see cref="EspmonServiceClient.QueryAsync"/> and SuggestAsync), so the
    /// application doesn't load HWKit. <see cref="Expression"/> is the text as
    /// typed, valid or not; the service decides validity when the screen is saved.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public sealed partial class QuerySelector : UserControl, INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;

        const string SearchGlyph = "";
        const string CheckGlyph = "";
        const string ErrorGlyph = "";

        private string _pathPattern = string.Empty;
        private Brush _validationBrush;
        private string? _validationErrorMessage;
        private string _validationIcon = SearchGlyph;
        private TextBox? _innerTextBox;
        private readonly DispatcherTimer _timer = new();

        // The last answer from the service and the text it was for.
        private HardwareQueryResponse _last;
        private string? _lastText;
        private bool _querying;
        private bool _queryAgain;

        // Suggestion menu entries, fetched ahead of time because MenuFlyout.Opening is synchronous.
        private Suggestion[] _suggestions = [];
        private string? _suggestionsText;
        private bool _fetchingSuggestions;

        // Stable instance: SuggestBox.ItemsSource is bound to it, and replacing it on every
        // poll would tear down the open dropdown mid-typing. It is mutated in place instead.
        private readonly ObservableCollection<string> _matchingPaths = new();
        private bool _settingExpressionFromText;

        public QuerySelector()
        {
            InitializeComponent();
            _timer.Interval = TimeSpan.FromMilliseconds(Math.Max(100, Interval));
            _timer.Tick += (_, _) => Refresh();
            _validationBrush = (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"];
            Loaded += (s, e) => { EnsureInnerTextBox(); UpdatePolling(); };
            Unloaded += (s, e) => _timer.Stop();
            SuggestBox.GotFocus += (s, e) => EnsureInnerTextBox();
        }

        /// <summary>The service connection used by every query selector. Set by the main view model.</summary>
        public static EspmonServiceClient? Client { get; set; }

        private void EnsureInnerTextBox()
        {
            if (_innerTextBox != null) return;
            _innerTextBox = FindDescendant<TextBox>(SuggestBox);
            if (_innerTextBox != null) _innerTextBox.IsSpellCheckEnabled = false;
        }

        // ---- dependency properties -------------------------------------------------

        public static readonly DependencyProperty ExpressionProperty =
            DependencyProperty.Register(nameof(Expression), typeof(string), typeof(QuerySelector),
                new PropertyMetadata(string.Empty, OnExpressionChanged));

        /// <summary>The expression text, exactly as typed.</summary>
        public string Expression
        {
            get => (string)GetValue(ExpressionProperty);
            set => SetValue(ExpressionProperty, value);
        }

        private static void OnExpressionChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not QuerySelector control) return;
            // Only external changes (another screen was selected, someone else's edit
            // arrived) push into the box; never the user's own typing.
            if (control._settingExpressionFromText) return;
            var text = e.NewValue as string ?? string.Empty;
            if (control._pathPattern != text)
            {
                control._pathPattern = text;
                control.OnPropertyChanged(nameof(PathPattern));
                control.ExpressionTextChanged();
            }
        }

        public static readonly DependencyProperty IntervalProperty =
            DependencyProperty.Register(nameof(Interval), typeof(int), typeof(QuerySelector),
                new PropertyMetadata(1000, OnIntervalChanged));

        /// <summary>How often the preview is refreshed, in milliseconds (the screen's interval).</summary>
        public int Interval
        {
            get => (int)GetValue(IntervalProperty);
            set => SetValue(IntervalProperty, value);
        }

        private static void OnIntervalChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is QuerySelector control)
            {
                control._timer.Interval = TimeSpan.FromMilliseconds(Math.Max(100, (int)e.NewValue));
            }
        }

        public static readonly DependencyProperty IsReadOnlyProperty =
            DependencyProperty.Register(nameof(IsReadOnly), typeof(bool), typeof(QuerySelector),
                new PropertyMetadata(false, OnIsReadOnlyChanged));

        /// <summary>Someone else is editing the screen: show, but don't allow changes.</summary>
        public bool IsReadOnly
        {
            get => (bool)GetValue(IsReadOnlyProperty);
            set => SetValue(IsReadOnlyProperty, value);
        }

        private static void OnIsReadOnlyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is QuerySelector control)
            {
                var readOnly = (bool)e.NewValue;
                control.SuggestBox.IsEnabled = !readOnly;
                control.ChevronButton.IsEnabled = !readOnly;
            }
        }

        // ---- bound properties -------------------------------------------------------

        public string PathPattern
        {
            get => _pathPattern;
            set
            {
                if (_pathPattern == value) return;
                _pathPattern = value;
                OnPropertyChanged(nameof(PathPattern));
                _settingExpressionFromText = true;
                try { Expression = value; }
                finally { _settingExpressionFromText = false; }
                ExpressionTextChanged();
            }
        }

        /// <summary>Stable collection, mutated in place, so the dropdown survives each poll.</summary>
        public IList<string> MatchingPaths => _matchingPaths;

        public Brush ValidationBrush
        {
            get => _validationBrush;
            private set { _validationBrush = value; OnPropertyChanged(nameof(ValidationBrush)); }
        }

        public string? ValidationErrorMessage
        {
            get => _validationErrorMessage;
            private set { _validationErrorMessage = value; OnPropertyChanged(nameof(ValidationErrorMessage)); }
        }

        public string ValidationIcon
        {
            get => _validationIcon;
            private set { if (_validationIcon != value) { _validationIcon = value; OnPropertyChanged(nameof(ValidationIcon)); } }
        }

        bool HasResult => _lastText != null && _lastText == _pathPattern && _last.IsValid && !_last.IsEmpty;

        public string MatchCountText
            => !HasResult ? "(no result)" : _last.HasMore ? "50+" : _last.Results.Length.ToString(CultureInfo.CurrentCulture);

        public string EvaluatedText
            => HasResult && _last.Results.Length > 0
                ? string.Join(", ", _last.Results.Select(r => $"{FloatToString(r.Value)}{r.Unit}"))
                : "(no result)";

        public Visibility MatchVisibility
            => _lastText != null && _last.IsValid && (_last.IsQuery || _last.IsMatch || _last.IsPath) ? Visibility.Visible : Visibility.Collapsed;

        private static string FloatToString(float value)
            => float.IsNaN(value) ? "NaN" : Math.Round(value, 2).ToString("G", CultureInfo.CurrentCulture);

        // ---- querying -----------------------------------------------------------------

        private void ExpressionTextChanged()
        {
            if (string.IsNullOrWhiteSpace(_pathPattern))
            {
                _last = default;
                _lastText = null;
                ShowValidation(null, empty: true);
                SyncProjections([]);
                NotifyResults();
                // A blank box is never queried (Refresh/Apply skip it), so nothing else
                // would refresh the suggestion menu for it. Fetch the blank-text
                // suggestions here, or the menu keeps offering the old text's entries
                // (e.g. "Union w/ ...").
                FetchSuggestions(_pathPattern);
            }
            UpdatePolling();
        }

        /// <summary>Polls while there's something to show, and answers the current text right away.</summary>
        private void UpdatePolling()
        {
            if (!IsLoaded || string.IsNullOrWhiteSpace(_pathPattern) || Client == null)
            {
                _timer.Stop();
                return;
            }
            if (!_timer.IsEnabled) _timer.Start();
            Refresh();
        }

        /// <summary>Asks the service about the current text. Only one request is in flight at a time.</summary>
        private async void Refresh()
        {
            var client = Client;
            if (client == null || string.IsNullOrWhiteSpace(_pathPattern)) return;
            if (_querying)
            {
                _queryAgain = true;
                return;
            }
            _querying = true;
            var text = _pathPattern;
            try
            {
                var result = await client.QueryAsync(text);
                if (text == _pathPattern) Apply(text, result);
            }
            catch (Exception)
            {
                // Lost connection: the main window handles that. Leave the last state up.
            }
            finally
            {
                _querying = false;
            }
            if (_queryAgain || text != _pathPattern)
            {
                _queryAgain = false;
                Refresh();
            }
        }

        private void Apply(string text, HardwareQueryResponse result)
        {
            var textChanged = _lastText != text;
            _last = result;
            _lastText = text;
            ShowValidation(result.IsValid ? null : result.Error, empty: false);
            SyncProjections(result.Candidates);
            NotifyResults();
            if (textChanged) FetchSuggestions(text);
        }

        private void ShowValidation(string? error, bool empty)
        {
            ValidationErrorMessage = error;
            if (empty)
            {
                ValidationBrush = (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"];
                ValidationIcon = SearchGlyph;
            }
            else if (error == null)
            {
                ValidationBrush = (Brush)Resources["ValidationSuccessBrush"];
                ValidationIcon = CheckGlyph;
            }
            else
            {
                ValidationBrush = (Brush)Resources["ValidationErrorBrush"];
                ValidationIcon = ErrorGlyph;
            }
        }

        private void NotifyResults()
        {
            OnPropertyChanged(nameof(MatchCountText));
            OnPropertyChanged(nameof(EvaluatedText));
            OnPropertyChanged(nameof(MatchVisibility));
        }

        private static string Describe(HardwareEntry entry)
            => $"{(entry.Path.Length > 0 ? entry.Path : "(n/a)")} => {FloatToString(entry.Value)}{entry.Unit}";

        /// <summary>Touches only what changed, so the open dropdown isn't reset on every poll.</summary>
        private void SyncProjections(IList<HardwareEntry> source)
        {
            for (int i = 0; i < source.Count; i++)
            {
                var text = Describe(source[i]);
                if (i < _matchingPaths.Count)
                {
                    if (!string.Equals(_matchingPaths[i], text, StringComparison.Ordinal)) _matchingPaths[i] = text;
                }
                else
                {
                    _matchingPaths.Add(text);
                }
            }
            while (_matchingPaths.Count > source.Count) _matchingPaths.RemoveAt(_matchingPaths.Count - 1);
        }

        private async void FetchSuggestions(string text)
        {
            var client = Client;
            if (client == null || _fetchingSuggestions) return;
            _fetchingSuggestions = true;
            try
            {
                var suggestions = await client.SuggestAsync(text);
                _suggestions = suggestions;
                _suggestionsText = text;
            }
            catch (Exception) { }
            finally
            {
                _fetchingSuggestions = false;
            }
            // The text moved on while this request was in flight (including to blank):
            // ask again for what's in the box now.
            // (Compared with the requested text, not the cache, so a failed request
            // doesn't retry in a loop.)
            if (text != _pathPattern)
            {
                FetchSuggestions(_pathPattern);
            }
            else if (ChevronFlyout.IsOpen)
            {
                // The menu opened before this answer arrived; replace its placeholder.
                PopulateFlyout();
            }
        }

        // ---- event handlers -----------------------------------------------------------

        private void SuggestBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
        {
            // Only user typing should pop the list open; programmatic changes stay silent.
            if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
            PathPattern = sender.Text;
            sender.IsSuggestionListOpen = _matchingPaths.Count > 0;
        }

        /// <summary>Strips the " => value" display suffix and puts the bare path in the box.</summary>
        private void AcceptSuggestion(string chosen)
        {
            var idx = chosen.IndexOf(" => ", StringComparison.Ordinal);
            if (idx > -1) chosen = chosen.Substring(0, idx);
            PathPattern = chosen;
        }

        private void SuggestBox_SuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
        {
            if (args.SelectedItem is string chosen) AcceptSuggestion(chosen);
        }

        private void SuggestBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
        {
            if (args.ChosenSuggestion is string chosen) AcceptSuggestion(chosen);
        }

        /// <summary>On leaving the box, show the expression as the service prints it (if it's valid).</summary>
        private void SuggestBox_LostFocus(object sender, RoutedEventArgs e)
        {
            if (_lastText != _pathPattern || !_last.IsValid) return;
            var canonical = _last.Canonical;
            if (string.IsNullOrEmpty(canonical) || canonical == _pathPattern) return;
            PathPattern = canonical;
        }

        // ---- suggestion menu ------------------------------------------------------------

        private MenuFlyoutHeader MakeHeader(string text) => new()
        {
            Text = text,
            // Assigned by key: the flyout renders in a popup outside this control's
            // visual tree and would never resolve an implicit style.
            Style = (Style)Resources["MenuFlyoutHeaderStyle"]
        };

        private MenuFlyoutItem MakeItem(Suggestion suggestion)
        {
            var item = new MenuFlyoutItem { Text = suggestion.Action };
            ToolTipService.SetToolTip(item, suggestion.Description);
            var expression = suggestion.Expression;
            item.Click += (s, e) =>
            {
                SuggestBox.Text = expression;
                PathPattern = expression;
                SuggestBox.Focus(FocusState.Programmatic);
            };
            return item;
        }

        /// <summary>Uncategorized items first, in order, then one submenu per category, alphabetical.</summary>
        private List<MenuFlyoutItemBase> BuildGroupItems(IEnumerable<Suggestion> suggestions)
        {
            var all = suggestions.ToList();
            var items = new List<MenuFlyoutItemBase>();
            foreach (var s in all.Where(s => string.IsNullOrWhiteSpace(s.Category))) items.Add(MakeItem(s));
            var categorized = all
                .Where(s => !string.IsNullOrWhiteSpace(s.Category))
                .GroupBy(s => s.Category.Trim(), StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase);
            foreach (var group in categorized)
            {
                var sub = new MenuFlyoutSubItem { Text = group.Key };
                foreach (var s in group) sub.Items.Add(MakeItem(s));
                items.Add(sub);
            }
            return items;
        }

        private void ChevronFlyout_Opening(object sender, object e)
        {
            if (_suggestionsText != _pathPattern) FetchSuggestions(_pathPattern);
            PopulateFlyout();
        }

        /// <summary>
        /// Fills the menu from the cached suggestions, but only if they were fetched for
        /// the text currently in the box. Otherwise it shows a placeholder, and
        /// <see cref="FetchSuggestions"/> calls this again when the answer arrives.
        /// </summary>
        private void PopulateFlyout()
        {
            ChevronFlyout.Items.Clear();
            if (_suggestionsText != _pathPattern)
            {
                ChevronFlyout.Items.Add(new MenuFlyoutItem { Text = "Loading suggestions...", IsEnabled = false });
                return;
            }

            // The service lists suggestions group by group, in menu order: each
            // provider, the expression transforms (no header), then the unions.
            var groups = new List<(string Header, List<Suggestion> Items)>();
            foreach (var s in _suggestions)
            {
                if (groups.Count == 0 || groups[^1].Header != s.Group) groups.Add((s.Group, []));
                groups[^1].Items.Add(s);
            }
            foreach (var (header, items) in groups)
            {
                var groupItems = BuildGroupItems(items);
                if (groupItems.Count == 0) continue;
                if (ChevronFlyout.Items.Count > 0) ChevronFlyout.Items.Add(new MenuFlyoutSeparator());
                if (!string.IsNullOrEmpty(header)) ChevronFlyout.Items.Add(MakeHeader(header));
                foreach (var item in groupItems) ChevronFlyout.Items.Add(item);
            }
            if (ChevronFlyout.Items.Count == 0)
            {
                ChevronFlyout.Items.Add(new MenuFlyoutItem { Text = "No suggestions available", IsEnabled = false });
            }
        }

        private T? FindDescendant<T>(DependencyObject parent) where T : DependencyObject
        {
            int childCount = VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < childCount; i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is T result) return result;
                var descendant = FindDescendant<T>(child);
                if (descendant != null) return descendant;
            }
            return null;
        }

        private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
