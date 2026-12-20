using System.Windows;
using System.Windows.Controls;
using Luma.Services;

namespace Luma.Views;

public partial class MessageDialog : Window
{
    private MessageDialog(string message, string title, MessageBoxImage image, bool confirmation)
    {
        InitializeComponent();
        DwmBackdrop.AttachMica(this);
        Title = title;
        MessageText.Text = message;
        HeadingText.Text = title;
        var (glyph, brush) = image switch
        {
            MessageBoxImage.Warning => ("\uE7BA", "SystemFillColorCautionBrush"),
            MessageBoxImage.Error => ("\uEA39", "SystemFillColorCriticalBrush"),
            MessageBoxImage.Information => ("\uE946", "AccentTextFillColorPrimaryBrush"),
            MessageBoxImage.Question => ("\uE897", "TextFillColorSecondaryBrush"),
            _ => (string.Empty, "TextFillColorPrimaryBrush")
        };
        StatusIcon.Text = glyph;
        StatusIcon.Visibility = glyph.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        StatusIcon.SetResourceReference(TextBlock.ForegroundProperty, brush);

        if (confirmation)
        {
            CancelButton.Visibility = Visibility.Visible;
            CancelButton.IsDefault = true;
            CloseButton.Content = "Yes";
            CloseButton.IsDefault = false;
            CloseButton.IsCancel = false;
            CloseButton.Click += (_, _) => DialogResult = true;
        }

        Loaded += (_, _) => (confirmation ? CancelButton : CloseButton).Focus();
    }

    public static void Show(Window? owner, string message, string title = "Luma", MessageBoxImage image = MessageBoxImage.None)
    {
        var dialog = new MessageDialog(message, title, image, confirmation: false);
        SetOwner(dialog, owner);
        dialog.ShowDialog();
    }

    public static bool Confirm(Window? owner, string message, string title = "Luma", MessageBoxImage image = MessageBoxImage.Question)
    {
        var dialog = new MessageDialog(message, title, image, confirmation: true);
        SetOwner(dialog, owner);
        return dialog.ShowDialog() == true;
    }

    private static void SetOwner(MessageDialog dialog, Window? owner)
    {
        if (owner is { IsVisible: true }) dialog.Owner = owner;
        else dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
    }
}