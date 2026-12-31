using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using Nexus.Models;
using Nexus.Services;

namespace Nexus
{
    public partial class SettingsWindow : Window
    {
        private readonly ObservableCollection<SiteConfig> _sites;
        private readonly Func<SiteConfig, string?> _addSite;
        private readonly Func<SiteConfig, string, string, SiteProfileMode, string?> _editSite;
        private readonly Func<SiteConfig, bool, bool> _removeSite;
        private readonly Func<AppTheme> _getThemePreference;
        private readonly Action<AppTheme> _setThemePreference;
        private readonly Func<CoreWebView2BrowsingDataKinds, Task> _clearSharedBrowsingDataAsync;
        private readonly Func<SiteConfig, CoreWebView2BrowsingDataKinds, Task> _clearSiteBrowsingDataAsync;
        private SiteConfig? _editingSite;

        public SettingsWindow(
            ObservableCollection<SiteConfig> sites,
            Func<SiteConfig, string?> addSite,
            Func<SiteConfig, string, string, SiteProfileMode, string?> editSite,
            Func<SiteConfig, bool, bool> removeSite,
            Func<AppTheme> getThemePreference,
            Action<AppTheme> setThemePreference,
            Func<CoreWebView2BrowsingDataKinds, Task> clearSharedBrowsingDataAsync,
            Func<SiteConfig, CoreWebView2BrowsingDataKinds, Task> clearSiteBrowsingDataAsync,
            bool openAddSiteForm = false)
        {
            _sites = sites;
            _addSite = addSite;
            _editSite = editSite;
            _removeSite = removeSite;
            _getThemePreference = getThemePreference;
            _setThemePreference = setThemePreference;
            _clearSharedBrowsingDataAsync = clearSharedBrowsingDataAsync;
            _clearSiteBrowsingDataAsync = clearSiteBrowsingDataAsync;

            InitializeComponent();
            SitesList.ItemsSource = _sites;
            _sites.CollectionChanged += Sites_CollectionChanged;
            DataFolderText.Text = SiteStore.DataFolder;
            ThemeModeBox.SelectedIndex = (int)_getThemePreference();
            ConfirmOnCloseToggle.IsChecked = ConfigStore.Config.ConfirmOnClose;
            InitializeAboutInfo();

            if (openAddSiteForm)
            {
                ResetSiteForm();
                SiteFormCard.Visibility = Visibility.Visible;
                Loaded += (_, _) => NameBox.Focus();
            }
        }

        private void Sites_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
            Dispatcher.BeginInvoke(new Action(UpdateSiteMoveButtonStates));

        private void AddSite_Click(object sender, RoutedEventArgs e)
        {
            ResetSiteForm();
            ShowSiteForm();
        }

        private void ShowSiteForm()
        {
            SiteFormCard.Visibility = Visibility.Visible;
            NameBox.Focus();
        }

        private void OpenDataFolder_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Directory.CreateDirectory(SiteStore.DataFolder);
                Process.Start(new ProcessStartInfo(SiteStore.DataFolder) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                ContentDialogWindow.ShowMessage(this, "Data folder", $"Could not open the data folder.\n{ex.Message}");
            }
        }

        private void InitializeAboutInfo()
        {
            var assembly = Assembly.GetExecutingAssembly();
            var assemblyName = assembly.GetName();
            var versionInfo = FileVersionInfo.GetVersionInfo(assembly.Location);
            string appName = assemblyName.Name ?? "Nexus";
            string appVersion = versionInfo.ProductVersion ?? "Unknown";
            string webView2SdkVersion = typeof(CoreWebView2Environment).Assembly.GetName().Version?.ToString() ?? "Unknown";
            string webView2RuntimeVersion;
            int startYear = 2026;
            int currentYear = DateTime.Now.Year;
            string copyright = currentYear > startYear
                ? $"Copyright © {startYear} - {currentYear} Gavin Xue"
                : $"Copyright © {startYear} Gavin Xue";

            try
            {
                webView2RuntimeVersion = CoreWebView2Environment.GetAvailableBrowserVersionString();
            }
            catch
            {
                webView2RuntimeVersion = "Unavailable";
            }

            AppNameText.Text = appName;
            AppVersionText.Text = $"Version: {appVersion}";
            DotNetVersionText.Text = $".NET: {Environment.Version}";
            WebView2VersionText.Text = $"WebView2: SDK {webView2SdkVersion}, Runtime {webView2RuntimeVersion}";
            CopyrightText.Text = versionInfo.LegalCopyright ?? copyright;
        }

