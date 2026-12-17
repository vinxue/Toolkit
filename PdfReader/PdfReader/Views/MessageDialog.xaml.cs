using System.Windows;
using System.Windows.Controls;

namespace PdfReader.Views;

public partial class MessageDialog : Window
{
    private MessageDialog(string message, string title, MessageBoxImage image)
    {
        InitializeComponent();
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
        Loaded += (_, _) => CloseButton.Focus();
    }

    public static void Show(Window? owner, string message, string title = "PDF Reader", MessageBoxImage image = MessageBoxImage.None)
    {
        var dialog = new MessageDialog(message, title, image);
        if (owner is { IsVisible: true }) dialog.Owner = owner;
        else dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        dialog.ShowDialog();
    }
}
