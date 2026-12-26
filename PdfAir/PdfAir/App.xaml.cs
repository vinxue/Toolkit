using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using PdfAir.Core;
using PdfAir.Views;

namespace PdfAir;

public partial class App : Application
{
    private bool _showingMessageDialog;

    protected override void OnStartup(StartupEventArgs e)
    {
        if (e.Args.Any(a => string.Equals(a, "--register", StringComparison.OrdinalIgnoreCase)))
        {
            Shutdown(FileAssociation.Register() ? 0 : 1);
            return;
        }
        if (e.Args.Any(a => string.Equals(a, "--unregister", StringComparison.OrdinalIgnoreCase)))
        {
            Shutdown(FileAssociation.Unregister() ? 0 : 1);
            return;
        }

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
            (PdfAir.MainWindow.LastActive ?? window).OpenFromOtherInstance(paths)));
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
        if (_showingMessageDialog)
        {
            e.Handled = true;
            Trace.TraceError("Additional dispatcher exception: {0}", e.Exception);
            return;
        }
        _showingMessageDialog = true;
        try
        {
            MessageDialog.Show(MainWindow, e.Exception.Message, "An error occurred", MessageBoxImage.Error);
            e.Handled = true;
        }
        finally
        {
            _showingMessageDialog = false;
        }
    }
}