        private void SitesNavButton_Click(object sender, RoutedEventArgs e) =>
            ShowPage(SitesPage);

        private void ProfilesNavButton_Click(object sender, RoutedEventArgs e)
        {
            RefreshProfilesPage();
            ShowPage(ProfilesPage);
        }

        private void PersonalizationNavButton_Click(object sender, RoutedEventArgs e) =>
            ShowPage(PersonalizationPage);

        private void AboutNavButton_Click(object sender, RoutedEventArgs e) =>
            ShowPage(AboutPage);

        private void ShowPage(UIElement visiblePage)
        {
            SitesPage.Visibility = ReferenceEquals(visiblePage, SitesPage) ? Visibility.Visible : Visibility.Collapsed;
            ProfilesPage.Visibility = ReferenceEquals(visiblePage, ProfilesPage) ? Visibility.Visible : Visibility.Collapsed;
            PersonalizationPage.Visibility = ReferenceEquals(visiblePage, PersonalizationPage) ? Visibility.Visible : Visibility.Collapsed;
            AboutPage.Visibility = ReferenceEquals(visiblePage, AboutPage) ? Visibility.Visible : Visibility.Collapsed;
            SitesNavButton.Tag = ReferenceEquals(visiblePage, SitesPage) ? "Selected" : null;
            ProfilesNavButton.Tag = ReferenceEquals(visiblePage, ProfilesPage) ? "Selected" : null;
            PersonalizationNavButton.Tag = ReferenceEquals(visiblePage, PersonalizationPage) ? "Selected" : null;
            AboutNavButton.Tag = ReferenceEquals(visiblePage, AboutPage) ? "Selected" : null;
        }

        private void ThemeModeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (ThemeModeBox.SelectedIndex < 0)
            {
                return;
            }

