using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using DictionaryApp.Core;
using DictionaryApp.Services;

namespace DictionaryApp
{
    public partial class App : Application
    {
        private const string InstanceId = "Local\\Dictionary.8f3c5e1a";

        private readonly Mutex _instanceMutex;
        private readonly EventWaitHandle _showEvent;
        private RegisteredWaitHandle? _showWaitHandle;

        public App()
        {
            _instanceMutex = new Mutex(true, InstanceId, out bool isFirst);
            _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, InstanceId + ".Show");

            if (!isFirst)
            {
                if (!HasTrayArg(Environment.GetCommandLineArgs().Skip(1)))
                {
                    using var self = Process.GetCurrentProcess();
                    foreach (var other in Process.GetProcessesByName(self.ProcessName))
                    {
                        if (other.Id != self.Id)
                        {
                            AllowSetForegroundWindow(other.Id);
                        }

                        other.Dispose();
                    }

                    _showEvent.Set();
                }

                Environment.Exit(0);
            }
        }

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            AppPaths.TryEnsureDirectories();
            AppPaths.CleanupTempFiles();
            AutoStart.RepairIfMoved();

            var window = new MainWindow();
            if (HasTrayArg(e.Args))
            {
                window.StartInTray();
            }
            else
            {
                window.Show();
            }

            _showWaitHandle = ThreadPool.RegisterWaitForSingleObject(
                _showEvent,
                (_, _) => Dispatcher.BeginInvoke(() =>
                {
                    if (MainWindow is MainWindow main)
                    {
                        main.ShowAndFocusSearch();
                    }
                }),
                null,
                Timeout.Infinite,
                false);
        }

        protected override void OnExit(ExitEventArgs e)
        {
            _showWaitHandle?.Unregister(null);
            _showEvent.Dispose();
            _instanceMutex.Dispose();
            AppPaths.CleanupTempFiles();
            base.OnExit(e);
        }

        private static bool HasTrayArg(IEnumerable<string> args) =>
            args.Contains(AutoStart.TrayArgument, StringComparer.OrdinalIgnoreCase);

        [DllImport("user32.dll")]
        private static extern bool AllowSetForegroundWindow(int processId);
    }
}
