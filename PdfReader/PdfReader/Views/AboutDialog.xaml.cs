using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media.Imaging;

namespace PdfReader.Views;

public partial class AboutDialog : Window
{
    private AboutDialog()
    {
        InitializeComponent();

        var icon = BitmapDecoder.Create(new Uri("pack://application:,,,/AppIcon.ico"), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        AppIconImage.Source = icon.Frames.MaxBy(f => f.PixelWidth);

        var assembly = typeof(AboutDialog).Assembly;
        var version = assembly.GetName().Version;
        VersionText.Text = version != null ? $"v{version}" : string.Empty;
        RuntimeText.Text = RuntimeInformation.FrameworkDescription;
        CopyrightText.Text = assembly.GetCustomAttribute<AssemblyCopyrightAttribute>()?.Copyright ?? "Copyright © 2026 Gavin Xue";
    }

    public static void Show(Window owner)
    {
        var dialog = new AboutDialog { Owner = owner };
        dialog.ShowDialog();
    }
}
