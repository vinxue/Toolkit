using System.IO;
using System.Windows;
using System.Windows.Threading;
using PdfReader.Core;

namespace PdfReader;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        var files = e.Args
            .Where(a => !a.StartsWith('-') && !a.StartsWith('/'))
            .Select(TryGetFullPath)
            .OfType<string>()
            .ToList();

        if (!SingleInstance.TryClaim() && SingleInstance.SendToPrimary(files))
        {
            Shutdown();
            return;
        }

        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandledException;
        AppSettings.Load();
        ApplyTheme(AppSettings.Current.Theme);

        var window = new MainWindow();
        MainWindow = window;
        window.Show();
        foreach (var file in files) window.OpenFile(file);

        SingleInstance.StartServer(paths => Dispatcher.BeginInvoke(() =>
            (PdfReader.MainWindow.LastActive ?? window).OpenFromOtherInstance(paths)));
    }

    // ThemeMode is still flagged experimental (WPF0001) in .NET 10, but it is the supported Fluent switch.
#pragma warning disable WPF0001
    public static void ApplyTheme(string theme) =>
        Current.ThemeMode = theme switch
        {
            "Light" => ThemeMode.Light,
            "Dark" => ThemeMode.Dark,
            _ => ThemeMode.System,
        };
#pragma warning restore WPF0001

    private static string? TryGetFullPath(string arg)
    {
        try { return Path.GetFullPath(arg); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show(MainWindow, e.Exception.Message, "PDF Reader", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
