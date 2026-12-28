using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Shell;
using System.Windows.Threading;
using PdfAir.Controls;
using PdfAir.Core;

namespace PdfAir.WindowFrameTests;

internal static class Program
{
    [STAThread]
    private static int Main()
    {
        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        try
        {
            TestSettingsLoading();
#pragma warning disable WPF0001
            application.ThemeMode = ThemeMode.System;
#pragma warning restore WPF0001
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var test = TestWindowFrameAsync();
            var frame = new DispatcherFrame();
            _ = test.ContinueWith(_ => application.Dispatcher.BeginInvoke(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
            var result = test.GetAwaiter().GetResult();
            Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }

    private static void TestSettingsLoading()
    {
        string directory = Path.Combine(Path.GetTempPath(), "PdfAirSettingsTests-" + Guid.NewGuid().ToString("N"));
        string settingsPath = Path.Combine(directory, "settings.json");
        try
        {
            AppSettings.LoadFrom(settingsPath);
            if (AppSettings.Current.Theme != "System" || AppSettings.Current.WindowWidth != 1200 || Directory.Exists(directory))
                throw new InvalidOperationException("A missing settings directory did not use defaults without creating files.");

            Directory.CreateDirectory(directory);
            string settingsJson = JsonSerializer.Serialize(new AppSettings
            {
                Theme = "Dark",
                WindowWidth = 910,
                RecentFiles = [new RecentFileEntry { Path = @"C:\sample.pdf", Page = 4, Zoom = 1.5 }]
            });
            File.WriteAllText(settingsPath, settingsJson);
            AppSettings.LoadFrom(settingsPath);
            if (AppSettings.Current.Theme != "Dark" || AppSettings.Current.WindowWidth != 910 ||
                AppSettings.Current.RecentFiles.Count != 1 || AppSettings.Current.RecentFiles[0].Page != 4)
                throw new InvalidOperationException("Settings were not loaded correctly.");
            if (File.ReadAllText(settingsPath) != settingsJson)
                throw new InvalidOperationException("Loading settings unexpectedly changed the file.");

            File.Delete(settingsPath);
            AppSettings.LoadFrom(settingsPath);
            if (AppSettings.Current.Theme != "System" || AppSettings.Current.RecentFiles.Count != 0)
                throw new InvalidOperationException("Missing settings did not reset to defaults.");

            File.WriteAllText(settingsPath, "{broken");
            AppSettings.LoadFrom(settingsPath);
            if (AppSettings.Current.Theme != "System" || File.ReadAllText(settingsPath) != "{broken")
                throw new InvalidOperationException("Corrupt settings did not use defaults while preserving the file.");

            using (var lockedFile = new FileStream(settingsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                AppSettings.LoadFrom(settingsPath);
                if (AppSettings.Current.Theme != "System")
                    throw new InvalidOperationException("Unreadable settings did not use defaults.");
            }
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task<object> TestWindowFrameAsync()
    {
        var monitors = new List<FrameRect>();
        MonitorCallback collect = (IntPtr monitor, IntPtr device, ref FrameRect bounds, IntPtr data) =>
        {
            monitors.Add(bounds);
            return true;
        };
        if (!EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, collect, IntPtr.Zero) || monitors.Count == 0)
            throw new InvalidOperationException("No monitors available for window-frame checks.");

        var window = new Window
        {
            Title = "Window Frame Regression", Width = 800, Height = 600, ShowActivated = false, ShowInTaskbar = false,
            Content = new CaptionButtons { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top }
        };
        var chrome = new WindowChrome
        {
            CaptionHeight = 40, ResizeBorderThickness = new Thickness(4), GlassFrameThickness = new Thickness(-1),
            CornerRadius = new CornerRadius(0), UseAeroCaptionButtons = false
        };
        WindowChrome.SetWindowChrome(window, chrome);
        var fullscreen = new FullscreenWindowController();
        bool isFullscreen = false;
        int clamps = 0;
        int redraws = 0;
        HwndSourceHook hook = (IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled) =>
        {
            if (WindowFrame.TryConstrainMaximizedClient(hwnd, message, lParam, isFullscreen))
            {
                clamps++;
                handled = true;
                var result = WindowFrame.GetNcCalcSizeResult(wParam);
                if (result == new IntPtr(0x0300)) redraws++;
                return result;
            }
            return IntPtr.Zero;
        };
        window.SourceInitialized += (_, _) =>
        {
            var source = HwndSource.FromHwnd(new WindowInteropHelper(window).Handle)!;
            source.AddHook(hook);
            window.Closed += (_, _) => source.RemoveHook(hook);
            WindowFrame.RefreshFrame(source.Handle);
        };
        try
        {
            if (WindowFrame.GetNcCalcSizeResult(IntPtr.Zero) != IntPtr.Zero ||
                WindowFrame.GetNcCalcSizeResult(new IntPtr(1)) != new IntPtr(0x0300))
                throw new InvalidOperationException("WM_NCCALCSIZE did not preserve the native WPF redraw contract.");
            window.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var hwnd = new WindowInteropHelper(window).Handle;
            foreach (var monitor in monitors)
            {
                window.WindowState = WindowState.Normal;
                if (!SetWindowPos(hwnd, IntPtr.Zero, monitor.Left + 80, monitor.Top + 80, 480, 320, 0x0014))
                    throw new InvalidOperationException("Could not place the frame-test window.");
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                if (!GetWindowRect(hwnd, out var original)) throw new InvalidOperationException("Could not read restore bounds.");
                int before = clamps;
                WindowFrame.RefreshFrame(hwnd);
                if (clamps != before) throw new InvalidOperationException("Restored window was incorrectly constrained.");

                int redrawsBefore = redraws;
                int captionX = original.Left + 100, captionY = original.Top + 20;
                SendMessage(hwnd, 0x00A3, new IntPtr(2), new IntPtr(unchecked((captionY << 16) | (captionX & 0xFFFF))));
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                if (window.WindowState != WindowState.Maximized || redraws <= redrawsBefore)
                    throw new InvalidOperationException("Caption double-click did not maximize with a full redraw request.");
                AssertFrameBounds(window, fullScreen: false);
                if (clamps <= before) throw new InvalidOperationException("Maximized window did not invoke the frame constraint.");
                IntPtr proposed = Marshal.AllocHGlobal(Marshal.SizeOf<FrameRect>());
                try
                {
                    Marshal.StructureToPtr(original, proposed, false);
                    if (WindowFrame.TryConstrainMaximizedClient(hwnd, 0x0083, proposed, fullScreen: true) ||
                        !FrameRectsMatch(original, Marshal.PtrToStructure<FrameRect>(proposed), 0))
                        throw new InvalidOperationException("Fullscreen guard changed the proposed client rectangle.");
                }
                finally { Marshal.FreeHGlobal(proposed); }

                window.WindowState = WindowState.Minimized;
                window.WindowState = WindowState.Maximized;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                AssertFrameBounds(window, fullScreen: false);

                isFullscreen = true;
                fullscreen.Enter(window);
                chrome.CaptionHeight = 0;
                chrome.ResizeBorderThickness = new Thickness(0);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                AssertFrameBounds(window, fullScreen: true);
                before = clamps;
                WindowFrame.RefreshFrame(hwnd);
                if (clamps != before) throw new InvalidOperationException("Fullscreen was incorrectly constrained.");

                isFullscreen = false;
                fullscreen.Exit(window);
                chrome.CaptionHeight = 40;
                chrome.ResizeBorderThickness = new Thickness(4);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                if (window.WindowState != WindowState.Maximized || window.Topmost)
                    throw new InvalidOperationException("Fullscreen did not restore maximized state/topmost correctly.");
                AssertFrameBounds(window, fullScreen: false);

                window.WindowState = WindowState.Normal;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                if (!GetWindowRect(hwnd, out var restored) || !FrameRectsMatch(original, restored, 1))
                    throw new InvalidOperationException("Maximize/fullscreen cycle changed the restored window bounds.");
            }
            return new { passed = true, monitors = monitors.Count, clamps, redraws, productionCaptionHooks = true,
                fullGlass = true, restoredBoundsPreserved = true, minimizeRestore = true, fullScreenRoundTrip = true,
                shrinkThenCaptionDoubleClick = true, ncCalcSizeRedrawContract = true,
                settingsLoading = true, taskbarConfigurationChanged = false };
        }
        finally
        {
            isFullscreen = false;
            fullscreen.Exit(window);
            window.Close();
        }
    }

    private static void AssertFrameBounds(Window window, bool fullScreen)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        var origin = new FramePoint();
        var monitor = new FrameMonitorInfo { Size = Marshal.SizeOf<FrameMonitorInfo>() };
        if (!GetClientRect(hwnd, out var client) || !ClientToScreen(hwnd, ref origin) ||
            !GetMonitorInfo(MonitorFromWindow(hwnd, 2), ref monitor))
            throw new InvalidOperationException("Could not read native client bounds.");
        client.Left += origin.X; client.Right += origin.X;
        client.Top += origin.Y; client.Bottom += origin.Y;
        var expected = fullScreen ? monitor.Monitor : monitor.Work;
        if (client.Left < expected.Left || client.Top < expected.Top || client.Right > expected.Right || client.Bottom > expected.Bottom ||
            !FrameRectsMatch(client, expected, fullScreen ? 0 : 2))
            throw new InvalidOperationException($"Incorrect {(fullScreen ? "fullscreen" : "maximized")} client: " +
                $"{client.Left},{client.Top},{client.Right},{client.Bottom}; expected {expected.Left},{expected.Top},{expected.Right},{expected.Bottom}.");
    }

    private static bool FrameRectsMatch(FrameRect first, FrameRect second, int tolerance) =>
        Math.Abs(first.Left - second.Left) <= tolerance && Math.Abs(first.Top - second.Top) <= tolerance &&
        Math.Abs(first.Right - second.Right) <= tolerance && Math.Abs(first.Bottom - second.Bottom) <= tolerance;

    [StructLayout(LayoutKind.Sequential)]
    private struct FrameRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct FramePoint { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct FrameMonitorInfo { public int Size; public FrameRect Monitor, Work; public uint Flags; }

    private delegate bool MonitorCallback(IntPtr monitor, IntPtr device, ref FrameRect bounds, IntPtr data);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr device, IntPtr clip, MonitorCallback callback, IntPtr data);
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int left, int top, int width, int height, uint flags);
    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out FrameRect bounds);
    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hwnd, out FrameRect bounds);
    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr hwnd, ref FramePoint point);
    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);
    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref FrameMonitorInfo info);
}
