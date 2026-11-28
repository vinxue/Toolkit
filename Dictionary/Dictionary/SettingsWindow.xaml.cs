using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Navigation;
using DictionaryApp.Core;
using DictionaryApp.Services;

namespace DictionaryApp
{
    public partial class SettingsWindow : Window
    {
        private readonly Func<bool> _isDbLoaded;
        private readonly Func<string> _getActiveDbPath;
        private readonly Action _suspendHotkeys;
        private readonly Func<HotkeyBinding, HotkeyBinding, (bool ToggleOk, bool SelectionOk)> _applyHotkeys;
        private readonly Func<Window, Task<(bool Success, string? ErrorMessage)>> _selectDatabaseAsync;
        private readonly Action _resetDatabaseToDefault;
        private readonly Action _exitApplication;

        private HotkeyBinding _toggleBinding;
        private HotkeyBinding _selectionBinding;
        private bool _exitingApp;

        public SettingsWindow(
            Func<bool> isDbLoaded,
            Func<string> getActiveDbPath,
            Func<(bool ToggleOk, bool SelectionOk)> getHotkeyStatus,
            Action suspendHotkeys,
            Func<HotkeyBinding, HotkeyBinding, (bool ToggleOk, bool SelectionOk)> applyHotkeys,
            Func<Window, Task<(bool Success, string? ErrorMessage)>> selectDatabaseAsync,
            Action resetDatabaseToDefault,
            Action exitApplication)
        {
            _isDbLoaded = isDbLoaded;
            _getActiveDbPath = getActiveDbPath;
            _suspendHotkeys = suspendHotkeys;
            _applyHotkeys = applyHotkeys;
            _selectDatabaseAsync = selectDatabaseAsync;
            _resetDatabaseToDefault = resetDatabaseToDefault;
            _exitApplication = exitApplication;

            InitializeComponent();

            _toggleBinding = ConfigStore.Config.ToggleHotkey.Clone();
            _selectionBinding = ConfigStore.Config.SelectionHotkey.Clone();

            DataFolderText.Text = AppPaths.DataDirectory;
            RefreshAutoStartState();
            RefreshShortcutBoxes();
            RefreshDbStatus();
            UpdateShortcutConflictDisplay(getHotkeyStatus());

            Closed += (_, _) =>
            {
                if (!_exitingApp)
                {
                    _applyHotkeys(ConfigStore.Config.ToggleHotkey, ConfigStore.Config.SelectionHotkey);
                }
            };
        }

        private void RefreshAutoStartState()
        {
            AutoStartCheckBox.IsChecked = AutoStart.IsEnabled;
            string? otherPath = AutoStart.GetOtherRegisteredPath();
            AutoStartCaptionText.Text = otherPath is null
                ? "Start Dictionary in the notification area when you sign in to Windows."
                : $"Currently registered to another location: {otherPath}";
        }

        private void RefreshShortcutBoxes()
        {
            ToggleShortcutBox.Text = _toggleBinding.FormatDisplay();
            SelectionShortcutBox.Text = _selectionBinding.FormatDisplay();
        }

        private void RefreshDbStatus()
        {
            bool loaded = _isDbLoaded();
            bool hasCustom = !string.IsNullOrWhiteSpace(ConfigStore.Config.CustomDatabasePath);
            DbStatusText.Text = loaded
                ? (hasCustom ? "Loaded (custom location)" : "Loaded (default data\\stardict.db)")
                : "Not loaded — select or place stardict.db";
            DbPathText.Text = _getActiveDbPath();
            ResetDbButton.Visibility = hasCustom ? Visibility.Visible : Visibility.Collapsed;
        }

        private void AutoStartCheckBox_Click(object sender, RoutedEventArgs e)
        {
            bool target = AutoStartCheckBox.IsChecked == true;
            if (!AutoStart.TrySetEnabled(target))
            {
                AutoStartCheckBox.IsChecked = AutoStart.IsEnabled;
                MessageBox.Show(
                    this,
                    "Unable to update the startup setting in the Windows Registry.",
                    "Settings",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }

            RefreshAutoStartState();
        }

        private void ShortcutBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            // Suspend active global hotkeys while recording so pressing an active shortcut does not trigger WM_HOTKEY.
            _suspendHotkeys();
            if (sender is TextBox box)
            {
                box.Text = "Press shortcut...";
            }
        }

        private void ShortcutBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            RefreshShortcutBoxes();
            if (!_exitingApp && !ToggleShortcutBox.IsKeyboardFocused && !SelectionShortcutBox.IsKeyboardFocused)
            {
                var status = _applyHotkeys(ConfigStore.Config.ToggleHotkey, ConfigStore.Config.SelectionHotkey);
                UpdateShortcutConflictDisplay(status);
            }
        }

        private void ToggleShortcutBox_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (TryExitRecordingOnDismissKey(e))
            {
                return;
            }

