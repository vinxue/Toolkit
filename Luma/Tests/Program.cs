using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;
using Luma;
using Luma.Models;
using Luma.Services;
using Luma.Views;

internal static class Program
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly string TestDirectory = Path.Combine(Path.GetTempPath(), "LumaTests-" + Guid.NewGuid().ToString("N"));
    private static int _checks;

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (args.Length is 3 or 4 && args[0] == "--lifecycle-instance")
            {
                return RunLifecycleInstance(args[1], args[2], args.Length == 4 && args[3] == "--fail-message-dialog");
            }

            if (args.Length == 2 && args[0] == "--activate-modal")
            {
                RunModalActivationSender(new IntPtr(long.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture)));
                return 0;
            }

            if (args.Length is 1 or 2 && args[0] == "--activate-instance")
            {
                var activation = (Task)typeof(App).GetMethod("TryShowExistingInstanceAsync", BindingFlags.Static | BindingFlags.NonPublic)!
                    .Invoke(null, null)!;
                if (args.Length == 2)
                {
                    using var ready = EventWaitHandle.OpenExisting(args[1]);
                    ready.Set();
                }
                activation.GetAwaiter().GetResult();
                return activation.GetType().GetProperty("Result")!.GetValue(activation)!.ToString() == "Sent" ? 0 : 1;
            }

            if (args.Length == 2 && args[0] == "--second-instance")
            {
                var application = new App();
                var mutex = new Mutex(true, args[1], out bool createdNew);
                Check(!createdNew, "Second instance does not own the mutex");
                typeof(App).GetField("_singleInstanceMutex", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, mutex);
                Invoke(application, "OnExit", new object?[] { null });
                return 0;
            }

            Directory.CreateDirectory(TestDirectory);
            TestSecondInstance();
            TestStorage();
            TestApplicationLifecycle();
            TestWindow();
            Console.WriteLine($"PASS: {_checks} checks");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
        finally
        {
            if (Directory.Exists(TestDirectory)) Directory.Delete(TestDirectory, true);
        }
    }

    private static void TestSecondInstance()
    {
        string name = "Local\\LumaTests-" + Guid.NewGuid().ToString("N");
        using var mutex = new Mutex(true, name);
        try
        {
            var startInfo = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
            startInfo.ArgumentList.Add("--second-instance");
            startInfo.ArgumentList.Add(name);
            using var child = Process.Start(startInfo)!;
            Check(child.WaitForExit(15000), "Second instance exits promptly");
            Check(child.ExitCode == 0, "Second instance exits without releasing an unowned mutex");
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    private static int RunLifecycleInstance(string instanceName, string directory, bool failMessageDialog)
    {
        using var claimed = EventWaitHandle.OpenExisting(instanceName + ".claimed");
        using var releaseStartup = EventWaitHandle.OpenExisting(instanceName + ".release");
        using var ready = EventWaitHandle.OpenExisting(instanceName + ".ready");
        using var secondaryIdle = EventWaitHandle.OpenExisting(instanceName + ".secondary");
        using var hide = EventWaitHandle.OpenExisting(instanceName + ".hide");
        using var hidden = EventWaitHandle.OpenExisting(instanceName + ".hidden");
        using var visible = EventWaitHandle.OpenExisting(instanceName + ".visible");
        using var exit = EventWaitHandle.OpenExisting(instanceName + ".exit");
        var errors = new List<string>();
        var windows = new HashSet<MainWindow>();
        var waits = new List<RegisteredWaitHandle>();
        int messages = 0;
        var application = new App();
        SetField(application, "_instanceMutexName", instanceName);

        void WriteReport(string suffix, object report) => File.WriteAllText(
            Path.Combine(directory, $"{Environment.ProcessId}-{suffix}.json"), System.Text.Json.JsonSerializer.Serialize(report));

        void Fail(Exception error)
        {
            errors.Add(error.ToString());
            WriteReport("error", errors);
            if (application.MainWindow is MainWindow main) SetField(main, "_isExiting", true);
            application.Shutdown(1);
        }

        application.DispatcherUnhandledException += (_, eventArgs) =>
        {
            eventArgs.Handled = true;
            Fail(eventArgs.Exception);
        };
        application.Startup += (_, _) =>
        {
            claimed.Set();
            if (!releaseStartup.WaitOne(10000)) throw new TimeoutException("The lifecycle startup gate was not released.");
        };
        EventManager.RegisterClassHandler(typeof(MessageDialog), FrameworkElement.LoadedEvent, new RoutedEventHandler((sender, _) =>
        {
            messages++;
            ((Window)sender).Dispatcher.BeginInvoke(() => ((Window)sender).Close(), DispatcherPriority.ApplicationIdle);
        }));
        EventManager.RegisterClassHandler(typeof(MainWindow), FrameworkElement.LoadedEvent, new RoutedEventHandler((sender, _) =>
        {
            var window = (MainWindow)sender;
            if (!windows.Add(window)) return;
            SetField(window, "_store", new AppStore(Path.Combine(directory, "settings.json")));
            window.IsVisibleChanged += (_, _) =>
            {
                if (window.IsVisible)
                {
                    window.Dispatcher.BeginInvoke(() =>
                    {
                        WriteReport("visible", new { visible = window.IsVisible, windowCount = windows.Count });
                        visible.Set();
                    }, DispatcherPriority.ApplicationIdle);
                }
            };
            waits.Add(ThreadPool.RegisterWaitForSingleObject(hide, (_, _) => window.Dispatcher.BeginInvoke(() =>
            {
                try
                {
                    ((Button)window.FindName("CloseWindowButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    WriteReport("hidden", new { visible = window.IsVisible });
                    hidden.Set();
                }
                catch (Exception error) { Fail(error); }
            }), null, Timeout.Infinite, false));
            waits.Add(ThreadPool.RegisterWaitForSingleObject(exit, (_, _) => window.Dispatcher.BeginInvoke(() =>
            {
                try
                {
                    Point anchor = window.PointToScreen(new Point(20, 80));
                    Invoke(window, "ShowTrayMenu", (int)anchor.X, (int)anchor.Y);
                    window.Dispatcher.BeginInvoke(() =>
                    {
                        try
                        {
                            var menu = PresentationSource.CurrentSources.OfType<HwndSource>()
                                .SelectMany(source => source.RootVisual is { } root ? Descendants(root) : Enumerable.Empty<DependencyObject>())
                                .OfType<ContextMenu>().Single(candidate => candidate.IsOpen && candidate.Items.OfType<MenuItem>().Any(item => Equals(item.Header, "Open Luma")));
                            var item = menu.Items.OfType<MenuItem>().Single(candidate => Equals(candidate.Header, "Exit"));
                            ((IInvokeProvider)FrameworkElementAutomationPeer.CreatePeerForElement(item)!.GetPattern(PatternInterface.Invoke)!).Invoke();
                        }
                        catch (Exception error) { Fail(error); }
                    }, DispatcherPriority.ApplicationIdle);
                }
                catch (Exception error) { Fail(error); }
            }), null, Timeout.Infinite, false));
            window.Dispatcher.BeginInvoke(() =>
            {
                WriteReport("ready", new { visible = window.IsVisible, windowCount = windows.Count, trayAdded = Field<TrayIcon>(window, "_trayIcon").IsAdded });
                ready.Set();
            }, DispatcherPriority.ApplicationIdle);
        }));

        application.InitializeComponent();
        if (failMessageDialog) application.Resources.Remove("IconFont");
        bool implicitStartup = application.StartupUri is not null;
        application.Dispatcher.BeginInvoke(() =>
        {
            if (!(bool)typeof(App).GetField("_ownsSingleInstanceMutex", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!)
            {
                WriteReport("waiting", new { windowCount = windows.Count, implicitStartup });
                secondaryIdle.Set();
            }
        }, DispatcherPriority.ApplicationIdle);
        int exitCode;
        try { exitCode = application.Run(); }
        finally { foreach (var wait in waits) wait.Unregister(null); }
        WriteReport("exit", new { exitCode, windowCount = windows.Count, messages, errors, implicitStartup });
        return exitCode;
    }

    private static void TestApplicationLifecycle()
    {
        string instanceName = "Local\\LumaLifecycle-" + Guid.NewGuid().ToString("N");
        string directory = Path.Combine(TestDirectory, "lifecycle");
        Directory.CreateDirectory(directory);
        string[] eventNames = ["claimed", "release", "ready", "secondary", "hide", "hidden", "visible", "exit"];
        var events = eventNames.ToDictionary(name => name, name => new EventWaitHandle(false,
            name == "release" ? EventResetMode.ManualReset : EventResetMode.AutoReset, instanceName + "." + name));
        var children = new List<Process>();
        Process StartInstance(bool failMessageDialog = false)
        {
            var startInfo = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
            startInfo.ArgumentList.Add("--lifecycle-instance");
            startInfo.ArgumentList.Add(instanceName);
            startInfo.ArgumentList.Add(directory);
            if (failMessageDialog) startInfo.ArgumentList.Add("--fail-message-dialog");
            var child = Process.Start(startInfo)!;
            children.Add(child);
            return child;
        }

        System.Text.Json.JsonElement Report(Process child, string suffix)
        {
            using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, $"{child.Id}-{suffix}.json")));
            return json.RootElement.Clone();
        }

        void CheckExit(Process child, int expectedWindows, string name)
        {
            bool exited = child.WaitForExit(10000);
            string errorFile = Path.Combine(directory, $"{child.Id}-error.json");
            Check(exited, name + (File.Exists(errorFile) ? ": " + File.ReadAllText(errorFile) : string.Empty));
            var report = Report(child, "exit");
            Check(child.ExitCode == 0 && report.GetProperty("windowCount").GetInt32() == expectedWindows &&
                report.GetProperty("messages").GetInt32() == 0 && report.GetProperty("errors").GetArrayLength() == 0 &&
                !report.GetProperty("implicitStartup").GetBoolean(), name + " without duplicate windows, dialogs, or startup exceptions");
        }

        try
        {
            var primary = StartInstance();
            Check(events["claimed"].WaitOne(10000), "Real App startup owns its isolated mutex before creating a window");
            var earlySecondary = StartInstance();
            Check(events["secondary"].WaitOne(5000), "A real second App yields while the primary is still starting");
            var waiting = Report(earlySecondary, "waiting");
            Check(waiting.GetProperty("windowCount").GetInt32() == 0 && !waiting.GetProperty("implicitStartup").GetBoolean(),
                "The waiting second App never creates a StartupUri window");
            events["release"].Set();
            Check(events["ready"].WaitOne(10000), "The real primary App creates its main window and tray icon");
            var ready = Report(primary, "ready");
            Check(ready.GetProperty("windowCount").GetInt32() == 1 && ready.GetProperty("trayAdded").GetBoolean(), "Exactly one real main window and tray icon are initialized");
            CheckExit(earlySecondary, 0, "The early second App terminates after activation");

            events["visible"].Reset();
            events["hide"].Set();
            Check(events["hidden"].WaitOne(5000) && !Report(primary, "hidden").GetProperty("visible").GetBoolean(), "The actual close button hides the real primary App");
            var secondary = StartInstance();
            CheckExit(secondary, 0, "Double-launching a hidden App leaves no secondary process");
            Check(events["visible"].WaitOne(5000) && Report(primary, "visible").GetProperty("visible").GetBoolean(), "The hidden real App becomes visible after a second launch");

            events["exit"].Set();
            CheckExit(primary, 1, "Invoking the actual tray Exit terminates the primary process");

            var restarted = StartInstance();
            Check(events["claimed"].WaitOne(10000) && events["ready"].WaitOne(10000), "A fresh App can claim the mutex after tray Exit");
            events["exit"].Set();
            CheckExit(restarted, 1, "The restarted App also terminates through tray Exit");

            using (var unavailablePrimary = new Mutex(true, instanceName))
            {
                try
                {
                    var failingSecondary = StartInstance(failMessageDialog: true);
                    Check(failingSecondary.WaitForExit(10000), "A second App exits even when its activation-error dialog cannot be constructed");
                    var failure = Report(failingSecondary, "exit");
                    Check(failingSecondary.ExitCode == 1 && failure.GetProperty("windowCount").GetInt32() == 0 &&
                        failure.GetProperty("messages").GetInt32() == 0 && failure.GetProperty("errors").GetArrayLength() == 0,
                        "Secondary dialog failure is caught and shuts down without dispatcher exceptions or leftover windows");
                }
                finally
                {
                    unavailablePrimary.ReleaseMutex();
                }
            }

            using (var conflictingObject = new EventWaitHandle(false, EventResetMode.AutoReset, instanceName))
            {
                var failedStartup = StartInstance();
                Check(failedStartup.WaitForExit(10000), "A startup lock exception cannot leave a headless App running");
                var failure = Report(failedStartup, "exit");
                Check(failedStartup.ExitCode == 1 && failure.GetProperty("windowCount").GetInt32() == 0 &&
                    failure.GetProperty("errors").GetArrayLength() == 0, "Startup lock exceptions are logged and shut down normally");
            }
        }
        finally
        {
            events["release"].Set();
            foreach (var child in children)
            {
                if (!child.HasExited) { child.Kill(); child.WaitForExit(); }
                child.Dispose();
            }
            foreach (var handle in events.Values) handle.Dispose();
        }
    }

    private static void TestStorage()
    {
        Check(Path.GetFileName(new AppStore().StoreFilePath) == "settings.json", "Default configuration filename is settings.json");
        var firstRun = new AppStore(Path.Combine(TestDirectory, "first-run", "settings.json"));
        var defaults = firstRun.Load();
        Check(defaults.Count == 4 && firstRun.LoadWarning is null, "First run loads starter apps without a warning");
        firstRun.Save(defaults);
        Check(firstRun.Load().Count == 4, "App list round-trips");

        string corruptPath = Path.Combine(TestDirectory, "corrupt.json");
        const string corruptJson = "[{\"Name\":\"Custom app\"},";
        File.WriteAllText(corruptPath, corruptJson);
        var corrupt = new AppStore(corruptPath);
        var fallback = corrupt.Load();
        Check(File.ReadAllText(corruptPath) == corruptJson, "Load never replaces damaged data");
        Check(corrupt.LoadWarning is not null, "Damaged data produces a warning");
        string backup = Directory.GetFiles(TestDirectory, "corrupt.json.*.bak").Single();
        Check(File.ReadAllText(backup) == corruptJson, "Damaged data is backed up exactly");
        corrupt.Save(fallback);
        Check(File.ReadAllText(backup) == corruptJson, "Later saves preserve the damaged-data backup");

        string invalidPath = Path.Combine(TestDirectory, "invalid.json");
        File.WriteAllText(invalidPath, "[null,{\"Name\":null,\"Path\":\"x\"},{\"Name\":\"Valid\",\"Path\":\"cmd.exe\",\"Aliases\":null,\"Arguments\":null,\"Id\":null,\"LaunchCount\":-2}]");
        var invalid = new AppStore(invalidPath);
        var repaired = invalid.Load();
        Check(repaired.Count == 1, "Null and incomplete entries are filtered");
        Check(repaired[0].Aliases == "" && repaired[0].Arguments == "" && repaired[0].LaunchCount == 0 && repaired[0].Id.Length > 0, "Optional fields are normalized");
        Check(invalid.LoadWarning is not null, "Repairs are reported");

        var empty = new AppStore(Path.Combine(TestDirectory, "empty.json"));
        empty.Save([]);
        Check(empty.Load().Count == 0, "An intentionally empty list stays empty");

        var blocked = new AppStore(Path.Combine(TestDirectory, "blocked.json"));
        Directory.CreateDirectory(blocked.StoreFilePath);
        Check(ThrowsStorageError(() => blocked.Save(defaults)), "Save failures reach the caller");
        Check(!Directory.GetFiles(TestDirectory, "*.tmp").Any(), "Failed saves clean up temporary files");

        string lockedPath = Path.Combine(TestDirectory, "locked.json");
        File.WriteAllText(lockedPath, "[]");
        var locked = new AppStore(lockedPath);
        using (var stream = new FileStream(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            locked.Load();
        }
        Check(locked.LoadWarning is not null, "Read errors are reported");
        Check(ThrowsStorageError(() => locked.Save(defaults)), "An unreadable original cannot be overwritten later");
        Check(File.ReadAllText(lockedPath) == "[]", "Read failure leaves the original unchanged");

        var legacy = new AppStore(Path.Combine(TestDirectory, "migration", "apps.json"));
        var legacyItem = new AppItem { Name = "Legacy app", Path = "cmd.exe", Arguments = "/d /c exit 0", LaunchCount = 7 };
        legacy.Save([legacyItem]);
        string originalLegacyJson = File.ReadAllText(legacy.StoreFilePath);
        var upgraded = new AppStore(Path.Combine(TestDirectory, "migration", "settings.json"));
        var imported = upgraded.Load();
        Check(imported.Count == 1 && imported[0].Id == legacyItem.Id && imported[0].LaunchCount == 7 && imported[0].Arguments == legacyItem.Arguments,
            "Existing apps.json data is loaded when settings.json is absent");
        Check(upgraded.LoadWarning is null && !File.Exists(upgraded.StoreFilePath), "Legacy loading does not rewrite files");
        upgraded.Save(imported);
        Check(File.Exists(upgraded.StoreFilePath), "Subsequent saves write settings.json");
        Check(File.ReadAllText(legacy.StoreFilePath) == originalLegacyJson, "Saving settings.json leaves apps.json unchanged");
        legacy.Save([new AppItem { Name = "Stale legacy app", Path = "cmd.exe" }]);
        Check(upgraded.Load()[0].Id == legacyItem.Id, "settings.json takes priority when both files exist");
        upgraded.Save([]);
        Check(upgraded.Load().Count == 0, "An empty settings.json does not resurrect legacy entries");
        File.WriteAllText(upgraded.StoreFilePath, "{broken");
        Check(upgraded.Load().Count == 4 && upgraded.LoadWarning is not null, "Damaged settings.json is reported instead of silently falling back to old data");
        Check(File.ReadAllText(upgraded.StoreFilePath) == "{broken", "Damaged settings.json is preserved");

        var unreadableLegacy = new AppStore(Path.Combine(TestDirectory, "locked-legacy", "apps.json"));
        unreadableLegacy.Save([legacyItem]);
        var protectedUpgrade = new AppStore(Path.Combine(TestDirectory, "locked-legacy", "settings.json"));
        using (var stream = new FileStream(unreadableLegacy.StoreFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            protectedUpgrade.Load();
        }
        Check(protectedUpgrade.LoadWarning is not null && ThrowsStorageError(() => protectedUpgrade.Save(defaults)),
            "Unreadable legacy data prevents saving a replacement list");
        Check(!File.Exists(protectedUpgrade.StoreFilePath), "Read failures do not create settings.json");
    }

    private static void TestWindow()
    {
        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown, ThemeMode = ThemeMode.Light };
        application.Resources["IconFont"] = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
        var window = new MainWindow();
        window.Loaded -= (RoutedEventHandler)Delegate.CreateDelegate(typeof(RoutedEventHandler), window,
            typeof(MainWindow).GetMethod("MainWindow_Loaded", PrivateInstance)!);
        SetField(window, "_store", new AppStore(Path.Combine(TestDirectory, "window.json")));
        try
        {
            TestSaveButton();
            var apps = Field<List<AppItem>>(window, "_allApps");
            var probe = new AppItem { Name = "Launch probe", Path = Environment.GetEnvironmentVariable("ComSpec")!, Arguments = "/d /c exit 0" };
            apps.Add(probe);
            Invoke(window, "RefreshView");
            window.Show();
            Pump(window);
            TestBackdropBeforeLoad(window);
            TestSearchRanking();
            TestMessageDialogs(window);
            TestWindowPlacement(window);
            TestInstanceActivation(window);
            TestActivationEdges(window);
            TestHeader(window);
            TestContentDragRegions(window);
            TestTrayMenu(window);
            Invoke(window, "UpdateSelection", 0);
            var addButton = Descendants(window).OfType<Button>().First(button => Equals(button.ToolTip, "Add custom app"));
            addButton.Focus();
            var enterOnAdd = PressKey(window, addButton, Key.Enter);
            Check(!enterOnAdd.Handled && probe.LaunchCount == 0, "Enter on Add is not hijacked to launch an app");

            var tile = Descendants(window).OfType<Button>().First(button => button.Name == "TileBorder");
            tile.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
            Check(probe.LaunchCount == 0, "Mouse release without a matching press does not launch");
            var peer = FrameworkElementAutomationPeer.CreatePeerForElement(tile)!;
            Check(peer.GetName() == probe.Name && peer.GetPattern(PatternInterface.Invoke) is not null, "App tiles expose a named Invoke action");
            var toggle = (Button)window.FindName("ViewToggleButton");
            Check(FrameworkElementAutomationPeer.CreatePeerForElement(toggle)!.GetName() == "Switch to List View", "View toggle has a readable accessible name");

            var search = (TextBox)window.FindName("SearchBox");
            search.Focus();
            Check(PressKey(window, search, Key.Enter).Handled && probe.LaunchCount == 1, "Enter in search still launches the selected app");

            string blockedPath = Path.Combine(TestDirectory, "window-blocked.json");
            Directory.CreateDirectory(blockedPath);
            SetField(window, "_store", new AppStore(blockedPath));
            Check(!(bool)Invoke(window, "SaveApps")!, "Window catches storage failures");
            Check(((FrameworkElement)window.FindName("StatusPanel")).Visibility == Visibility.Visible &&
                ((Button)window.FindName("RetrySaveButton")).Visibility == Visibility.Visible, "Unsaved changes expose a persistent retry action");
            SetField(window, "_store", new AppStore(Path.Combine(TestDirectory, "window.json")));
            Invoke(window, "RetrySave_Click", window, new RoutedEventArgs());
            Check(Field<string?>(window, "_saveError") is null, "Retry saves pending changes and clears the error");
            Invoke(window, "UpdateHotkeyStatus", false);
            Check(((TextBlock)window.FindName("StatusText")).Text.Contains("Ctrl+Alt+Space"), "Shortcut registration failures are visible");
            Invoke(window, "UpdateHotkeyStatus", true);

            apps.Clear();
            for (int index = 0; index < 80; index++) apps.Add(new AppItem { Name = $"Test App {index}", Path = @"C:\test.exe" });
            SetField(window, "_preferListView", true);
            Invoke(window, "RefreshView");
            Pump(window);
            var scroll = (ScrollViewer)window.FindName("ContentScrollViewer");
            scroll.ScrollToBottom();
            Pump(window);
            search.Text = "Test App";
            Pump(window);
            var list = (ItemsControl)window.FindName("ListItemsControl");
            var selected = (FrameworkElement)list.ItemContainerGenerator.ContainerFromIndex(0);
            double selectedTop = selected.TransformToAncestor(scroll).Transform(new Point()).Y;
            Check(selectedTop >= 0 && selectedTop < scroll.ActualHeight, "Search scrolls the selected first result into view");
            Check(!toggle.IsEnabled && Equals(toggle.ToolTip, "Search results use List View"), "Search view toggle accurately explains its disabled state");
            Invoke(window, "ViewToggle_Click", toggle, new RoutedEventArgs());
            Check(Field<bool>(window, "_preferListView"), "Search cannot change the preferred view");
            search.Text = new string('x', 180);
            Pump(window);
            var emptyText = (TextBlock)window.FindName("EmptyStateText");
            Check(emptyText.ActualWidth <= window.ActualWidth && emptyText.TextTrimming == TextTrimming.CharacterEllipsis, "Long empty-result messages remain within the window");

            search.Clear();
            SetField(window, "_preferListView", false);
            Invoke(window, "RefreshView");
            Pump(window);
            var grid = (ItemsControl)window.FindName("GridItemsControl");
            var tiles = Descendants(grid).OfType<Button>().Where(button => button.Name == "TileBorder").ToList();
            double Top(FrameworkElement element) => element.TransformToAncestor(scroll).Transform(new Point()).Y;
            var thirdRowLabel = Descendants(tiles[12]).OfType<TextBlock>().Last();
            var fourthRowIcon = Descendants(tiles[18]).OfType<Grid>().First(element => element.Width == 40);
            var presenter = Descendants(scroll).OfType<ScrollContentPresenter>().First();
            double viewportBottom = Top(presenter) + presenter.ActualHeight;
            Check(Top(tiles[0]) >= 0 && Top(thirdRowLabel) + thirdRowLabel.ActualHeight <= viewportBottom && Top(fourthRowIcon) >= viewportBottom,
                $"The default window shows exactly three complete grid rows (viewport bottom={viewportBottom})");
            tiles[0].Focus();
            PressKey(window, tiles[0], Key.Right);
            Check(tiles[1].IsKeyboardFocused && Field<int>(window, "_selectedIndex") == 1, "Arrow navigation keeps item focus and selection aligned");
            var tooltip = (ToolTip)tiles[0].ToolTip;
            tooltip.PlacementTarget = tiles[0];
            tooltip.IsOpen = true;
            Pump(window);
            Check(tooltip.Content is StackPanel panel && panel.Children.OfType<TextBlock>().Any(text => text.Text == apps[0].Name), "Tooltips include the full app name");
            tooltip.IsOpen = false;
            tiles[1].ContextMenu!.PlacementTarget = tiles[1];
            tiles[1].ContextMenu!.IsOpen = true;
            Pump(window);
            Check(ReferenceEquals(Invoke(window, "GetContextItem", tiles[1].ContextMenu!.Items[0]), apps[1]), "Item context menus resolve the correct app");
            tiles[1].ContextMenu!.IsOpen = false;

            AppItem moved = apps[0];
            var drop = (DragEventArgs)Activator.CreateInstance(typeof(DragEventArgs), PrivateInstance, null,
                new object[] { new DataObject(typeof(AppItem), moved), DragDropKeyStates.LeftMouseButton, DragDropEffects.Move, tiles[2], new Point() }, null)!;
            drop.RoutedEvent = DragDrop.DropEvent;
            Invoke(window, "AppTile_Drop", tiles[2], drop);
            Check(drop.Handled && ReferenceEquals(apps[2], moved), "Dropping a tile reorders the correct app");
            Check(new AppStore(Path.Combine(TestDirectory, "window.json")).Load()[2].Id == moved.Id, "Drag ordering is persisted");
            var probeButton = new Button { DataContext = probe };
            int launchCountBeforeDrag = probe.LaunchCount;
            SetField(window, "_isDraggingTile", true);
            Invoke(window, "AppItem_Click", probeButton, new RoutedEventArgs());
            SetField(window, "_isDraggingTile", false);
            SetField(window, "_suppressTileClick", true);
            Invoke(window, "AppItem_Click", probeButton, new RoutedEventArgs());
            SetField(window, "_suppressTileClick", false);
            Check(probe.LaunchCount == launchCountBeforeDrag, "Drag clicks and trailing clicks do not launch apps");

            AppItem removed = apps[1];
            int previousCount = apps.Count;
            Invoke(window, "RemoveApp", removed);
            Check(apps.Count == previousCount - 1 && ((FrameworkElement)window.FindName("UndoPanel")).Visibility == Visibility.Visible, "Removing an app exposes undo");
            Invoke(window, "UpdateHotkeyStatus", false);
            Pump(window);
            var statusPanel = (FrameworkElement)window.FindName("StatusPanel");
            var undoPanel = (FrameworkElement)window.FindName("UndoPanel");
            double statusBottom = statusPanel.TransformToAncestor(window).Transform(new Point(0, statusPanel.ActualHeight)).Y;
            double undoTop = undoPanel.TransformToAncestor(window).Transform(new Point()).Y;
            Check(undoTop >= statusBottom, "Notifications and undo do not overlap");
            Invoke(window, "UpdateHotkeyStatus", true);
            Invoke(window, "UndoRemove_Click", window, new RoutedEventArgs());
            Check(apps.Count == previousCount && ReferenceEquals(apps[1], removed), "Undo restores the app at its original position");
            Check(new AppStore(Path.Combine(TestDirectory, "window.json")).Load().Count == previousCount, "Undo is persisted");
            Invoke(window, "RemoveApp", removed);
            Invoke(window, "ClearUndo");
            Invoke(window, "UndoRemove_Click", window, new RoutedEventArgs());
            Check(apps.Count == previousCount - 1 && ((FrameworkElement)window.FindName("UndoPanel")).Visibility == Visibility.Collapsed, "Expired undo cannot restore an old removal");

            string legacyPreferencesPath = Path.Combine(TestDirectory, "window.settings.json");
            const string legacyPreferences = "{\"HideAfterLaunch\":true}";
            File.WriteAllText(legacyPreferencesPath, legacyPreferences);
            Invoke(window, "LoadApps");
            Invoke(window, "LaunchApp", probe, false);
            Check(window.IsVisible && probe.LaunchCount == 2, "Successful launch keeps Luma open, ignoring legacy hide preferences");
            Check(File.ReadAllText(legacyPreferencesPath) == legacyPreferences, "Legacy preferences are left untouched");
            SetField(window, "_store", new AppStore(blockedPath));
            Invoke(window, "LaunchApp", probe, false);
            Check(window.IsVisible && Field<string?>(window, "_saveError") is not null, "Save errors remain visible after launching");
            Check(!(bool)Invoke(window, "PrepareForSessionEnd")! && !Field<bool>(window, "_isExiting"), "Session end is held while changes still cannot be saved");
            SetField(window, "_store", new AppStore(Path.Combine(TestDirectory, "window.json")));
            Check((bool)Invoke(window, "PrepareForSessionEnd")! && Field<bool>(window, "_isExiting") && Field<string?>(window, "_saveError") is null,
                "Session end saves pending changes before allowing the window to close");
            SetField(window, "_isExiting", false);
        }
        finally
        {
            SetField(window, "_isExiting", true);
            window.Close();
            application.Shutdown();
        }
    }

    private static void TestBackdropBeforeLoad(MainWindow window)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        Check(DwmGetWindowAttribute(hwnd, 38, out int backdrop, sizeof(int)) == 0 && backdrop == 3,
            $"Acrylic is applied during SourceInitialized and not overridden by the Fluent theme (type={backdrop})");
        Check((GetWindowLong(hwnd, -16) & 0x00080000) == 0, "The native system menu is stripped before the first paint");

        int Backdrop() => DwmGetWindowAttribute(hwnd, 38, out int value, sizeof(int)) == 0 ? value : -1;
        int DarkMode() => DwmGetWindowAttribute(hwnd, 20, out int value, sizeof(int)) == 0 ? value : -1;
        const string backdropSwitch = "Switch.System.Windows.Appearance.DisableFluentThemeWindowBackdrop";
        Check(AppContext.TryGetSwitch(backdropSwitch, out bool disabled) && disabled, "WPF's Fluent backdrop management is disabled in the test host");
        string lumaConfig = Path.ChangeExtension(typeof(App).Assembly.Location, ".runtimeconfig.json");
        Check(File.Exists(lumaConfig) && System.Text.Json.JsonDocument.Parse(File.ReadAllText(lumaConfig)).RootElement
            .GetProperty("runtimeOptions").GetProperty("configProperties").GetProperty(backdropSwitch).GetBoolean(),
            "Luma's runtimeconfig disables WPF's Fluent backdrop management");

        IntPtr colorSet = Marshal.StringToHGlobalUni("ImmersiveColorSet");
        IntPtr environment = Marshal.StringToHGlobalUni("Environment");
        try
        {
            foreach (bool hidden in new[] { false, true })
            {
                if (hidden) window.Hide();
                Pump(window);
                foreach (ThemeMode theme in new[] { ThemeMode.Dark, ThemeMode.Light })
                {
                    Application.Current.ThemeMode = theme;
                    Pump(window);
                    SendMessage(hwnd, 0x001A, IntPtr.Zero, environment);
                    SendMessage(hwnd, 0x001A, IntPtr.Zero, colorSet);
                    Pump(window);
                    Check(Backdrop() == 3, $"Acrylic survives a {theme} theme switch and settings broadcasts, hidden={hidden} (type={Backdrop()})");
                    Check(DarkMode() == (theme == ThemeMode.Dark ? 1 : 0), $"WPF still applies the {theme} immersive frame mode, hidden={hidden}");
                }
            }
            Invoke(window, "ShowAndFocus");
            Pump(window);
            Check(window.IsVisible && Backdrop() == 3, $"Reopening a hidden window shows Acrylic (type={Backdrop()})");

            var target = HwndSource.FromHwnd(hwnd)!.CompositionTarget!;
            var apply = typeof(DwmBackdrop).GetMethod("Apply", BindingFlags.Static | BindingFlags.NonPublic)!;
            apply.Invoke(null, new object[] { window, 3, true, true });
            Pump(window);
            Check(Backdrop() == 1 && target.BackgroundColor == SystemColors.WindowColor, "High contrast removes Acrylic and uses an opaque system background");
            apply.Invoke(null, new object[] { window, 3, true, false });
            Pump(window);
            Check(Backdrop() == 3 && target.BackgroundColor.A == 0, "Leaving high contrast restores Acrylic");
        }
        finally
        {
            Marshal.FreeHGlobal(colorSet);
            Marshal.FreeHGlobal(environment);
            Application.Current.ThemeMode = ThemeMode.Light;
            window.Show();
            Pump(window);
        }
    }

    private static void TestSearchRanking()
    {
        var rank = typeof(MainWindow).GetMethod("GetSearchRank", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<AppItem, string, int>>();
        var code = new AppItem { Name = "Visual Studio Code", Path = @"C:\Program Files\Microsoft VS Code\Code.exe", Aliases = "vscode editor" };
        var notepad = new AppItem { Name = "Notepad", Path = @"C:\Windows\notepad.exe", Aliases = "txt note editor" };
        var terminal = new AppItem { Name = "Terminal", Path = "\"wt.exe\"" };
        Check(rank(code, "p") == int.MaxValue && rank(code, "Program") == int.MaxValue, "Bare queries do not match unrelated folder names in paths");
        Check(rank(notepad, "notepad") < rank(notepad, "note") && rank(notepad, "note") < rank(code, "studio"),
            "Exact and prefix name matches rank ahead of word matches");
        Check(rank(code, "studio") < rank(code, "vscode") && rank(code, "vscode") < rank(code, "ual"), "Name words rank ahead of aliases, then substrings");
        Check(rank(terminal, "wt") < int.MaxValue, "Quoted target file names are searchable");
        Check(rank(code, @"Microsoft VS\") == int.MaxValue && rank(code, @"VS Code\") < int.MaxValue, "Path-like queries match full paths");
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    private static void TestMessageDialogs(MainWindow owner)
    {
        bool Exercise(Window? dialogOwner, bool confirmation, string message, Action<MessageDialog> action)
        {
            MessageDialog? displayed = null;
            Exception? failure = null;
            var operation = owner.Dispatcher.BeginInvoke(() =>
            {
                try
                {
                    displayed = Application.Current.Windows.OfType<MessageDialog>().Single(dialog => dialog.IsVisible);
                    action(displayed);
                    Pump(displayed);
                }
                catch (Exception error)
                {
                    failure = error;
                }
                finally
                {
                    if (displayed is { IsVisible: true }) displayed.Close();
                }
            }, DispatcherPriority.ApplicationIdle);

            bool accepted = false;
            try
            {
                if (confirmation) accepted = MessageDialog.Confirm(dialogOwner, message, "Luma", MessageBoxImage.Warning);
                else MessageDialog.Show(dialogOwner, message, "Luma", MessageBoxImage.Information);
            }
            finally
            {
                operation.Abort();
            }

            if (failure is not null) throw new InvalidOperationException("Custom message dialog check failed.", failure);
            Check(displayed is not null, "The custom message dialog was displayed");
            return accepted;
        }

        void Click(Button button) => ((IInvokeProvider)FrameworkElementAutomationPeer.CreatePeerForElement(button)!.GetPattern(PatternInterface.Invoke)!).Invoke();

        try
        {
            foreach (ThemeMode theme in new[] { ThemeMode.Light, ThemeMode.Dark })
            {
                Application.Current.ThemeMode = theme;
                Pump(owner);
                Exercise(owner, false, "Selectable error details", dialog =>
                {
                    var text = (TextBox)dialog.FindName("MessageText");
                    var close = (Button)dialog.FindName("CloseButton");
                    text.SelectAll();
                    Check(text.IsReadOnly && text.SelectedText == "Selectable error details", $"Message content remains selectable ({theme})");
                    Check(dialog.Owner == owner && !IsWindowEnabled(new WindowInteropHelper(owner).Handle), $"Message dialog is modal to its owner ({theme})");
                    IntPtr messageHandle = new WindowInteropHelper(dialog).Handle;
                    Check(DwmGetWindowAttribute(messageHandle, 38, out int messageBackdrop, sizeof(int)) == 0 && messageBackdrop == 2 &&
                        (GetWindowLong(messageHandle, -16) & 0x00080000) != 0, $"Message dialogs keep Mica and their native close button ({theme})");
                    Invoke(owner, "ExitApplication");
                    Pump(owner);
                    Check(!Field<bool>(owner, "_isExiting") && dialog.IsVisible, $"Exit while a modal dialog is open keeps the dialog instead of exiting ({theme})");
                    int topmostChanges = 0;
                    EventHandler changed = (_, _) => topmostChanges++;
                    var topmost = System.ComponentModel.DependencyPropertyDescriptor.FromProperty(Window.TopmostProperty, typeof(Window))!;
                    topmost.AddValueChanged(owner, changed);
                    try
                    {
                        Invoke(owner, "ShowAndFocus");
                        Pump(owner);
                        Check(topmostChanges == 0, $"Visible modal activation does not pulse the owner's Topmost state ({theme})");
                        Check(dialog.IsVisible && !IsWindowEnabled(new WindowInteropHelper(owner).Handle), $"Visible modal activation preserves the dialog as the interaction target ({theme})");
                    }
                    finally
                    {
                        topmost.RemoveValueChanged(owner, changed);
                    }
                    IntPtr dialogHandle = new WindowInteropHelper(dialog).Handle;
                    Check(SetWindowPos(dialogHandle, IntPtr.Zero, 50000, 50000, 0, 0, 0x0015), "The test message dialog can be positioned off-screen");
                    Invoke(owner, "ShowAndFocus");
                    Pump(dialog);
                    Check(HasReachableCaption(dialogHandle), $"Reactivation also recovers an off-screen modal dialog ({theme})");
                    Check(close.IsDefault && close.IsCancel && ReferenceEquals(close.Style, dialog.FindResource("AccentButtonStyle")),
                        $"OK uses the native Fluent accent style and keyboard dismissal ({theme})");
                    Check(((Button)dialog.FindName("CancelButton")).Visibility == Visibility.Collapsed, "Information dialogs only show OK");
                    Click(close);
                });

                bool declined = Exercise(owner, true, "Discard unsaved changes?", dialog =>
                {
                    var cancel = (Button)dialog.FindName("CancelButton");
                    var accept = (Button)dialog.FindName("CloseButton");
                    Check(cancel.IsDefault && cancel.IsCancel && !accept.IsDefault && !accept.IsCancel && Equals(accept.Content, "Yes"),
                        $"Confirmation defaults to No and retains cancel semantics ({theme})");
                    Click(cancel);
                });
                Check(!declined, "No does not discard unsaved changes");
                Check(Exercise(owner, true, "Discard unsaved changes?", dialog => Click((Button)dialog.FindName("CloseButton"))),
                    "Explicit Yes accepts the confirmation");
                Check(!Exercise(owner, true, "Discard unsaved changes?", dialog => dialog.Close()), "Closing the confirmation is equivalent to No");
            }

            Exercise(null, false, "Startup notification", dialog =>
            {
                Check(dialog.Owner is null && dialog.WindowStartupLocation == WindowStartupLocation.CenterScreen, "Startup messages can appear without a main window owner");
                Click((Button)dialog.FindName("CloseButton"));
            });

            string longMessage = string.Join(Environment.NewLine, Enumerable.Repeat("Long error details remain selectable and scrollable.", 100));
            Exercise(owner, false, longMessage, dialog =>
            {
                var text = (TextBox)dialog.FindName("MessageText");
                var content = (ScrollViewer)text.Template.FindName("PART_ContentHost", text);
                Check(dialog.ActualHeight <= dialog.MaxHeight && content.ScrollableHeight > 0, "Long messages scroll within the dialog's maximum height");
                Click((Button)dialog.FindName("CloseButton"));
            });
        }
        finally
        {
            Application.Current.ThemeMode = ThemeMode.Light;
            owner.Activate();
            Pump(owner);
        }
    }

    private static void TestWindowPlacement(MainWindow window)
    {
        var usable = typeof(WindowPlacement).GetMethod("HasUsableCaption", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<Rect, IReadOnlyList<Rect>, double, bool>>();
        Rect[] workAreas = [new Rect(0, 0, 1920, 1040)];
        Check(usable(new Rect(100, 100, 680, 460), workAreas, 1), "An accessible window is not treated as off-screen");
        Check(!usable(new Rect(1919, 100, 680, 460), workAreas, 1), "A one-pixel overlap is not considered a usable drag area");
        Check(!usable(new Rect(100, -20, 680, 460), workAreas, 1), "A clipped-off caption requires position recovery");
        Check(usable(new Rect(-1800, 80, 680, 460), [new Rect(-1920, 0, 1920, 1040)], 1), "Negative monitor coordinates remain valid");
        Check(!usable(new Rect(2020, 20, 680, 300), [workAreas[0], new Rect(1920, 500, 1280, 1000)], 1),
            "A gap inside the virtual-screen bounding rectangle is not a monitor");
        Check(usable(new Rect(1750, 100, 680, 460), workAreas, 1) && !usable(new Rect(1750, 100, 680, 460), workAreas, 2),
            "Minimum visible caption width follows the window DPI");
        Check(!usable(new Rect(100, 100, 680, 460), [], 1), "An empty monitor list does not imply a visible caption");

        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        Check(GetWindowRect(hwnd, out NativeWindowRect original), "Original native window bounds are available");
        bool originalTopmost = window.Topmost;
        try
        {
            window.Hide();
            Check(SetWindowPos(hwnd, IntPtr.Zero, 50000, 50000, 0, 0, 0x0015), "The hidden test window is moved outside the desktop");
            Check(!HasReachableCaption(hwnd), "The hidden off-screen position is detected");
            Invoke(window, "ShowAndFocus");
            Pump(window);
            Check(window.IsVisible && HasReachableCaption(hwnd), "Showing a hidden off-screen window restores a reachable caption");
            Check(window.Topmost == originalTopmost, "Recovery does not leave the window permanently topmost");
            GetWindowRect(hwnd, out NativeWindowRect recovered);
            Invoke(window, "ShowAndFocus");
            Pump(window);
            GetWindowRect(hwnd, out NativeWindowRect unchanged);
            Check(recovered.Left == unchanged.Left && recovered.Top == unchanged.Top, "Repeated activation does not reposition an accessible window");
        }
        finally
        {
            SetWindowPos(hwnd, IntPtr.Zero, original.Left, original.Top, original.Right - original.Left, original.Bottom - original.Top, 0x0014);
            window.Show();
            Pump(window);
        }
    }

    private static bool HasReachableCaption(IntPtr hwnd)
    {
        if (!GetWindowRect(hwnd, out NativeWindowRect bounds)) return false;
        var monitor = new NativeMonitorInfo { Size = Marshal.SizeOf<NativeMonitorInfo>() };
        if (!GetMonitorInfo(MonitorFromWindow(hwnd, 2), ref monitor)) return false;
        var usable = typeof(WindowPlacement).GetMethod("HasUsableCaption", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<Rect, IReadOnlyList<Rect>, double, bool>>();
        Rect windowRect = new(bounds.Left, bounds.Top, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top);
        Rect workRect = new(monitor.Work.Left, monitor.Work.Top, monitor.Work.Right - monitor.Work.Left, monitor.Work.Bottom - monitor.Work.Top);
        return usable(windowRect, new[] { workRect }, GetDpiForWindow(hwnd) / 96.0);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeWindowRect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMonitorInfo
    {
        public int Size;
        public NativeWindowRect Monitor;
        public NativeWindowRect Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out NativeWindowRect rect);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int left, int top, int width, int height, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref NativeMonitorInfo info);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    private static void TestInstanceActivation(MainWindow window)
    {
        var search = (TextBox)window.FindName("SearchBox");
        string originalQuery = search.Text;
        string originalTitle = window.Title;
        try
        {
            window.Title = "Activation target with a different title";
            search.Text = "Launch";
            foreach (bool minimized in new[] { false, true })
            {
                if (minimized)
                {
                    window.WindowState = WindowState.Minimized;
                }
                else
                {
                    window.Hide();
                }
                Pump(window);
                Check(minimized ? window.WindowState == WindowState.Minimized : !window.IsVisible,
                    $"Primary window starts {(minimized ? "minimized" : "hidden")}");

                using var child = StartActivationSender();
                Check(child.WaitForExit(15000), "Activation sender exits promptly");
                Check(child.ExitCode == 0, "Second process finds and directly notifies the primary window");
                Pump(window);
                Check(window.IsVisible && window.WindowState == WindowState.Normal,
                    $"Second process restores the {(minimized ? "minimized" : "hidden")} primary window");
                Check(search.Text == "Launch" && search.SelectedText == search.Text, "Reactivation preserves and selects the search query");
            }
        }
        finally
        {
            window.Show();
            window.WindowState = WindowState.Normal;
            window.Title = originalTitle;
            search.Text = originalQuery;
            Pump(window);
        }
    }

    private static Process StartActivationSender(string? readyEventName = null)
    {
        var startInfo = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        startInfo.ArgumentList.Add("--activate-instance");
        if (readyEventName is not null) startInfo.ArgumentList.Add(readyEventName);
        return Process.Start(startInfo)!;
    }

    private static string PrimaryWindowProperty => (string)typeof(App)
        .GetField("PrimaryWindowProperty", BindingFlags.Static | BindingFlags.NonPublic)!.GetRawConstantValue()!;

    private static void RegisterActivationWindow(IntPtr hwnd)
    {
        object? warning = typeof(App).GetMethod("RegisterMainWindow", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, new object[] { hwnd });
        if (warning is not null) throw new InvalidOperationException(warning.ToString());
    }

    private static void PumpUntilExit(Window window, Process child)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task completion = child.WaitForExitAsync(timeout.Token);
        var frame = new DispatcherFrame();
        _ = completion.ContinueWith(_ => window.Dispatcher.BeginInvoke(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
        completion.GetAwaiter().GetResult();
        Pump(window);
    }

    private static void TestActivationEdges(MainWindow window)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        Check(GetProp(hwnd, PrimaryWindowProperty) == new IntPtr(1), "Only the initialized main window advertises its activation marker");
        var filter = new MessageFilterStatus { Size = (uint)Marshal.SizeOf<MessageFilterStatus>() };
        Check(ChangeWindowMessageFilterEx(hwnd, App.ShowWindowMessage, 1, ref filter) && filter.ExtendedStatus is 1 or 3,
            "The parameterless activation message was already allowed through UIPI");

        window.Hide();
        SendMessage(hwnd, App.ShowWindowMessage, new IntPtr(1), IntPtr.Zero);
        Pump(window);
        Check(!window.IsVisible, "Activation ignores messages carrying unexpected parameters");

        string originalTitle = window.Title;
        var decoy = new Window { Title = "Luma", Width = 180, Height = 80, ShowInTaskbar = false };
        try
        {
            window.Title = "Actual primary window";
            decoy.Show();
            Pump(window);
            Check(GetProp(new WindowInteropHelper(decoy).Handle, PrimaryWindowProperty) == IntPtr.Zero,
                "A same-title WPF window does not advertise the primary marker");
            using var child = StartActivationSender();
            Check(child.WaitForExit(5000) && child.ExitCode == 0, "Activation bypasses a same-title WPF window");
            Pump(window);
            Check(window.IsVisible, "The marked main window is restored despite a title collision");
        }
        finally
        {
            decoy.Close();
            window.Title = originalTitle;
        }

        window.Hide();
        RemoveProp(hwnd, PrimaryWindowProperty);
        string readyName = "Local\\LumaActivationReady-" + Guid.NewGuid().ToString("N");
        using var ready = new EventWaitHandle(false, EventResetMode.AutoReset, readyName);
        var registration = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        registration.Tick += (_, _) =>
        {
            registration.Stop();
            RegisterActivationWindow(hwnd);
        };
        try
        {
            using var child = StartActivationSender(readyName);
            Check(ready.WaitOne(5000) && !child.HasExited, "A second process waits when the primary window is not registered yet");
            registration.Start();
            PumpUntilExit(window, child);
            Check(child.ExitCode == 0 && window.IsVisible, "Delayed registration is discovered and the primary window is restored");
        }
        finally
        {
            registration.Stop();
            RegisterActivationWindow(hwnd);
        }

        RemoveProp(hwnd, PrimaryWindowProperty);
        try
        {
            var elapsed = Stopwatch.StartNew();
            using var child = StartActivationSender();
            Check(child.WaitForExit(6000) && child.ExitCode == 1 && elapsed.Elapsed >= TimeSpan.FromSeconds(1.5),
                "An unavailable activation target times out instead of waiting indefinitely");
        }
        finally
        {
            RegisterActivationWindow(hwnd);
        }

        TestModalActivation(window);
    }

    private static void TestModalActivation(MainWindow window)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        var search = (TextBox)window.FindName("SearchBox");
        string originalQuery = search.Text;
        string originalTitle = window.Title;
        try
        {
            window.Title = "Marked main window behind a message dialog";
            search.Text = "Launch";
            search.Select(1, 2);
            var startInfo = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
            startInfo.ArgumentList.Add("--activate-modal");
            startInfo.ArgumentList.Add(hwnd.ToInt64().ToString(System.Globalization.CultureInfo.InvariantCulture));
            using var child = Process.Start(startInfo)!;
            MessageDialog.Show(window, "Isolated activation regression check.", "Luma", MessageBoxImage.Information);
            Check(child.WaitForExit(10000) && child.ExitCode == 0, "Custom message-dialog activation completed from an independent process");
            Check(window.IsVisible && window.WindowState == WindowState.Normal, "Modal activation restored the minimized main window");
            Check(search.SelectionLength == 2, "Modal activation did not refocus or select the search box");
        }
        finally
        {
            window.Title = originalTitle;
            search.Text = originalQuery;
            window.WindowState = WindowState.Normal;
            window.Activate();
            Pump(window);
        }
    }

    private static void RunModalActivationSender(IntPtr hwnd)
    {
        IntPtr popup = IntPtr.Zero;
        bool WaitFor(Func<bool> condition)
        {
            var elapsed = Stopwatch.StartNew();
            while (!condition())
            {
                if (elapsed.Elapsed >= TimeSpan.FromSeconds(5)) return false;
                Task.Delay(20).GetAwaiter().GetResult();
            }
            return true;
        }

        try
        {
            Check(WaitFor(() => (popup = FindNativeDialog(hwnd, true)) != IntPtr.Zero && IsWindowVisible(popup)),
                "The custom message dialog appeared in the test process");
            Check(GetProp(popup, PrimaryWindowProperty) == IntPtr.Zero, "The same-title message dialog is not marked as the main window");
            ShowWindow(hwnd, 6);
            Check(WaitFor(() => IsIconic(hwnd)), "The modal owner was minimized before activation");
            var activation = (Task)typeof(App).GetMethod("TryShowExistingInstanceAsync", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, null)!;
            activation.GetAwaiter().GetResult();
            Check(activation.GetType().GetProperty("Result")!.GetValue(activation)!.ToString() == "Sent", "The modal owner received a targeted activation request");
            Check(WaitFor(() => !IsIconic(hwnd) && IsWindowVisible(hwnd) && IsWindowVisible(popup)),
                "The main window and its message dialog were restored while the modal loop was running");
            Check(!IsWindowEnabled(hwnd) && IsWindowEnabled(popup), "The message dialog remains the enabled interaction target");
        }
        finally
        {
            if (popup == IntPtr.Zero) popup = FindNativeDialog(hwnd, false);
            if (popup != IntPtr.Zero) SendMessage(popup, 0x0010, IntPtr.Zero, IntPtr.Zero);
        }
    }

    private static IntPtr FindNativeDialog(IntPtr owner, bool requireOwner)
    {
        GetWindowThreadProcessId(owner, out uint targetProcessId);
        IntPtr found = IntPtr.Zero;
        EnumWindows((IntPtr candidate, IntPtr parameter) =>
        {
            GetWindowThreadProcessId(candidate, out uint processId);
            if (processId != targetProcessId || !IsWindowVisible(candidate) || GetProp(candidate, PrimaryWindowProperty) != IntPtr.Zero ||
                (requireOwner && GetWindow(candidate, 4) != owner)) return true;
            var className = new System.Text.StringBuilder(128);
            GetClassName(candidate, className, className.Capacity);
            if (!className.ToString().StartsWith("HwndWrapper[", StringComparison.Ordinal)) return true;
            found = candidate;
            return false;
        }, IntPtr.Zero);
        return found;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MessageFilterStatus
    {
        public uint Size;
        public uint ExtendedStatus;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetProp(IntPtr hwnd, string name);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr RemoveProp(IntPtr hwnd, string name);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeWindowMessageFilterEx(IntPtr hwnd, uint message, uint action, ref MessageFilterStatus status);

    private delegate bool EnumWindowsCallback(IntPtr hwnd, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsCallback callback, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hwnd, uint command);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hwnd, int command);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowEnabled(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, System.Text.StringBuilder name, int count);

    private static void TestHeader(MainWindow window)
    {
        var header = (FrameworkElement)window.FindName("HeaderBar");
        var search = (TextBox)window.FindName("SearchBox");
        var view = (Button)window.FindName("ViewToggleButton");
        var add = (Button)window.FindName("HeaderAddButton");
        var close = (Button)window.FindName("CloseWindowButton");
        var chrome = WindowChrome.GetWindowChrome(window);
        Check(chrome.CaptionHeight == 56 && !chrome.UseAeroCaptionButtons, "Header keeps a single custom caption without native caption buttons");

        foreach (ThemeMode theme in new[] { ThemeMode.Light, ThemeMode.Dark })
        {
            Application.Current.ThemeMode = theme;
            search.ApplyTemplate();
            Pump(window);
            Check(window.Content is Border { BorderThickness: var thickness } && thickness == new Thickness(0),
                $"Main window has no application-drawn outer border ({theme})");
            Check(((Border)header).BorderThickness == new Thickness(0, 0, 0, 1),
                $"Header divider remains visible ({theme})");
            Check(header.ActualHeight == 56 && search.ActualHeight == 32 && view.ActualHeight == 32 && add.ActualHeight == 32 && close.ActualHeight == 32,
                $"Header controls share a stable height ({theme})");
            Check(search.ActualWidth > 400 && search.ReadLocalValue(Control.TemplateProperty) == DependencyProperty.UnsetValue,
                $"Search fills the available width using the native Fluent template ({theme})");
            Check(new[] { view, add, close }.All(button => button.ReadLocalValue(Control.TemplateProperty) == DependencyProperty.UnsetValue &&
                button.ReadLocalValue(FrameworkElement.StyleProperty) == DependencyProperty.UnsetValue), $"Header buttons retain native Fluent templates ({theme})");
            TestGlassControls(window, search, new[] { view, add, close }, theme);

            double initialWidth = search.ActualWidth;
            double addLeft = add.TranslatePoint(new Point(), window).X;
            double closeLeft = close.TranslatePoint(new Point(), window).X;
            Check(Math.Abs(closeLeft - addLeft - add.ActualWidth - 48) < 0.1, $"Close is separated from app actions by 48 DIP ({theme})");
            double dragTop = add.TranslatePoint(new Point(), window).Y;
            Check(new[] { 1, 12, 24, 36, 47 }.All(offset =>
                NativeHitTest(window, new Point(addLeft + add.ActualWidth + offset, dragTop + add.ActualHeight / 2)) == 2),
                $"The full Add-to-close gap is a native caption drag region ({theme})");
            Check(new[] { view, add, close }.All(button => NativeHitTest(window,
                button.TranslatePoint(new Point(button.ActualWidth / 2, button.ActualHeight / 2), window)) == 1),
                $"Buttons beside the drag gap remain client input regions ({theme})");
            search.Text = "Launch";
            search.Focus();
            CommandManager.InvalidateRequerySuggested();
            Pump(window);
            var clear = search.Template.FindName("DeleteButton", search) as ButtonBase;
            Check(clear is not null && clear.IsVisible && clear.IsEnabled && clear.ActualWidth > 0 && clear.ActualHeight > 0,
                $"Search exposes its native clear button ({theme})");
            Check(Math.Abs(search.ActualWidth - initialWidth) < 0.1 && Math.Abs(add.TranslatePoint(new Point(), window).X - addLeft) < 0.1,
                $"Typing and the clear button do not shift the toolbar ({theme})");
            ((IInvokeProvider)FrameworkElementAutomationPeer.CreatePeerForElement(clear!)!.GetPattern(PatternInterface.Invoke)!).Invoke();
            Pump(window);
            Check(search.Text.Length == 0 && search.IsKeyboardFocusWithin, $"Native clear empties the query and keeps input focus ({theme})");
            Check(((TextBlock)window.FindName("SearchPlaceholder")).Visibility == Visibility.Visible, $"Clearing restores the placeholder ({theme})");

            Point iconPoint = search.TranslatePoint(new Point(16, 16), window);
            var hit = window.InputHitTest(iconPoint) as DependencyObject;
            Check(hit is not null && (ReferenceEquals(hit, search) || search.IsAncestorOf(hit)), $"Search icon clicks hit the TextBox ({theme})");
            Check(NativeHitTest(window, iconPoint) == 1, $"Search icon is a client input region, not a drag region ({theme})");
            Check(NativeHitTest(window, header.TranslatePoint(new Point(header.ActualWidth / 2, 5), window)) == 2,
                $"Top padding remains a native caption drag region ({theme})");
            Check(NativeHitTest(window, new Point(window.ActualWidth / 2, window.ActualHeight - 20)) == 1,
                $"Empty content stays a client region ({theme})");
        }

        Application.Current.ThemeMode = ThemeMode.Light;
        ((IInvokeProvider)FrameworkElementAutomationPeer.CreatePeerForElement(close)!.GetPattern(PatternInterface.Invoke)!).Invoke();
        Pump(window);
        Check(!window.IsVisible && !Field<bool>(window, "_isExiting"), "Close still hides Luma instead of exiting");
        window.Show();
        Pump(window);
    }

    private static void TestContentDragRegions(MainWindow window)
    {
        var apps = Field<List<AppItem>>(window, "_allApps");
        AppItem[] originalApps = apps.ToArray();
        bool originalView = Field<bool>(window, "_preferListView");
        var search = (TextBox)window.FindName("SearchBox");
        string originalQuery = search.Text;
        var scroll = (ScrollViewer)window.FindName("ContentScrollViewer");

        void CheckPoint(Point point, bool expected, string name)
        {
            var hit = window.InputHitTest(point) as DependencyObject;
            Check(hit is not null && (bool)Invoke(window, "CanDragFromContent", hit)! == expected,
                $"{name} (hit: {hit?.GetType().Name ?? "none"})");
        }

        void CheckElement(FrameworkElement element, bool expected, string name) =>
            CheckPoint(element.TranslatePoint(new Point(element.ActualWidth / 2, element.ActualHeight / 2), window), expected, name);

        try
        {
            apps.Clear();
            apps.Add(new AppItem { Name = "First drag target", Path = @"C:\drag-test.exe" });
            apps.Add(new AppItem { Name = "Second drag target", Path = @"C:\drag-test.exe" });
            SetField(window, "_preferListView", false);
            search.Clear();
            Invoke(window, "RefreshView");
            Pump(window);

            CheckPoint(scroll.TranslatePoint(new Point(scroll.ActualWidth / 2, scroll.ActualHeight - 10), window), true,
                "Blank space below apps can drag the window");
            var grid = (ItemsControl)window.FindName("GridItemsControl");
            var tiles = Descendants(grid).OfType<Button>().Where(button => button.Name == "TileBorder").ToArray();
            CheckElement(tiles[0], false, "Grid app tiles retain their own mouse interactions");
            var label = Descendants(tiles[0]).OfType<TextBlock>().Last();
            CheckElement(label, false, "App labels cannot initiate a window drag");
            Check(!(bool)Invoke(window, "CanDragFromContent", label.Inlines.FirstInline)!, "Inline app text is safely excluded from window dragging");
            Point firstTile = tiles[0].TranslatePoint(new Point(), window);
            Point secondTile = tiles[1].TranslatePoint(new Point(), window);
            CheckPoint(new Point((firstTile.X + tiles[0].ActualWidth + secondTile.X) / 2, firstTile.Y + tiles[0].ActualHeight / 2), true,
                "Gaps between grid tiles can drag the window");

            SetField(window, "_preferListView", true);
            Invoke(window, "RefreshView");
            Pump(window);
            var list = (ItemsControl)window.FindName("ListItemsControl");
            var rows = Descendants(list).OfType<Button>().Where(button => button.Name == "RowBorder").ToArray();
            CheckElement(rows[0], false, "List rows remain launch buttons rather than drag surfaces");
            Point firstRow = rows[0].TranslatePoint(new Point(), window);
            Point secondRow = rows[1].TranslatePoint(new Point(), window);
            CheckPoint(new Point(firstRow.X + rows[0].ActualWidth / 2, (firstRow.Y + rows[0].ActualHeight + secondRow.Y) / 2), true,
                "Gaps between list rows can drag the window");

            for (int index = 2; index < 60; index++) apps.Add(new AppItem { Name = $"Scroll app {index}", Path = @"C:\drag-test.exe" });
            Invoke(window, "RefreshView");
            Pump(window);
            var scrollbar = Descendants(scroll).OfType<ScrollBar>().Single(bar => bar.Orientation == Orientation.Vertical && bar.IsVisible);
            CheckElement(scrollbar, false, "Scrollbar tracks do not initiate window dragging");
            var thumb = Descendants(scrollbar).OfType<Thumb>().First(element => element.ActualWidth > 0 && element.ActualHeight > 0);
            CheckElement(thumb, false, "Scrollbar thumbs remain available for scrolling");

            search.Text = "no matching drag targets";
            Pump(window);
            CheckElement((TextBlock)window.FindName("EmptyStateText"), true, "Empty-state text can be used to drag the window");
            var emptyPanel = (FrameworkElement)window.FindName("EmptyStatePanel");
            CheckElement(Descendants(emptyPanel).OfType<Button>().Single(), false, "Empty-state Add remains clickable");
            CheckElement(search, false, "Search stays outside content dragging");
            CheckElement((Button)window.FindName("HeaderAddButton"), false, "Header actions stay outside content dragging");
            Check(!(bool)Invoke(window, "CanDragFromContent", new object?[] { null })!, "A missing hit target never starts window dragging");
        }
        finally
        {
            apps.Clear();
            apps.AddRange(originalApps);
            SetField(window, "_preferListView", originalView);
            search.Text = originalQuery;
            Invoke(window, "RefreshView");
            Pump(window);
        }
    }

    private static void TestGlassControls(Window window, TextBox search, Button[] buttons, ThemeMode theme)
    {
        var mouseOverKey = (DependencyPropertyKey)typeof(UIElement).GetField("IsMouseOverPropertyKey", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var pressedKey = (DependencyPropertyKey)typeof(ButtonBase).GetField("IsPressedPropertyKey", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        search.Focus();
        foreach (bool hovered in new[] { false, true })
        {
            search.SetValue(mouseOverKey, hovered);
            Pump(window);
            var searchBorder = (Border)search.Template.FindName("ContentBorder", search);
            Check(IsTransparent(searchBorder.Background) && searchBorder.BorderThickness == new Thickness(0),
                $"Focused search remains transparent without an underline, hover={hovered} ({theme})");
        }
        search.SetValue(mouseOverKey, false);

        foreach (Button button in buttons)
        {
            button.ApplyTemplate();
            Check(button.Focusable && button.FocusVisualStyle is not null, $"{button.Name} retains native keyboard focus feedback ({theme})");
            foreach (var state in new[]
            {
                (Name: "Default", Hover: false, Pressed: false, Enabled: true),
                (Name: "Hover", Hover: true, Pressed: false, Enabled: true),
                (Name: "Pressed", Hover: true, Pressed: true, Enabled: true),
                (Name: "Disabled", Hover: false, Pressed: false, Enabled: false)
            })
            {
                button.SetValue(mouseOverKey, state.Hover);
                button.SetValue(pressedKey, state.Pressed);
                button.IsEnabled = state.Enabled;
                Pump(window);
                var border = (Border)button.Template.FindName("ContentBorder", button);
                bool subtleBackground = state.Enabled && state.Hover
                    ? border.Background is SolidColorBrush { Color.A: > 0 and < 64 }
                    : IsTransparent(border.Background);
                Check(subtleBackground && IsTransparent(border.BorderBrush), $"{button.Name} {state.Name} uses transparent glass-friendly chrome ({theme})");
            }
            button.IsEnabled = true;
        }
    }

    private static bool IsTransparent(Brush? brush) => brush is null || brush.Opacity == 0 || brush is SolidColorBrush { Color.A: 0 };

    private static void TestTrayMenu(Window window)
    {
        Point anchor = window.PointToScreen(new Point(20, 80));
        Invoke(window, "ShowTrayMenu", (int)anchor.X, (int)anchor.Y);
        Pump(window);
        var menu = PresentationSource.CurrentSources.OfType<HwndSource>()
            .SelectMany(source => source.RootVisual is { } root ? Descendants(root) : Enumerable.Empty<DependencyObject>())
            .OfType<ContextMenu>()
            .Single(candidate => candidate.IsOpen && candidate.Items.OfType<MenuItem>().Any(item => Equals(item.Header, "Open Luma")));
        try
        {
            Check(menu.Items.Count == 3 && menu.Items.OfType<MenuItem>().Select(item => item.Header).SequenceEqual(new[] { "Open Luma", "Exit" }),
                "Tray menu contains only Open Luma, a separator, and Exit");
        }
        finally
        {
            menu.IsOpen = false;
            window.Activate();
        }
    }

    private static int NativeHitTest(Window window, Point point)
    {
        Point screenPoint = window.PointToScreen(point);
        int coordinates = ((int)Math.Round(screenPoint.Y) << 16) | ((int)Math.Round(screenPoint.X) & 0xFFFF);
        return SendMessage(new WindowInteropHelper(window).Handle, 0x0084, IntPtr.Zero, new IntPtr(coordinates)).ToInt32();
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    private static void TestSaveButton()
    {
        var dialog = new EditAppDialog();
        try
        {
            dialog.Show();
            var save = Descendants(dialog).OfType<Button>().Single(button => Equals(button.Content, "Save"));
            var mouseOverKey = (DependencyPropertyKey)typeof(UIElement).GetField("IsMouseOverPropertyKey", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
            var pressedKey = (DependencyPropertyKey)typeof(ButtonBase).GetField("IsPressedPropertyKey", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;

            foreach (ThemeMode theme in new[] { ThemeMode.Light, ThemeMode.Dark })
            {
                Application.Current.ThemeMode = theme;
                save.ApplyTemplate();
                Pump(dialog);
                Check(ReferenceEquals(save.Style, dialog.FindResource("AccentButtonStyle")), $"Save uses the built-in Fluent accent style ({theme})");
                Check(new[] { Control.BackgroundProperty, Control.ForegroundProperty, Control.BorderThicknessProperty, Control.PaddingProperty, Control.TemplateProperty }
                    .All(property => save.ReadLocalValue(property) == DependencyProperty.UnsetValue), $"Save has no custom appearance overrides ({theme})");

                foreach (var state in new[]
                {
                    (Name: "Default", Hover: false, Pressed: false, Enabled: true, Brush: "AccentFillColorDefaultBrush"),
                    (Name: "Hover", Hover: true, Pressed: false, Enabled: true, Brush: "AccentFillColorSecondaryBrush"),
                    (Name: "Pressed", Hover: true, Pressed: true, Enabled: true, Brush: "AccentFillColorTertiaryBrush"),
                    (Name: "Disabled", Hover: false, Pressed: false, Enabled: false, Brush: "AccentFillColorDisabledBrush")
                })
                {
                    save.SetValue(mouseOverKey, state.Hover);
                    save.SetValue(pressedKey, state.Pressed);
                    save.IsEnabled = state.Enabled;
                    Pump(dialog);
                    var border = Descendants(save).OfType<Border>().First(element => element.Background is not null);
                    var actual = (SolidColorBrush)border.Background;
                    var expected = (SolidColorBrush)dialog.FindResource(state.Brush);
                    Check(actual.Color == expected.Color && actual.Opacity == expected.Opacity,
                        $"Save {state.Name} uses the native accent fill ({theme}): {actual.Color}, opacity={actual.Opacity}");
                }
                save.IsEnabled = true;
            }
        }
        finally
        {
            dialog.Close();
            Application.Current.ThemeMode = ThemeMode.Light;
        }
    }

    private static KeyEventArgs PressKey(Window window, UIElement target, Key key)
    {
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!, Environment.TickCount, key)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        target.RaiseEvent(args);
        return args;
    }

    private static void Pump(Window window)
    {
        window.UpdateLayout();
        window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }

    private static T Field<T>(object instance, string name) => (T)instance.GetType().GetField(name, PrivateInstance)!.GetValue(instance)!;
    private static void SetField(object instance, string name, object value) => instance.GetType().GetField(name, PrivateInstance)!.SetValue(instance, value);

    private static bool ThrowsStorageError(Action action)
    {
        try { action(); return false; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
    }

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException(name);
        _checks++;
        Console.WriteLine("PASS " + name);
    }

    private static object? Invoke(object instance, string name, params object?[] args) => instance.GetType().GetMethod(name, PrivateInstance)!.Invoke(instance, args);
}