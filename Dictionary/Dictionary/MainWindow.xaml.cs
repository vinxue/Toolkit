using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Navigation;
using System.Windows.Threading;
using DictionaryApp.Core;
using DictionaryApp.Services;
using Microsoft.Win32;

namespace DictionaryApp
{
    public partial class MainWindow : Window
    {
        private readonly StarDictService _dictService = new();
        private readonly DispatcherTimer _searchDebounceTimer;
        private readonly DispatcherTimer _statusTimer;
        private readonly DispatcherTimer _copyResetTimer;
        private readonly DispatcherTimer _speakPulseTimer;

        private TrayIcon? _tray;
        private GlobalHotkeyManager? _hotkeys;
        private SelectionPopupWindow? _selectionPopup;
        private SettingsWindow? _settingsWindow;
        private ScrollViewer? _suggestionScrollViewer;
        private DictEntry? _currentEntry;
        private DictSuggestion? _featuredWord;
        private DateOnly _featuredDate;
        private string? _lastAnimatedWord;
        private int _queryVersion;
        private int _selectionPreviewVersion;
        private bool? _lastLayoutHasInput;
        private bool _suppressSearchTextChanged;
        private bool _suppressSuggestionSelection;
        private bool _isSelectingDb;
        private bool _exiting;

        public MainWindow()
        {
            InitializeComponent();

            _searchDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            _searchDebounceTimer.Tick += SearchDebounceTimer_Tick;

            _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.2) };
            _statusTimer.Tick += (_, _) =>
            {
                _statusTimer.Stop();
                StatusBanner.Visibility = Visibility.Collapsed;
            };