            _setThemePreference((AppTheme)ThemeModeBox.SelectedIndex);
        }

        private void ConfirmOnCloseToggle_Click(object sender, RoutedEventArgs e)
        {
            ConfigStore.Config.ConfirmOnClose = ConfirmOnCloseToggle.IsChecked == true;
            ConfigStore.Save();
        }

        private void RefreshProfilesPage()
        {
            int sharedCount = _sites.Count(site => !site.UsesIsolatedProfile);
            SharedProfileUsageText.Text = sharedCount == 1
                ? "Used by 1 site, temporary pages and new windows."
                : $"Used by {sharedCount} sites, temporary pages and new windows.";

            var isolated = _sites.Where(site => site.UsesIsolatedProfile).ToList();
            IsolatedProfilesList.ItemsSource = isolated;
            IsolatedProfilesCard.Visibility = isolated.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void SaveSite_Click(object sender, RoutedEventArgs e)
        {
            string name = NameBox.Text.Trim();
            string url = UrlBox.Text.Trim();

            if (string.IsNullOrEmpty(name))
            {
                ShowAddError("Please enter a name.");
                return;
            }

            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                ShowAddError("Please enter a valid http or https URL.");
                return;
            }

            string? error;
            SiteProfileMode profileMode = UseIsolatedProfileBox.IsChecked == true
                ? SiteProfileMode.Isolated
                : SiteProfileMode.Shared;

            if (_editingSite is not null)
            {
                if (_editingSite.ProfileMode != profileMode && !ConfirmProfileModeChange(profileMode))
                {
                    return;
                }

                error = _editSite(_editingSite, name, uri.AbsoluteUri, profileMode);
            }
            else
            {
                var site = new SiteConfig
                {
                    Name = name,
                    Url = uri.AbsoluteUri,
                    ProfileMode = profileMode
                };
                error = _addSite(site);
            }

            if (error is not null)
            {
                ShowAddError(error);
                return;
            }

            ResetSiteForm();
            UpdateSiteMoveButtonStates();
        }

        private void MoveSiteButton_Loaded(object sender, RoutedEventArgs e) =>
            UpdateSiteMoveButtonState(sender as Button);

        private void ToggleSidebarVisibility_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement { Tag: SiteConfig site })
            {
                return;
            }

            site.IsHiddenInSidebar = !site.IsHiddenInSidebar;
            SiteStore.Save(_sites);
        }

        private void MoveSiteUp_Click(object sender, RoutedEventArgs e) =>
            MoveSite(sender, -1);

        private void MoveSiteDown_Click(object sender, RoutedEventArgs e) =>
            MoveSite(sender, 1);

        private void MoveSite(object sender, int offset)
        {
            if (sender is not FrameworkElement { Tag: SiteConfig site })
            {
                return;
            }

            int oldIndex = _sites.IndexOf(site);
            int newIndex = oldIndex + offset;
            if (oldIndex < 0 || newIndex < 0 || newIndex >= _sites.Count)
            {
                return;
            }

            _sites.Move(oldIndex, newIndex);
            SiteStore.Save(_sites);
            SitesList.SelectedItem = site;
            UpdateSiteMoveButtonStates();
        }

        private void UpdateSiteMoveButtonStates()
        {
            foreach (var button in FindVisualChildren<Button>(SitesList))
            {
                UpdateSiteMoveButtonState(button);
            }
        }

        private void UpdateSiteMoveButtonState(Button? button)
        {
            if (button?.Tag is not SiteConfig site)
            {
                return;
            }

            int index = _sites.IndexOf(site);
            if (button.Name == "MoveSiteUpButton")
            {
                button.IsEnabled = index > 0;
            }
            else if (button.Name == "MoveSiteDownButton")
            {
                button.IsEnabled = index >= 0 && index < _sites.Count - 1;
            }
        }

        private void EditSite_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement { Tag: SiteConfig site })
            {
                return;
            }

            _editingSite = site;
            SiteFormTitle.Text = "Edit site";
            SaveSiteButton.Content = "Save";
            UseIsolatedProfileBox.IsChecked = site.UsesIsolatedProfile;
            NameBox.Text = site.Name;
            UrlBox.Text = site.Url;
            AddErrorText.Visibility = Visibility.Collapsed;
            ShowSiteForm();
            NameBox.SelectAll();
        }

        private void CancelEdit_Click(object sender, RoutedEventArgs e) =>
            ResetSiteForm();

        private bool ConfirmProfileModeChange(SiteProfileMode profileMode)
        {
            string message = profileMode == SiteProfileMode.Isolated
                ? "Move this site to an isolated profile?\n\nIt will reload and you may need to sign in again. Its previous isolated session, if any, is reused."
                : "Move this site back to the shared profile?\n\nIt will reload with the shared session. Its isolated data is kept and reused if you switch back.";

            return ContentDialogWindow.Confirm(this, "Change profile", message, "Change");
        }

        private async void ClearSiteData_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement { Tag: SiteConfig site })
            {
                return;
            }

            await ClearProfileDataAsync($"\"{site.Name}\"", kinds => _clearSiteBrowsingDataAsync(site, kinds));
        }

        private void ResetSiteForm()
        {
            _editingSite = null;
            SiteFormCard.Visibility = Visibility.Collapsed;
            SiteFormTitle.Text = "Add site";
            SaveSiteButton.Content = "Add site";
            UseIsolatedProfileBox.IsChecked = false;
            AddErrorText.Visibility = Visibility.Collapsed;
            NameBox.Clear();
            UrlBox.Text = "https://";
        }

        private void RemoveSite_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement { Tag: SiteConfig site })
            {
                return;
            }

            var dialog = new RemoveSiteWindow(site) { Owner = this };
            if (dialog.ShowDialog() == true)
            {
                if (_removeSite(site, dialog.DeleteProfileData))
                {
                    UpdateSiteMoveButtonStates();
                }
            }
        }

        private async void ClearSharedData_Click(object sender, RoutedEventArgs e) =>
            await ClearProfileDataAsync("the shared profile", _clearSharedBrowsingDataAsync);

        /// <summary>
        /// Both Clear buttons act on the data types ticked at the top of the page, so
        /// the confirmation and reporting live in one place.
        /// </summary>
        private async Task ClearProfileDataAsync(string target, Func<CoreWebView2BrowsingDataKinds, Task> clearAsync)
        {
            CoreWebView2BrowsingDataKinds kinds = GetSelectedBrowsingDataKinds();
            if (kinds == 0)
            {
                ContentDialogWindow.ShowMessage(this, "Profiles", "Select at least one type of data to clear.");
                return;
            }

            if (IncludesSignOutRisk(kinds))
            {
                string selectedData = string.Join(Environment.NewLine, GetSelectedBrowsingDataDescriptions());
                bool confirmed = ContentDialogWindow.Confirm(
                    this,
                    "Clear browsing data",
                    $"Clear the selected data for {target}?{Environment.NewLine}{Environment.NewLine}{selectedData}{Environment.NewLine}{Environment.NewLine}This may sign you out or remove local website data.",
                    "Clear");

                if (!confirmed)
                {
                    return;
                }
            }

            try
            {
                await clearAsync(kinds);
                ContentDialogWindow.ShowMessage(this, "Profiles", "Selected browsing data cleared.");
            }
            catch (Exception ex)
            {
                ContentDialogWindow.ShowMessage(this, "Profiles", $"Could not clear selected browsing data.\n{ex.Message}");
            }
        }

        private CoreWebView2BrowsingDataKinds GetSelectedBrowsingDataKinds()
        {
            CoreWebView2BrowsingDataKinds kinds = 0;

            if (ClearCacheBox.IsChecked == true)
            {
                kinds |= CoreWebView2BrowsingDataKinds.DiskCache;
            }

            if (ClearCookiesBox.IsChecked == true)
            {
                kinds |= CoreWebView2BrowsingDataKinds.AllSite;
            }

            if (ClearBrowsingHistoryBox.IsChecked == true)
            {
                kinds |= CoreWebView2BrowsingDataKinds.BrowsingHistory;
            }

            if (ClearDownloadHistoryBox.IsChecked == true)
            {
                kinds |= CoreWebView2BrowsingDataKinds.DownloadHistory;
            }

            if (ClearAutofillBox.IsChecked == true)
            {
                kinds |= CoreWebView2BrowsingDataKinds.GeneralAutofill;
            }

            if (ClearSavedPasswordsBox.IsChecked == true)
            {
                kinds |= CoreWebView2BrowsingDataKinds.PasswordAutosave;
            }

            if (ClearSiteSettingsBox.IsChecked == true)
            {
                kinds |= CoreWebView2BrowsingDataKinds.Settings;
            }

            return kinds;
        }

        private IEnumerable<string> GetSelectedBrowsingDataDescriptions()
        {
            if (ClearCacheBox.IsChecked == true)
            {
                yield return "- Cached images and files";
            }

            if (ClearCookiesBox.IsChecked == true)
            {
                yield return "- Cookies and site data";
            }

            if (ClearBrowsingHistoryBox.IsChecked == true)
            {
                yield return "- Browsing history";
            }

            if (ClearDownloadHistoryBox.IsChecked == true)
            {
                yield return "- Download history";
            }

            if (ClearAutofillBox.IsChecked == true)
            {
                yield return "- Autofill form data";
            }

            if (ClearSavedPasswordsBox.IsChecked == true)
            {
                yield return "- Saved passwords";
            }

            if (ClearSiteSettingsBox.IsChecked == true)
            {
                yield return "- Site settings";
            }
        }

        private static bool IncludesSignOutRisk(CoreWebView2BrowsingDataKinds kinds) =>
            (kinds & (CoreWebView2BrowsingDataKinds.AllSite |
                CoreWebView2BrowsingDataKinds.GeneralAutofill |
                CoreWebView2BrowsingDataKinds.PasswordAutosave |
                CoreWebView2BrowsingDataKinds.Settings)) != 0;

        private void ShowAddError(string message)
        {
            AddErrorText.Text = message;
            AddErrorText.Visibility = Visibility.Visible;
        }

        private static IEnumerable<T> FindVisualChildren<T>(DependencyObject parent) where T : DependencyObject
        {
            for (int index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
            {
                var child = VisualTreeHelper.GetChild(parent, index);
                if (child is T result)
                {
                    yield return result;
                }

                foreach (var descendant in FindVisualChildren<T>(child))
                {
                    yield return descendant;
                }
            }
        }

        protected override void OnClosed(EventArgs e)
        {
            _sites.CollectionChanged -= Sites_CollectionChanged;
            base.OnClosed(e);
        }
    }
}
