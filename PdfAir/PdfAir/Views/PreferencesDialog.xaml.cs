using System.Windows;
using System.Windows.Controls;
using PdfAir.Core;

namespace PdfAir.Views;

public partial class PreferencesDialog : Window
{
    private bool _initializing = true;
    private readonly Action? _onPageDisplayChanged;
    private readonly Action _saveSettings;

    private PreferencesDialog(Action? onPageDisplayChanged, Action? saveSettings = null)
    {
        _onPageDisplayChanged = onPageDisplayChanged;
        _saveSettings = saveSettings ?? AppSettings.Save;
        InitializeComponent();
        ApplyPageDisplayButton.IsEnabled = onPageDisplayChanged != null;

        var settings = AppSettings.Current;
        HandToolSelectTextCheckBox.IsChecked = settings.HandToolSelectsText;

        PageLayoutComboBox.SelectedIndex = settings.TwoPage ? 1 : 0;
        CoverPageCheckBox.IsChecked = settings.CoverPage;
        CoverPageCard.IsEnabled = settings.TwoPage;
        ContinuousCheckBox.IsChecked = settings.Continuous;
        DefaultZoomComboBox.SelectedIndex = settings.DefaultZoom switch
        {
            "FitPage" => 1,
            "ActualSize" => 2,
            _ => 0,
        };

        ThemeComboBox.SelectedIndex = settings.Theme switch
        {
            "Light" => 1,
            "Dark" => 2,
            _ => 0,
        };

        RefreshFileAssociationUi();
        _initializing = false;
    }

    public static void Show(Window owner, Action? onPageDisplayChanged = null)
    {
        var dialog = new PreferencesDialog(onPageDisplayChanged) { Owner = owner };
        dialog.ShowDialog();
    }

    private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (CategoryColumn == null || SettingsScroll == null || AssociationActions == null) return;
        bool compact = ActualWidth < 760;
        CategoryColumn.Width = new GridLength(compact ? 180 : 240);
        SettingsScroll.Padding = compact ? new Thickness(14, 18, 20, 16) : new Thickness(24, 24, 36, 20);
        CloseButton.Margin = compact ? new Thickness(0, 8, 20, 18) : new Thickness(0, 8, 36, 24);
        AssociationActions.Orientation = compact ? Orientation.Vertical : Orientation.Horizontal;
        AssociationRemoveButton.Margin = compact ? new Thickness(0, 8, 0, 0) : new Thickness(8, 0, 0, 0);
    }

    private void OnCategorySelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (GeneralPage == null || PageDisplayPage == null || AppearancePage == null) return;
        string? tag = (CategoryList.SelectedItem as ListBoxItem)?.Tag as string;
        GeneralPage.Visibility = tag == "General" ? Visibility.Visible : Visibility.Collapsed;
        PageDisplayPage.Visibility = tag == "PageDisplay" ? Visibility.Visible : Visibility.Collapsed;
        AppearancePage.Visibility = tag == "Appearance" ? Visibility.Visible : Visibility.Collapsed;
        SettingsScroll.ScrollToTop();
    }

    private void OnHandToolSelectTextChanged(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        AppSettings.Current.HandToolSelectsText = HandToolSelectTextCheckBox.IsChecked == true;
        _saveSettings();
    }

    private void OnPageLayoutSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || PageLayoutComboBox.SelectedItem is not ComboBoxItem { Tag: string layout }) return;
        bool twoPage = layout == "Two";
        AppSettings.Current.TwoPage = twoPage;
        CoverPageCard.IsEnabled = twoPage;
        _saveSettings();
    }

    private void OnCoverPageChanged(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        AppSettings.Current.CoverPage = CoverPageCheckBox.IsChecked == true;
        _saveSettings();
    }

    private void OnContinuousChanged(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        AppSettings.Current.Continuous = ContinuousCheckBox.IsChecked == true;
        _saveSettings();
    }

    private void OnDefaultZoomSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || DefaultZoomComboBox.SelectedItem is not ComboBoxItem { Tag: string zoom }) return;
        AppSettings.Current.DefaultZoom = zoom;
        _saveSettings();
    }

    private void OnApplyPageDisplayClick(object sender, RoutedEventArgs e) => _onPageDisplayChanged?.Invoke();

    private void OnThemeSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || ThemeComboBox.SelectedItem is not ComboBoxItem { Tag: string theme }) return;
        AppSettings.Current.Theme = theme;
        App.ApplyTheme(theme);
        _saveSettings();
    }

    private void OnAssociationPrimaryClick(object sender, RoutedEventArgs e)
    {
        var status = FileAssociation.GetStatus();
        bool ok = status == FileAssociationStatus.Registered
            ? FileAssociation.Unregister()
            : FileAssociation.Register();

        if (!ok)
        {
            MessageDialog.Show(this,
                "Could not update Windows file association settings for the current user.",
                "Preferences", MessageBoxImage.Warning);
        }
        RefreshFileAssociationUi();
    }

    private void OnAssociationRemoveClick(object sender, RoutedEventArgs e)
    {
        if (!FileAssociation.Unregister())
        {
            MessageDialog.Show(this,
                "Could not remove Windows file association settings for the current user.",
                "Preferences", MessageBoxImage.Warning);
        }
        RefreshFileAssociationUi();
    }

    private void OnOpenDefaultAppsClick(object sender, RoutedEventArgs e)
    {
        try
        {
            FileAssociation.OpenDefaultAppsSettings();
            RefreshFileAssociationUi();
        }
        catch (Exception ex)
        {
            MessageDialog.Show(this, ex.Message, "Could not open Windows Settings", MessageBoxImage.Error);
        }
    }

    private void RefreshFileAssociationUi()
    {
        switch (FileAssociation.GetStatus())
        {
            case FileAssociationStatus.Registered:
                AssociationBadge.Visibility = Visibility.Visible;
                AssociationBadgeText.Text = "Registered";
                AssociationDescription.Text = "PDF Air appears in the .pdf right-click \"Open with\" list";
                AssociationPrimaryButton.Content = "Remove";
                AssociationRemoveButton.Visibility = Visibility.Collapsed;
                break;

            case FileAssociationStatus.PathChanged:
                AssociationBadge.Visibility = Visibility.Visible;
                AssociationBadgeText.Text = "Path changed";
                AssociationDescription.Text = "Registered to a different executable path — update to use this location";
                AssociationPrimaryButton.Content = "Update";
                AssociationRemoveButton.Visibility = Visibility.Visible;
                break;

            default:
                AssociationBadge.Visibility = Visibility.Collapsed;
                AssociationDescription.Text = "Show PDF Air in the .pdf right-click \"Open with\" list";
                AssociationPrimaryButton.Content = "Register";
                AssociationRemoveButton.Visibility = Visibility.Collapsed;
                break;
        }
    }
}