            _copyResetTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.6) };
            _copyResetTimer.Tick += (_, _) =>
            {
                _copyResetTimer.Stop();
                ResetCopyVisualState();
            };

            _speakPulseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(550) };
            _speakPulseTimer.Tick += (_, _) =>
            {
                _speakPulseTimer.Stop();
                SpeakIconText.Text = "\uE767";
            };

            Application.Current.SessionEnding += (_, _) => _exiting = true;
            Activated += (_, _) => RefreshDailyWordIfNewDay();
            IsVisibleChanged += (_, _) =>
            {
                if (!IsVisible)
                {
                    SetDropdownOpen(false);
                }
            };

            ReloadDatabase();
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;

            Loaded += (_, _) =>
            {
                ApplyWordmarkThemeBrush();
                SearchBox.Focus();
                SearchBox.SelectAll();
            };
        }

        private bool IsDropdownOpen => SuggestionDropdown.Visibility == Visibility.Visible;

        private void SetDropdownOpen(bool open) =>
            SuggestionDropdown.Visibility = open ? Visibility.Visible : Visibility.Collapsed;

        private void ResetSuggestionScroll()
        {
            _suggestionScrollViewer ??= FindDescendantScrollViewer(SuggestionList);
            _suggestionScrollViewer?.ScrollToTop();
            if (SuggestionList.Items.Count > 0)
            {
                SuggestionList.ScrollIntoView(SuggestionList.Items[0]);
            }
        }

        private static ScrollViewer? FindDescendantScrollViewer(DependencyObject root)
        {
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(root, i);
                if (child is ScrollViewer sv)
                {
                    return sv;
                }

                if (FindDescendantScrollViewer(child) is ScrollViewer nested)
                {
                    return nested;
                }
            }

            return null;
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);

            _tray = new TrayIcon(this, "Dictionary");
            _tray.Selected += ShowAndFocusSearch;
            _tray.RegistrationFailed += ShowAndFocusSearch;
            _tray.ContextRequested += (x, y) => TrayMenu.Show((ContextMenu)FindResource("TrayContextMenu"), x, y);

            _hotkeys = new GlobalHotkeyManager(this);
            _hotkeys.TogglePressed += OnToggleHotkeyPressed;
            _hotkeys.SelectionPressed += OnSelectionHotkeyPressed;
            ApplyConfiguredHotkeys(showWarningOnConflict: true);
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (!_exiting && _tray is { IsAdded: true })
            {
                e.Cancel = true;
                SetDropdownOpen(false);
                Hide();
                return;
            }

            base.OnClosing(e);
        }

        protected override void OnClosed(EventArgs e)
        {
            SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
            _searchDebounceTimer.Stop();
            _statusTimer.Stop();
            _copyResetTimer.Stop();
            _speakPulseTimer.Stop();
            SetDropdownOpen(false);
            _settingsWindow?.Close();
            _selectionPopup?.Close();
            _hotkeys?.Dispose();
            _tray?.Dispose();
            _dictService.Dispose();
            base.OnClosed(e);
        }

        public void StartInTray()
        {
            new WindowInteropHelper(this).EnsureHandle();
            if (_tray is not { IsAdded: true })
            {
                Show();
            }
        }

        public void ShowAndFocusSearch()
        {
            if (!IsVisible)
            {
                Show();
            }

            if (WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Normal;
            }

            if (_settingsWindow is { IsLoaded: true })
            {
                _settingsWindow.Activate();
                return;
            }

            if (!Activate())
            {
                Topmost = true;
                Topmost = false;
            }

            SearchBox.Focus();
            SearchBox.SelectAll();
        }

        private void OnToggleHotkeyPressed()
        {
            if (_settingsWindow is { IsLoaded: true })
            {
                _settingsWindow.Activate();
                return;
            }

            if (IsVisible && IsActive && WindowState != WindowState.Minimized)
            {
                SetDropdownOpen(false);
                Hide();
            }
            else
            {
                _selectionPopup?.Hide();
                ShowAndFocusSearch();
            }
        }

        private async void OnSelectionHotkeyPressed()
        {
            if (!_dictService.IsLoaded)
            {
                ShowAndFocusSearch();
                return;
            }

            string? selected = await SelectionExtractor.CaptureSelectedTextAsync();
            if (string.IsNullOrWhiteSpace(selected))
            {
                return;
            }

            string cleaned = StarDictParser.CleanQuery(selected);
            if (string.IsNullOrEmpty(cleaned))
            {
                return;
            }

            LookupResult result = await Task.Run(() => _dictService.Query(cleaned, maxSuggestions: 5, includePhrases: false));

            _selectionPopup ??= new SelectionPopupWindow(_dictService, word =>
            {
                ShowAndFocusSearch();
                SelectWordWithoutDropdown(word);
            });

            _selectionPopup.ShowAtCursor(result);
        }

        private void ApplyConfiguredHotkeys(bool showWarningOnConflict)
        {
            if (_hotkeys is null)
            {
                return;
            }

            var cfg = ConfigStore.Config;
            var (toggleOk, selectionOk) = _hotkeys.ApplyBindings(cfg.ToggleHotkey, cfg.SelectionHotkey);

            if (showWarningOnConflict && (!toggleOk || !selectionOk))
            {
                var failed = new List<string>(2);
                if (!toggleOk && cfg.ToggleHotkey.IsEnabled) failed.Add(cfg.ToggleHotkey.FormatDisplay());
                if (!selectionOk && cfg.SelectionHotkey.IsEnabled) failed.Add(cfg.SelectionHotkey.FormatDisplay());
                ShowStatus($"Shortcut in use by another app: {string.Join(", ", failed)}.", autoHide: true);
            }
        }

        private void ReloadDatabase()
        {
            string? customPath = ConfigStore.Config.CustomDatabasePath;
            string targetPath = AppPaths.ResolveDatabasePath(customPath);
            bool hasCustom = !string.IsNullOrWhiteSpace(customPath);

            ExpectedDbPathText.Text = targetPath;
            MissingDbDescText.Text = hasCustom
                ? "The configured dictionary file could not be opened. Select another stardict.db file, or reset to the default data folder:"
                : "Place stardict.db inside the portable data folder below, or select an existing dictionary file anywhere on disk:";
            ResetDbDefaultButton.Visibility = hasCustom ? Visibility.Visible : Visibility.Collapsed;
            OpenDataFolderButton.Visibility = hasCustom ? Visibility.Collapsed : Visibility.Visible;

            bool ok = _dictService.TryLoad(targetPath);
            if (!ok)
            {
                _currentEntry = null;
            }

            _featuredDate = DateOnly.FromDateTime(DateTime.Today);
            _featuredWord = ok ? _dictService.GetFeaturedWord(randomize: false) : null;
            BindFeaturedWord(_featuredWord, isDaily: true);
            _lastLayoutHasInput = null;
            UpdateViewMode();

            if (ok && !string.IsNullOrWhiteSpace(SearchBox.Text))
            {
                _ = ExecuteLookupAsync(SearchBox.Text, openDropdown: false);
            }
        }

        private async void RefreshDailyWordIfNewDay()
        {
            if (!_dictService.IsLoaded)
            {
                return;
            }

            DateOnly today = DateOnly.FromDateTime(DateTime.Today);
            if (today == _featuredDate)
            {
                return;
            }

            _featuredDate = today;
            DictSuggestion? daily = await Task.Run(() => _dictService.GetFeaturedWord(randomize: false));
            if (daily is not null && today == _featuredDate)
            {
                _featuredWord = daily;
                BindFeaturedWord(daily, isDaily: true);
            }
        }

        private void BindFeaturedWord(DictSuggestion? featured, bool isDaily)
        {
            if (featured is null)
            {
                DailyWordCard.Visibility = Visibility.Collapsed;
                return;
            }

            DailyBadgeText.Text = isDaily ? "Daily" : "Explore";
            DailyWordText.Text = featured.Word;
            DailyPhoneticText.Text = featured.HasPhonetic ? $"/{featured.Phonetic}/" : string.Empty;
            DailyPhoneticText.Visibility = featured.HasPhonetic ? Visibility.Visible : Visibility.Collapsed;
            DailySummaryText.Text = featured.Summary;

            if (_dictService.IsLoaded && string.IsNullOrWhiteSpace(SearchBox.Text))
            {
                DailyWordCard.Visibility = Visibility.Visible;
            }
        }

        private void DailyWordButton_Click(object sender, RoutedEventArgs e)
        {
            if (_featuredWord is not null)
            {
                SelectWordWithoutDropdown(_featuredWord.Word);
            }
        }

        private async void ShuffleDailyWord_Click(object sender, RoutedEventArgs e)
        {
            if (!_dictService.IsLoaded)
            {
                return;
            }

            string? current = _featuredWord?.Word;
            DictSuggestion? next = await Task.Run(() => _dictService.GetFeaturedWord(randomize: true, excludeWord: current));
            if (next is null)
            {
                return;
            }

            _featuredWord = next;
            BindFeaturedWord(next, isDaily: false);

            if (SystemParameters.ClientAreaAnimation)
            {
                DailyWordButton.BeginAnimation(
                    OpacityProperty,
                    new DoubleAnimation(0.35, 1.0, TimeSpan.FromMilliseconds(160))
                    {
                        EasingFunction = new SineEase { EasingMode = EasingMode.EaseOut },
                    });
            }
        }

        private void UpdateViewMode()
        {
            if (!_dictService.IsLoaded)
            {
                _lastLayoutHasInput = null;
                SetDropdownOpen(false);
                SearchWorkspace.Visibility = Visibility.Collapsed;
                MissingDbPanel.Visibility = Visibility.Visible;
                return;
            }

            MissingDbPanel.Visibility = Visibility.Collapsed;
            SearchWorkspace.Visibility = Visibility.Visible;

            bool hasInput = !string.IsNullOrWhiteSpace(SearchBox.Text);
            if (!hasInput)
            {
                SetDropdownOpen(false);
            }

            if (_lastLayoutHasInput == hasInput)
            {
                return;
            }

            bool animateTransition = _lastLayoutHasInput is not null && SystemParameters.ClientAreaAnimation;
            _lastLayoutHasInput = hasInput;

            if (!hasInput)
            {
                _lastAnimatedWord = null;
                TopSpacerRow.Height = new GridLength(1, GridUnitType.Star);
                BodyRow.Height = new GridLength(2.0, GridUnitType.Star);
                HeroHeader.Visibility = Visibility.Visible;
                DailyWordCard.Visibility = _featuredWord is not null ? Visibility.Visible : Visibility.Collapsed;

                SearchContainer.MaxWidth = 430;
                SearchContainer.Height = 44;
                SearchContainer.CornerRadius = new CornerRadius(10);
                SearchContainer.Padding = new Thickness(14, 0, 8, 0);
                SearchContainer.Margin = new Thickness(0);

                ResultPanel.Visibility = Visibility.Collapsed;

                if (animateTransition)
                {
                    HeroHeader.BeginAnimation(
                        OpacityProperty,
                        new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(160))
                        {
                            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                        });
                }
            }
            else
            {
                TopSpacerRow.Height = new GridLength(0);
                BodyRow.Height = new GridLength(1, GridUnitType.Star);
                HeroHeader.Visibility = Visibility.Collapsed;
                DailyWordCard.Visibility = Visibility.Collapsed;

                SearchContainer.MaxWidth = double.PositiveInfinity;
                SearchContainer.Height = 40;
                SearchContainer.CornerRadius = new CornerRadius(8);
                SearchContainer.Padding = new Thickness(12, 0, 6, 0);
                SearchContainer.Margin = new Thickness(0, 0, 0, 12);

                ResultPanel.Visibility = Visibility.Visible;
            }
        }

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            bool isEmpty = string.IsNullOrEmpty(SearchBox.Text);
            SearchPlaceholder.Visibility = isEmpty ? Visibility.Visible : Visibility.Collapsed;
            ClearSearchButton.Visibility = isEmpty ? Visibility.Collapsed : Visibility.Visible;

            if (_suppressSearchTextChanged)
            {
                return;
            }

            _searchDebounceTimer.Stop();

            if (!_dictService.IsLoaded)
            {
                UpdateViewMode();
                return;
            }

            if (string.IsNullOrWhiteSpace(SearchBox.Text))
            {
                _queryVersion++;
                _selectionPreviewVersion++;
                _currentEntry = null;
                SuggestionList.ItemsSource = null;
                ResetSuggestionScroll();
                SetDropdownOpen(false);
                UpdateViewMode();
                return;
            }

            UpdateViewMode();
            _searchDebounceTimer.Start();
        }

        private void SearchBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            SearchContainer.SetResourceReference(Border.BorderBrushProperty, "AccentFillColorDefaultBrush");
            SearchGlyph.SetResourceReference(TextBlock.ForegroundProperty, "AccentTextFillColorPrimaryBrush");
        }

        private void SearchBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            SearchContainer.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
            SearchGlyph.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        }

        private void SearchDebounceTimer_Tick(object? sender, EventArgs e)
        {
            _searchDebounceTimer.Stop();
            _ = ExecuteLookupAsync(SearchBox.Text, openDropdown: true);
        }

        private async Task ExecuteLookupAsync(string rawQuery, bool openDropdown)
        {
            int version = ++_queryVersion;
            _selectionPreviewVersion++;
            LookupResult result = await Task.Run(() => _dictService.Query(rawQuery, maxSuggestions: 10));
            if (version != _queryVersion)
            {
                return;
            }

            RenderLookupResult(result, openDropdown);
        }

        private void RenderLookupResult(LookupResult result, bool openDropdown)
        {
            _suppressSuggestionSelection = true;
            try
            {
                SuggestionList.ItemsSource = result.Suggestions;

                bool hasRelatedCandidates = result.Suggestions.Count > 1
                    || (result.Suggestions.Count == 1 && result.ExactEntry is null);

                bool canShowDropdown = openDropdown && IsVisible && IsActive && SearchBox.IsKeyboardFocusWithin;
                SetDropdownOpen(canShowDropdown && hasRelatedCandidates);
                ResetSuggestionScroll();

                DictEntry? entryToDisplay = result.ExactEntry;
                if (entryToDisplay is null && result.CompoundParts.Count == 0 && result.Suggestions.Count > 0)
                {
                    SuggestionList.SelectedIndex = 0;
                    entryToDisplay = result.FallbackSuggestionEntry;
                }
                else if (entryToDisplay is not null && hasRelatedCandidates)
                {
                    int matchIdx = -1;
                    for (int i = 0; i < result.Suggestions.Count; i++)
                    {
                        if (string.Equals(result.Suggestions[i].Word, entryToDisplay.Word, StringComparison.OrdinalIgnoreCase))
                        {
                            matchIdx = i;
                            break;
                        }
                    }

                    SuggestionList.SelectedIndex = matchIdx;
                }
                else
                {
                    SuggestionList.SelectedIndex = -1;
                }

                DisplayEntry(entryToDisplay);

                if (entryToDisplay is null && result.CompoundParts.Count > 0)
                {
                    CompoundItemsControl.ItemsSource = result.CompoundParts;
                    CompoundCard.Visibility = Visibility.Visible;
                }
                else
                {
                    CompoundCard.Visibility = Visibility.Collapsed;
                }

                NoResultCard.Visibility = entryToDisplay is null && result.Suggestions.Count == 0 && result.CompoundParts.Count == 0
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }
            finally
            {
                _suppressSuggestionSelection = false;
            }
        }

        private void DisplayEntry(DictEntry? entry)
        {
            _currentEntry = entry;
            _copyResetTimer.Stop();
            ResetCopyVisualState();
            ResultPanel.ScrollToTop();

            if (entry is null)
            {
                EntryCard.Visibility = Visibility.Collapsed;
                return;
            }

            EntryCard.Visibility = Visibility.Visible;
            EntryWordText.Text = entry.Word;
            EntryPhoneticText.Text = entry.FormattedPhonetic;

            TranslationsItemsControl.ItemsSource = entry.Translations;
            TranslationsItemsControl.Visibility = entry.HasTranslations ? Visibility.Visible : Visibility.Collapsed;

            InflectionsItemsControl.ItemsSource = entry.Inflections;
            InflectionsPanel.Visibility = entry.HasInflections ? Visibility.Visible : Visibility.Collapsed;

            CommonPhrasesItemsControl.ItemsSource = entry.CommonPhrases;
            CommonPhrasesPanel.Visibility = entry.HasCommonPhrases ? Visibility.Visible : Visibility.Collapsed;

            DefinitionsItemsControl.ItemsSource = entry.StructuredDefinitions;
            DefinitionsPanel.Visibility = entry.HasDefinitions ? Visibility.Visible : Visibility.Collapsed;
            DefinitionsExpander.IsExpanded = !entry.HasTranslations && entry.HasDefinitions;

            if (SystemParameters.ClientAreaAnimation &&
                !string.Equals(_lastAnimatedWord, entry.Word, StringComparison.OrdinalIgnoreCase))
            {
                _lastAnimatedWord = entry.Word;
                var duration = TimeSpan.FromMilliseconds(160);
                var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
                ResultContentHost.BeginAnimation(OpacityProperty, new DoubleAnimation(0.35, 1.0, duration) { EasingFunction = ease });
                ResultShiftTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(8, 0, duration) { EasingFunction = ease });
            }
        }

        private async void SuggestionList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressSuggestionSelection || SuggestionList.SelectedItem is not DictSuggestion suggestion)
            {
                return;
            }

            int previewVersion = ++_selectionPreviewVersion;
            string selectedWord = suggestion.Word;
            DictEntry? entry = await Task.Run(() => _dictService.LookupWord(selectedWord, includePhrases: true));
            if (previewVersion != _selectionPreviewVersion || entry is null)
            {
                return;
            }

            DisplayEntry(entry);
            CompoundCard.Visibility = Visibility.Collapsed;
            NoResultCard.Visibility = Visibility.Collapsed;
        }

        private void SuggestionItem_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (sender is ListBoxItem { DataContext: DictSuggestion suggestion })
            {
                SelectWordWithoutDropdown(suggestion.Word);
                SearchBox.Focus();
                e.Handled = true;
            }
        }

        private void SelectWordWithoutDropdown(string word)
        {
            string target = StarDictParser.CleanQuery(word);
            if (string.IsNullOrEmpty(target))
            {
                return;
            }

            SetDropdownOpen(false);
            SetSearchTextSilently(target);
            UpdateViewMode();
            _ = ExecuteLookupAsync(target, openDropdown: false);
        }

        private void SetSearchTextSilently(string text)
        {
            _suppressSearchTextChanged = true;
            try
            {
                SearchBox.Text = text;
                SearchBox.CaretIndex = text.Length;
                SearchPlaceholder.Visibility = string.IsNullOrEmpty(text) ? Visibility.Visible : Visibility.Collapsed;
                ClearSearchButton.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
            }
            finally
            {
                _suppressSearchTextChanged = false;
            }
        }

        private void WordChip_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement { Tag: string word })
            {
                SelectWordWithoutDropdown(word);
            }
        }

        private void ClearSearchButton_Click(object sender, RoutedEventArgs e)
        {
            SetDropdownOpen(false);
            SearchBox.Clear();
            SearchBox.Focus();
        }

        private void SpeakButton_Click(object sender, RoutedEventArgs e) => SpeakCurrentEntry();

        private void SpeakCurrentEntry()
        {
            if (_currentEntry is null)
            {
                return;
            }

            SpeechService.Speak(_currentEntry.Word);
            SpeakIconText.Text = "\uE995";
            _speakPulseTimer.Stop();
            _speakPulseTimer.Start();
        }

        private void CopyButton_Click(object sender, RoutedEventArgs e) => CopyCurrentEntry();

        private void ResetCopyVisualState()
        {
            CopyIconText.Text = "\uE8C8";
            CopyIconText.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
            CopyLabelText.Text = "Copy";
            CopyLabelText.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        }

        private void CopyCurrentEntry()
        {
            if (_currentEntry is null)
            {
                return;
            }

            string content = !string.IsNullOrWhiteSpace(_currentEntry.RawTranslation)
                ? _currentEntry.RawTranslation
                : string.Join(Environment.NewLine, _currentEntry.Definitions);

            if (string.IsNullOrWhiteSpace(content))
            {
                content = _currentEntry.Word;
            }

            try
            {
                Clipboard.SetDataObject(content, copy: true);
                var successBrush = (Brush)FindResource("SuccessCheckBrush");
                CopyIconText.Text = "\uE73E";
                CopyIconText.Foreground = successBrush;
                CopyLabelText.Text = "Copied";
                CopyLabelText.Foreground = successBrush;
                _copyResetTimer.Stop();
                _copyResetTimer.Start();
                ShowStatus($"Copied translation for \"{_currentEntry.Word}\".", autoHide: true);
            }
            catch (COMException)
            {
            }
        }

        private void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (IsDropdownOpen && !SearchContainer.IsMouseOver && !SuggestionDropdown.IsMouseOver)
            {
                SetDropdownOpen(false);
            }
        }

        private void Content_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState != MouseButtonState.Pressed || WindowState != WindowState.Normal)
            {
                return;
            }

            if (SearchContainer.IsMouseOver)
            {
                if (!SearchBox.IsKeyboardFocusWithin)
                {
                    SearchBox.Focus();
                }

                return;
            }

            if (SuggestionDropdown.IsVisible && SuggestionDropdown.IsMouseOver)
            {
                return;
            }

            if (IsInteractiveElement(e.OriginalSource as DependencyObject))
            {
                return;
            }

            DragMove();
        }

        private static bool IsInteractiveElement(DependencyObject? source)
        {
            DependencyObject? current = source;
            while (current is not null)
            {
                if (current is ButtonBase or TextBoxBase or ListBoxItem or ScrollBar or Thumb or Hyperlink)
                {
                    return true;
                }

                current = current is ContentElement ce
                    ? ContentOperations.GetParent(ce) ?? LogicalTreeHelper.GetParent(ce)
                    : VisualTreeHelper.GetParent(current);
            }

            return false;
        }

        private void Window_Deactivated(object sender, EventArgs e)
        {
            SetDropdownOpen(false);
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                if (IsDropdownOpen)
                {
                    SetDropdownOpen(false);
                    e.Handled = true;
                }
                else if (!string.IsNullOrEmpty(SearchBox.Text))
                {
                    SearchBox.Clear();
                    SearchBox.Focus();
                    e.Handled = true;
                }
                else if (_tray is { IsAdded: true })
                {
                    Hide();
                    e.Handled = true;
                }

                return;
            }

            if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.OemComma)
            {
                OpenSettingsWindow();
                e.Handled = true;
                return;
            }

            if (Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.L or Key.F)
            {
                SearchBox.Focus();
                SearchBox.SelectAll();
                e.Handled = true;
                return;
            }

            if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.P)
            {
                if (_currentEntry is not null)
                {
                    SpeakCurrentEntry();
                    e.Handled = true;
                }

                return;
            }

            if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.C)
            {
                CopyCurrentEntry();
                e.Handled = true;
                return;
            }

            if (ResultPanel.Visibility == Visibility.Visible && SuggestionList.Items.Count > 0 &&
                (e.Key == Key.Down || e.Key == Key.Up))
            {
                if (!IsDropdownOpen)
                {
                    SetDropdownOpen(true);
                }

                if (e.Key == Key.Down)
                {
                    int next = SuggestionList.SelectedIndex < SuggestionList.Items.Count - 1
                        ? SuggestionList.SelectedIndex + 1
                        : 0;
                    SuggestionList.SelectedIndex = next;
                }
                else
                {
                    int prev = SuggestionList.SelectedIndex > 0
                        ? SuggestionList.SelectedIndex - 1
                        : SuggestionList.Items.Count - 1;
                    SuggestionList.SelectedIndex = prev;
                }

                SuggestionList.ScrollIntoView(SuggestionList.SelectedItem);
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Enter)
            {
                if (IsDropdownOpen && SuggestionList.SelectedItem is DictSuggestion selected)
                {
                    SelectWordWithoutDropdown(selected.Word);
                    e.Handled = true;
                }
                else if (!string.IsNullOrWhiteSpace(SearchBox.Text))
                {
                    _searchDebounceTimer.Stop();
                    SetDropdownOpen(false);
                    _ = ExecuteLookupAsync(SearchBox.Text, openDropdown: false);
                    e.Handled = true;
                }
            }
        }

        private void TrayOpen_Click(object sender, RoutedEventArgs e) => ShowAndFocusSearch();

        private void SettingsButton_Click(object sender, RoutedEventArgs e) => OpenSettingsWindow();

        private void OpenSettingsWindow()
        {
            SetDropdownOpen(false);

            if (_settingsWindow is { IsLoaded: true })
            {
                _settingsWindow.Activate();
                return;
            }

            _settingsWindow = new SettingsWindow(
                isDbLoaded: () => _dictService.IsLoaded,
                getActiveDbPath: () => AppPaths.ResolveDatabasePath(ConfigStore.Config.CustomDatabasePath),
                getHotkeyStatus: () => (_hotkeys?.IsToggleRegistered ?? false, _hotkeys?.IsSelectionRegistered ?? false),
                suspendHotkeys: () => _hotkeys?.UnregisterAll(),
                applyHotkeys: (toggle, selection) => _hotkeys?.ApplyBindings(toggle, selection) ?? (true, true),
                selectDatabaseAsync: SelectDatabaseInteractiveAsync,
                resetDatabaseToDefault: ResetDatabaseToDefault,
                exitApplication: ExitApplication)
            {
                Owner = this,
            };
            _settingsWindow.Closed += (_, _) => _settingsWindow = null;
            _settingsWindow.ShowDialog();

            if (!_exiting && _dictService.IsLoaded)
            {
                SearchBox.Focus();
            }
        }

        private async void SelectDatabase_Click(object sender, RoutedEventArgs e) =>
            await SelectDatabaseInteractiveAsync(this);

        private void ResetDatabase_Click(object sender, RoutedEventArgs e) =>
            ResetDatabaseToDefault();

        private void ResetDatabaseToDefault()
        {
            ConfigStore.Config.CustomDatabasePath = null;
            ConfigStore.Save();
            ReloadDatabase();
        }

        private async Task<(bool Success, string? ErrorMessage)> SelectDatabaseInteractiveAsync(Window dialogOwner)
        {
            if (_isSelectingDb)
            {
                return (false, null);
            }

            SetDropdownOpen(false);
            string currentTarget = AppPaths.ResolveDatabasePath(ConfigStore.Config.CustomDatabasePath);
            string? initialDir = Path.GetDirectoryName(currentTarget);

            var dialog = new OpenFileDialog
            {
                Title = "Select stardict.db Dictionary File",
                Filter = "SQLite Dictionary (stardict.db;*.db;*.sqlite)|stardict.db;*.db;*.sqlite|All Files (*.*)|*.*",
                CheckFileExists = true,
                InitialDirectory = !string.IsNullOrEmpty(initialDir) && Directory.Exists(initialDir)
                    ? initialDir
                    : AppContext.BaseDirectory,
            };

            if (dialog.ShowDialog(dialogOwner) != true || string.IsNullOrWhiteSpace(dialog.FileName))
            {
                return (false, null);
            }

            string selectedFile = Path.GetFullPath(dialog.FileName);
            bool ownerIsMain = ReferenceEquals(dialogOwner, this);

            _isSelectingDb = true;
            SelectDbButton.IsEnabled = false;
            try
            {
                // Validate schema and prepared statements in read-only mode before switching active database path.
                string? validationError = null;
                bool isValid = await Task.Run(() =>
                {
                    using var validator = new StarDictService();
                    bool ok = validator.TryLoad(selectedFile);
                    validationError = validator.LastError;
                    return ok;
                });

                if (!isValid)
                {
                    string invalidMsg = $"Invalid StarDict database: {validationError ?? "Incompatible schema."}";
                    if (ownerIsMain)
                    {
                        ShowStatus(invalidMsg, autoHide: false);
                    }

                    return (false, invalidMsg);
                }

                ConfigStore.Config.CustomDatabasePath = AppPaths.IsDefaultDatabasePath(selectedFile)
                    ? null
                    : selectedFile;
                ConfigStore.Save();
                ReloadDatabase();

                if (_dictService.IsLoaded)
                {
                    string label = ConfigStore.Config.CustomDatabasePath is null
                        ? "data\\stardict.db"
                        : Path.GetFileName(selectedFile);
                    ShowStatus($"Dictionary active: {label}.", autoHide: true);
                    if (ownerIsMain)
                    {
                        SearchBox.Focus();
                    }

                    return (true, null);
                }

                string loadErr = _dictService.LastError ?? "Failed to open dictionary.";
                if (ownerIsMain)
                {
                    ShowStatus(loadErr, autoHide: false);
                }

                return (false, loadErr);
            }
            finally
            {
                _isSelectingDb = false;
                SelectDbButton.IsEnabled = true;
            }
        }

        private void ReloadDatabase_Click(object sender, RoutedEventArgs e) => ReloadDatabase();

        private void OpenDataFolder_Click(object sender, RoutedEventArgs e) => AppPaths.OpenDataFolder();

        private void DatabaseDownloadLink_RequestNavigate(object sender, RequestNavigateEventArgs e)
        {
            AppPaths.OpenDatabaseDownloadPage();
            e.Handled = true;
        }

        private void ShowStatus(string message, bool autoHide)
        {
            _statusTimer.Stop();
            StatusText.Text = message;
            StatusBanner.Visibility = Visibility.Visible;
            if (autoHide)
            {
                _statusTimer.Start();
            }
        }

        private void Exit_Click(object sender, RoutedEventArgs e) => ExitApplication();

        private void ExitApplication()
        {
            if (_exiting)
            {
                return;
            }

            _exiting = true;
            Close();
            Application.Current.Shutdown();
        }

        private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e) =>
            Dispatcher.BeginInvoke(ApplyWordmarkThemeBrush);

        private void ApplyWordmarkThemeBrush()
        {
            bool isDark = TryFindResource("TextFillColorPrimaryBrush") is SolidColorBrush primary && primary.Color.R > 128;
            var brush = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0.15),
                EndPoint = new Point(1, 0.85),
            };

            if (isDark)
            {
                brush.GradientStops.Add(new GradientStop(Color.FromRgb(0x38, 0xBD, 0xF8), 0.0));
                brush.GradientStops.Add(new GradientStop(Color.FromRgb(0x63, 0x66, 0xF1), 0.52));
                brush.GradientStops.Add(new GradientStop(Color.FromRgb(0xC0, 0x84, 0xFC), 1.0));
            }
            else
            {
                brush.GradientStops.Add(new GradientStop(Color.FromRgb(0x02, 0x84, 0xC7), 0.0));
                brush.GradientStops.Add(new GradientStop(Color.FromRgb(0x4F, 0x46, 0xE5), 0.52));
                brush.GradientStops.Add(new GradientStop(Color.FromRgb(0x93, 0x33, 0xEA), 1.0));
            }

            brush.Freeze();
            HeroWordmark.Foreground = brush;
        }
    }
}