            if (TryCaptureBinding(e, out HotkeyBinding? captured))
            {
                if (captured!.IsEnabled && _selectionBinding.IsEnabled &&
                    captured.Modifiers == _selectionBinding.Modifiers &&
                    captured.Key == _selectionBinding.Key)
                {
                    ShowShortcutError("Toggle and selection shortcuts cannot use the same key combination.");
                    return;
                }

                _toggleBinding = captured;
                SaveAndValidateHotkeys(reSuspendForFocusedBox: true);
            }
        }

        private void SelectionShortcutBox_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (TryExitRecordingOnDismissKey(e))
            {
                return;
            }

            if (TryCaptureBinding(e, out HotkeyBinding? captured))
            {
                if (captured!.IsEnabled && _toggleBinding.IsEnabled &&
                    captured.Modifiers == _toggleBinding.Modifiers &&
                    captured.Key == _toggleBinding.Key)
                {
                    ShowShortcutError("Toggle and selection shortcuts cannot use the same key combination.");
                    return;
                }

                _selectionBinding = captured;
                SaveAndValidateHotkeys(reSuspendForFocusedBox: true);
            }
        }

        private bool TryExitRecordingOnDismissKey(KeyEventArgs e)
        {
            Key key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (key is Key.Escape or Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
            {
                Keyboard.ClearFocus();
                e.Handled = true;
                return true;
            }

            return false;
        }

        private void ClearToggle_Click(object sender, RoutedEventArgs e)
        {
            _toggleBinding = new HotkeyBinding();
            SaveAndValidateHotkeys(reSuspendForFocusedBox: false);
        }

        private void ClearSelection_Click(object sender, RoutedEventArgs e)
        {
            _selectionBinding = new HotkeyBinding();
            SaveAndValidateHotkeys(reSuspendForFocusedBox: false);
        }

        private void ResetShortcuts_Click(object sender, RoutedEventArgs e)
        {
            _toggleBinding = new HotkeyBinding { Modifiers = ModifierKeys.Alt, Key = Key.D };
            _selectionBinding = new HotkeyBinding { Modifiers = ModifierKeys.Control | ModifierKeys.Alt, Key = Key.D };
            SaveAndValidateHotkeys(reSuspendForFocusedBox: false);
        }

        private void SaveAndValidateHotkeys(bool reSuspendForFocusedBox)
        {
            RefreshShortcutBoxes();
            ConfigStore.Config.ToggleHotkey = _toggleBinding.Clone();
            ConfigStore.Config.SelectionHotkey = _selectionBinding.Clone();
            ConfigStore.Save();

            var status = _applyHotkeys(_toggleBinding, _selectionBinding);
            UpdateShortcutConflictDisplay(status);

            if (reSuspendForFocusedBox && (ToggleShortcutBox.IsKeyboardFocused || SelectionShortcutBox.IsKeyboardFocused))
            {
                _suspendHotkeys();
            }
        }

        private void UpdateShortcutConflictDisplay((bool ToggleOk, bool SelectionOk) status)
        {
            var conflicts = new List<string>(2);
            if (!status.ToggleOk && _toggleBinding.IsEnabled) conflicts.Add(_toggleBinding.FormatDisplay());
            if (!status.SelectionOk && _selectionBinding.IsEnabled) conflicts.Add(_selectionBinding.FormatDisplay());

            if (conflicts.Count > 0)
            {
                ShowShortcutError($"Shortcut already in use by another app: {string.Join(", ", conflicts)}.");
            }
            else
            {
                ShortcutErrorText.Visibility = Visibility.Collapsed;
            }
        }

        private void ShowShortcutError(string message)
        {
            ShortcutErrorText.Text = message;
            ShortcutErrorText.Visibility = Visibility.Visible;
        }

        private static bool TryCaptureBinding(KeyEventArgs e, out HotkeyBinding? binding)
        {
            binding = null;
            Key key = e.Key == Key.System ? e.SystemKey : e.Key;

            if (key is Key.Tab or Key.Escape or Key.Enter)
            {
                return false;
            }

            e.Handled = true;

            if (key is Key.Back or Key.Delete)
            {
                binding = new HotkeyBinding { Modifiers = ModifierKeys.None, Key = Key.None };
                return true;
            }

            if (IsModifierKey(key))
            {
                return false;
            }

            ModifierKeys mods = Keyboard.Modifiers;
            if (mods == ModifierKeys.None)
            {
                return false;
            }

            binding = new HotkeyBinding
            {
                Modifiers = mods,
                Key = key,
            };
            return true;
        }

        private static bool IsModifierKey(Key key) => key is
            Key.LeftCtrl or Key.RightCtrl or
            Key.LeftAlt or Key.RightAlt or
            Key.LeftShift or Key.RightShift or
            Key.LWin or Key.RWin;

        private async void BrowseDatabase_Click(object sender, RoutedEventArgs e)
        {
            DbErrorText.Visibility = Visibility.Collapsed;
            BrowseDbButton.IsEnabled = false;
            try
            {
                var (_, errorMessage) = await _selectDatabaseAsync(this);
                RefreshDbStatus();
                if (!string.IsNullOrEmpty(errorMessage))
                {
                    DbErrorText.Text = errorMessage;
                    DbErrorText.Visibility = Visibility.Visible;
                }
            }
            finally
            {
                BrowseDbButton.IsEnabled = true;
            }
        }

        private void ResetDatabase_Click(object sender, RoutedEventArgs e)
        {
            DbErrorText.Visibility = Visibility.Collapsed;
            _resetDatabaseToDefault();
            RefreshDbStatus();
        }

        private void OpenDataFolder_Click(object sender, RoutedEventArgs e) => AppPaths.OpenDataFolder();

        private void DatabaseDownloadLink_RequestNavigate(object sender, RequestNavigateEventArgs e)
        {
            AppPaths.OpenDatabaseDownloadPage();
            e.Handled = true;
        }

        private void ExitApp_Click(object sender, RoutedEventArgs e)
        {
            _exitingApp = true;
            Close();
            _exitApplication();
        }

        private void Window_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None)
            {
                e.Handled = true;
                Close();
            }
        }
    }
}
