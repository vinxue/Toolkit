using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using Luma.Services;
using Luma.Views;
using Microsoft.Win32.SafeHandles;

namespace Luma;

public partial class App : Application
{
    private readonly string _instanceMutexName = "Local\\LumaAppLauncherSingleInstance";
    internal const string PrimaryWindowProperty = "LumaAppLauncher.PrimaryWindow.v1";
    public static readonly uint ShowWindowMessage = RegisterWindowMessage("LumaAppLauncher_ShowWindow_v1");

    private static Mutex? _singleInstanceMutex;
    private static SafeWaitHandle? _existingInstanceHandle;
    private static bool _ownsSingleInstanceMutex;

    private enum ActivationResult
    {
        Sent,
        NotReady,
        AccessDenied
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        int exitCode = 0;
        try
        {
            try
            {
                _singleInstanceMutex = new Mutex(true, _instanceMutexName, out bool createdNew);
                _ownsSingleInstanceMutex = createdNew;
            }
            catch (UnauthorizedAccessException)
            {
                _existingInstanceHandle = OpenMutex(0x00100000, false, _instanceMutexName);
                if (_existingInstanceHandle.IsInvalid)
                {
                    MessageDialog.Show(null, "Luma's single-instance lock is inaccessible. Run both instances with the same permissions.",
                        "Luma", MessageBoxImage.Information);
                    return;
                }
            }

            if (!_ownsSingleInstanceMutex)
            {
                ActivationResult result = await TryShowExistingInstanceAsync();
                if (result != ActivationResult.Sent)
                {
                    string message = result == ActivationResult.AccessDenied
                        ? "Windows blocked access to the existing Luma window. Open it from the tray icon or run both instances with the same permissions."
                        : "Luma is already running, but its window is not ready or could not be activated. Open it from the tray icon.";
                    MessageDialog.Show(null, message, "Luma", MessageBoxImage.Information);
                }

                return;
            }
        }
        catch (Exception error) when (!_ownsSingleInstanceMutex)
        {
            exitCode = 1;
            Trace.TraceError("Luma secondary startup failed: {0}", error);
            return;
        }
        finally
        {
            if (!_ownsSingleInstanceMutex)
            {
                Shutdown(exitCode);
            }
        }

        base.OnStartup(e);
        var window = new MainWindow();
        MainWindow = window;
        window.Show();
    }

    private static async Task<ActivationResult> TryShowExistingInstanceAsync()
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            ActivationResult result = TryShowExistingInstance();
            if (result != ActivationResult.NotReady || elapsed.Elapsed >= TimeSpan.FromSeconds(2))
            {
                return result;
            }

            await Task.Delay(50);
        }
    }

    private static ActivationResult TryShowExistingInstance()
    {
        using var current = Process.GetCurrentProcess();
        foreach (Process process in Process.GetProcessesByName(current.ProcessName))
        {
            using (process)
            {
                try
                {
                    if (process.Id == current.Id || process.SessionId != current.SessionId)
                    {
                        continue;
                    }

                    ActivationResult result = ActivationResult.NotReady;
                    EnumWindows((IntPtr hwnd, IntPtr parameter) =>
                    {
                        GetWindowThreadProcessId(hwnd, out uint processId);
                        if (processId != (uint)process.Id)
                        {
                            return true;
                        }

                        if (GetProp(hwnd, PrimaryWindowProperty) != new IntPtr(1))
                        {
                            return true;
                        }

                        AllowSetForegroundWindow(processId);
                        if (PostMessage(hwnd, ShowWindowMessage, IntPtr.Zero, IntPtr.Zero))
                        {
                            result = ActivationResult.Sent;
                        }
                        else if (Marshal.GetLastWin32Error() == 5)
                        {
                            result = ActivationResult.AccessDenied;
                        }
                        return result == ActivationResult.NotReady;
                    }, IntPtr.Zero);

                    if (result != ActivationResult.NotReady)
                    {
                        return result;
                    }
                }
                catch (Exception error) when (error is InvalidOperationException or Win32Exception)
                {
                }
            }
        }

        return ActivationResult.NotReady;
    }

    internal static string? RegisterMainWindow(IntPtr hwnd)
    {
        string? warning = null;
        if (!ChangeWindowMessageFilterEx(hwnd, ShowWindowMessage, 1, IntPtr.Zero))
        {
            warning = $"Wake-up from a lower-permission instance is unavailable. {new Win32Exception(Marshal.GetLastWin32Error()).Message}";
        }

        if (!SetProp(hwnd, PrimaryWindowProperty, new IntPtr(1)))
        {
            return $"The window could not be registered for second-instance activation. {new Win32Exception(Marshal.GetLastWin32Error()).Message}";
        }

        return warning;
    }

    internal static void UnregisterMainWindow(IntPtr hwnd) => RemoveProp(hwnd, PrimaryWindowProperty);

    internal static bool TryActivateOwnedPopup(IntPtr hwnd)
    {
        if (IsWindowEnabled(hwnd))
        {
            return false;
        }

        IntPtr popup = IntPtr.Zero;
        EnumWindows((IntPtr candidate, IntPtr parameter) =>
        {
            GetWindowThreadProcessId(candidate, out uint processId);
            if (processId != (uint)Environment.ProcessId || !IsWindowVisible(candidate) || !IsWindowEnabled(candidate) ||
                (GetWindowLong(candidate, -20) & 0x08000000) != 0)
            {
                return true;
            }

            for (IntPtr owner = GetWindow(candidate, 4); owner != IntPtr.Zero; owner = GetWindow(owner, 4))
            {
                if (owner == hwnd)
                {
                    popup = candidate;
                    return false;
                }
            }
            return true;
        }, IntPtr.Zero);

        if (popup != IntPtr.Zero)
        {
            WindowPlacement.EnsureOnScreen(popup);
            SetForegroundWindow(popup);
            return true;
        }

        return false;
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        // Block logoff (Windows offers "close anyway") only while unsaved changes still cannot be written.
        if (MainWindow is MainWindow window && !window.PrepareForSessionEnd())
        {
            e.Cancel = true;
        }

        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_ownsSingleInstanceMutex)
        {
            _singleInstanceMutex?.ReleaseMutex();
            _ownsSingleInstanceMutex = false;
        }
        _singleInstanceMutex?.Dispose();
        _singleInstanceMutex = null;
        _existingInstanceHandle?.Dispose();
        _existingInstanceHandle = null;
        base.OnExit(e);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string lpString);

    private delegate bool EnumWindowsCallback(IntPtr hwnd, IntPtr parameter);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsCallback callback, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetProp(IntPtr hwnd, string name);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProp(IntPtr hwnd, string name, IntPtr value);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr RemoveProp(IntPtr hwnd, string name);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeWindowMessageFilterEx(IntPtr hwnd, uint message, uint action, IntPtr changeFilter);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeWaitHandle OpenMutex(uint access, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, string name);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hwnd, uint command);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool IsWindowEnabled(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint processId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
}
