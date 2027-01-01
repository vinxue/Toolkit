using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PdfAir.Controls;
using PdfAir.Core;
using PdfAir.Core.Pdfium;
using PdfAir.Views;

namespace PdfAir.ImageSelectionTests;

internal static class Program
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly List<object> ScanBenchmarks = [];
    private static readonly List<object> SearchBenchmarks = [];
    private static readonly List<object> OutlineFocusChecks = [];
    private static readonly List<object> PasswordLayoutChecks = [];
    private static readonly List<object> RecentLayoutChecks = [];
    private static readonly List<object> SettingsSwitchChecks = [];

    [STAThread]
    private static int Main(string[] args)
    {
        bool recentOnly = args.Contains("--recent");
        bool preferencesOnly = args.Contains("--preferences");
        bool passwordOnly = args.Contains("--password");
        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
#pragma warning disable WPF0001
        application.ThemeMode = ThemeMode.Light;
#pragma warning restore WPF0001
        application.Resources["IconFont"] = new FontFamily("Segoe Fluent Icons");
        application.Resources["IconButton"] = new Style(typeof(ButtonBase));
        application.Resources["IconToggleButton"] = new Style(typeof(ToggleButton));
        application.Resources["IconRadioButton"] = new Style(typeof(RadioButton));
        application.Resources["CaptionText"] = new Style(typeof(TextBlock));
        application.Resources["AccentButtonStyle"] = new Style(typeof(Button));
        application.Resources["ToolbarSeparator"] = new Style(typeof(Border));
        application.Resources["SmallIconButton"] = new Style(typeof(Button));
        application.Resources["DocumentTabItem"] = new Style(typeof(ListBoxItem));
        var errors = new List<Exception>();
        application.DispatcherUnhandledException += (_, args) => { errors.Add(args.Exception); args.Handled = true; };
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var work = RunAsync(errors, recentOnly, preferencesOnly, passwordOnly);
        var frame = new DispatcherFrame();
        _ = work.ContinueWith(_ => application.Dispatcher.BeginInvoke(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
        try
        {
            work.GetAwaiter().GetResult();
            Console.WriteLine(JsonSerializer.Serialize(passwordOnly ? (object)new
            {
                passed = true, scope = "password", passwordLayoutChecks = PasswordLayoutChecks,
            } : preferencesOnly ? (object)new
            {
                passed = true, scope = "preferences", switchOnlyHitTargets = true, settingsSwitchChecks = SettingsSwitchChecks,
            } : recentOnly ? (object)new
            {
                passed = true, scope = "recent", welcomeButtonsFillRows = true, recentFileSizes = true, recentLayoutChecks = RecentLayoutChecks,
            } : new
            {
                passed = true, originalResolution = true, softMask = true, nestedForm = true,
                rotatedPage = true, pageUnchanged = true, selectionExclusive = true,
                contextMenuTarget = true,
                documentDefaultsIsolated = true,
                preferencesCompactLayout = true, switchOnlyHitTargets = true, disabledRowFeedback = true,
                preferencesMaximizedBounds = true, switchInsets = true,
                imageClipping = true, hiddenImagesExcluded = true, reloadViewState = true, categoryScrollReset = true,
                pendingCopyAndSaveClose = true, pendingDocumentSwitch = true,
                completedReadAfterUnload = true, clipboardWritten = false, userSettingsAccessed = false,
                lazyImageMasks = true, imageProcessingLimits = true, imageFailureReporting = true,
                defaultZoomMapping = true, scanBenchmarks = ScanBenchmarks,
                opaqueExportCompositing = true, canceledMenuFailuresSilent = true,
                welcomeButtonsFillRows = true,
                cachedTilesAfterViewportResize = true,
                viewportPresentationCancellation = true,
                stableTabSwitching = true,
                searchBenchmarks = SearchBenchmarks,
                responsiveSearchPublication = true,
                outlineFocusChecks = OutlineFocusChecks,
                passwordLayoutChecks = PasswordLayoutChecks,
                recentFileSizes = true, recentLayoutChecks = RecentLayoutChecks,
                settingsSwitchChecks = SettingsSwitchChecks,
            }, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }

    private static async Task RunAsync(List<Exception> errors, bool recentOnly, bool preferencesOnly, bool passwordOnly)
    {
        string directory = Path.Combine(Path.GetTempPath(), "PdfAirImages-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            if (passwordOnly)
            {
                await TestPasswordLayoutAsync();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                if (errors.Count > 0) throw new AggregateException("Unexpected dispatcher exceptions.", errors);
                return;
            }
            TestDefaultZoomMapping();
            TestImageEncoders();
            string path = Path.Combine(directory, "images.pdf");
            WritePdf(path, rotation: 0);
            if (preferencesOnly)
            {
                await TestStandaloneSwitchModuleAsync();
                await TestPreferenceDefaultsAsync(path);
                await TestPreferenceLayoutAsync();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                if (errors.Count > 0) throw new AggregateException("Unexpected dispatcher exceptions.", errors);
                return;
            }
            if (recentOnly)
            {
                await TestRecentFileSizesAsync(directory);
                await TestWelcomeHitTargetsAsync(path);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                if (errors.Count > 0) throw new AggregateException("Unexpected dispatcher exceptions.", errors);
                return;
            }
            await TestStandaloneSwitchModuleAsync();
            await TestPasswordLayoutAsync();
            await BenchmarkSearchInputAsync(directory);
            await TestViewportPresentationAsync(path);
            await TestTabSwitchingAsync(path);
            await TestOutlineFocusAsync(path);
            await TestCachedViewportResizeAsync(directory);
            await TestRecentFileSizesAsync(directory);
            await TestWelcomeHitTargetsAsync(path);
            await TestExtractionAsync(path);
            await TestSelectionAsync(path);
            await TestContextMenuAsync(path);
            await TestPreferenceDefaultsAsync(path);
            await TestPreferenceLayoutAsync();
            await TestPendingReadAsync(path, closeDocument: true);
            await TestPendingReadAsync(path, closeDocument: false);
            await TestCompletedReadAsync(path);
            await TestLazyImageValidationAsync(path);
            await TestImageLimitsAsync(directory);
            await TestCanceledMenuFailureAsync(directory);
            await BenchmarkImageScansAsync(directory);
            await TestReloadAsync(path);
            await TestClippedImagesAsync(directory);
            string rotatedPath = Path.Combine(directory, "rotated.pdf");
            WritePdf(rotatedPath, rotation: 90);
            await TestExtractionAsync(rotatedPath);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (errors.Count > 0) throw new AggregateException("Unexpected dispatcher exceptions.", errors);
        }
        finally
        {
            await PdfiumWorker.Run(() => { });
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task TestPasswordActionsAsync()
    {
        var owner = new Window
        {
            Width = 900, Height = 600, ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
        };
        try
        {
            owner.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            foreach (var action in new[]
            {
                (Name: "Enter", Key: "\r", Expected: true),
                (Name: "Escape", Key: "\u001b", Expected: false),
                (Name: "Cancel", Key: "", Expected: false),
            })
            {
                var dialog = (PasswordDialog)Activator.CreateInstance(typeof(PasswordDialog), PrivateInstance,
                    null, ["design-review.pdf", false], null)!;
                dialog.Owner = owner;
                dialog.ShowActivated = false;
                Exception? failure = null;
                _ = dialog.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
                {
                    try
                    {
                        Require(GetWindowRect(new WindowInteropHelper(dialog).Handle, out var dialogBounds),
                            "Cannot read password window bounds.");
                        Require(GetWindowRect(new WindowInteropHelper(owner).Handle, out var ownerBounds),
                            "Cannot read password owner bounds.");
                        double horizontalOffset = (dialogBounds.Left + dialogBounds.Right - ownerBounds.Left - ownerBounds.Right) / 2.0;
                        double verticalOffset = (dialogBounds.Top + dialogBounds.Bottom - ownerBounds.Top - ownerBounds.Bottom) / 2.0;
                        Require(Math.Abs(horizontalOffset) <= 3 && Math.Abs(verticalOffset) <= 3,
                            $"Password dialog center offset: {horizontalOffset}, {verticalOffset} pixels.");
                        var password = (PasswordBox)dialog.FindName("PasswordInput");
                        password.Password = "test-password";
                        if (action.Key.Length > 0)
                        {
                            var scope = PresentationSource.FromVisual(dialog);
                            Require(AccessKeyManager.IsKeyRegistered(scope, action.Key),
                                $"Password dialog has no {action.Name} action registered.");
                            AccessKeyManager.ProcessKey(scope, action.Key, false);
                        }
                        else
                        {
                            var actions = ((DockPanel)dialog.Content).Children.OfType<Grid>().Single();
                            var cancel = (Button)actions.Children[1];
                            typeof(Button).GetMethod("OnClick", PrivateInstance)!.Invoke(cancel, null);
                        }
                    }
                    catch (Exception exception) { failure = exception; }
                    finally { if (dialog.IsVisible) dialog.Close(); }
                }));
                bool? result = dialog.ShowDialog();
                if (failure is not null) throw new InvalidOperationException($"Password {action.Name} failed.", failure);
                Require(result == action.Expected, $"Password {action.Name} returned the wrong modal result.");
            }
        }
        finally { owner.Close(); }
    }

    private static async Task TestPasswordLayoutAsync()
    {
        var application = Application.Current;
        object accentStyle = application.Resources["AccentButtonStyle"];
        application.Resources.Remove("AccentButtonStyle");
#pragma warning disable WPF0001
        var previousTheme = application.ThemeMode;
        try
        {
            foreach (var theme in new[] { ThemeMode.Light, ThemeMode.Dark })
            {
                application.ThemeMode = theme;
#pragma warning restore WPF0001
                foreach (var state in new[]
                {
                    (Name: "normal", FileName: "design-review.pdf", Retry: false),
                    (Name: "retry", FileName: "design-review.pdf", Retry: true),
                    (Name: "long-name", FileName: new string('W', 60) + "_review.pdf", Retry: false),
                })
                {
                    var dialog = (PasswordDialog)Activator.CreateInstance(typeof(PasswordDialog), PrivateInstance,
                        null, [state.FileName, state.Retry], null)!;
                    dialog.ShowActivated = false;
                    try
                    {
                        dialog.Show();
                        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                        dialog.UpdateLayout();
                        var surface = (DockPanel)dialog.Content;
                        var chrome = System.Windows.Shell.WindowChrome.GetWindowChrome(dialog);
                        Require(chrome is null && dialog.WindowStyle == WindowStyle.SingleBorderWindow &&
                            Math.Abs(dialog.ActualWidth - 480) <= 1 &&
                            dialog.ActualHeight > surface.ActualHeight &&
                            dialog.ResizeMode == ResizeMode.NoResize &&
                            dialog.WindowStartupLocation == WindowStartupLocation.CenterOwner,
                            "Password dialog must be a 480-DIP, owner-centered window with a system title bar.");
                        var contentArea = surface.Children.OfType<Border>().Single();
                        var content = (StackPanel)contentArea.Child;
                        var heading = (TextBlock)content.Children[0];
                        var message = (TextBlock)dialog.FindName("MessageText");
                        var password = (PasswordBox)dialog.FindName("PasswordInput");
                        var error = (TextBlock)dialog.FindName("ErrorText");
                        var actions = surface.Children.OfType<Grid>().Single();
                        var open = (Button)actions.Children[0];
                        var cancel = (Button)actions.Children[1];
                        double Top(FrameworkElement element) => element.TranslatePoint(new Point(), surface).Y;
                        double headingGap = Top(message) - Top(heading) - heading.ActualHeight;
                        double inputGap = Top(password) - Top(message) - message.ActualHeight;
                        FrameworkElement lastField = state.Retry ? error : password;
                        double actionGap = Top(actions) - Top(lastField) - lastField.ActualHeight;
                        double buttonGap = cancel.TranslatePoint(new Point(), actions).X - open.ActualWidth;
                        Require(contentArea.Padding == new Thickness(24) && actions.Margin == new Thickness(24) &&
                            Math.Abs(headingGap - 16) <= 1 && inputGap >= 15 && Math.Abs(actionGap - 49) <= 1,
                            "Password dialog spacing lost its content and command-area grouping.");
                        Require(contentArea.BorderThickness == new Thickness(0, 0, 0, 1) &&
                            Equals(contentArea.BorderBrush, dialog.FindResource("ContentDialogSeparatorBorderBrush")) &&
                            Equals(contentArea.Background, dialog.FindResource("ContentDialogTopOverlay")) &&
                            Equals(surface.Background, dialog.FindResource("ContentDialogBackground")),
                            "Password dialog is not using the Fluent dialog layers.");
                        Require(Math.Abs(open.ActualWidth - cancel.ActualWidth) <= 1 && Math.Abs(buttonGap - 8) <= 1 &&
                            Math.Abs(open.ActualWidth + cancel.ActualWidth + buttonGap - actions.ActualWidth) <= 1 &&
                            open.ActualHeight == cancel.ActualHeight && open.ActualHeight >= 32,
                            "Password dialog buttons must fill equal-width columns with an 8-DIP gap.");
                        Require(Equals(open.Content, "Open") && Equals(cancel.Content, "Cancel") &&
                            open.IsDefault && cancel.IsCancel &&
                            Equals(open.Style, dialog.FindResource("AccentButtonStyle")) &&
                            ReferenceEquals(FocusManager.GetFocusedElement(dialog), password),
                            "Password dialog changed action order, default actions or initial input focus.");
                        Require(dialog.SizeToContent == SizeToContent.Height &&
                            error.Visibility == (state.Retry ? Visibility.Visible : Visibility.Collapsed) &&
                            message.Text.Contains(state.FileName) && password.Password.Length == 0,
                            "Password dialog layout changed its content or retry behavior.");
                        Require(Top(actions) + actions.ActualHeight + actions.Margin.Bottom <= surface.ActualHeight + 1,
                            "Password dialog actions extend outside the content area.");
                        var size = surface.RenderSize;
                        var visual = new DrawingVisual();
                        using (var context = visual.RenderOpen())
                        {
                            context.DrawRectangle((Brush)dialog.FindResource("SolidBackgroundFillColorBaseBrush"), null, new Rect(size));
                            context.DrawRectangle(new VisualBrush(surface)
                            {
                                ViewboxUnits = BrushMappingMode.Absolute,
                                Viewbox = new Rect(size),
                            }, null, new Rect(size));
                        }
                        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(size.Width), (int)Math.Ceiling(size.Height), 96, 96, PixelFormats.Pbgra32);
                        bitmap.Render(visual);
                        string capture = Path.Combine(Path.GetTempPath(), $"PdfAir-password-{theme}-{state.Name}-{Guid.NewGuid():N}.png");
                        var encoder = new PngBitmapEncoder();
                        encoder.Frames.Add(BitmapFrame.Create(bitmap));
                        using (var output = File.Create(capture)) encoder.Save(output);
                        PasswordLayoutChecks.Add(new
                        {
                            theme = theme.ToString(), state = state.Name, headingGap, inputGap, actionGap,
                            windowWidth = dialog.ActualWidth, windowStyle = dialog.WindowStyle.ToString(),
                            buttonWidth = open.ActualWidth, buttonGap, capture,
                        });
                    }
                    finally { dialog.Close(); }
                }
            }
            await TestPasswordActionsAsync();
        }
        finally
        {
            application.Resources["AccentButtonStyle"] = accentStyle;
#pragma warning disable WPF0001
            application.ThemeMode = previousTheme;
#pragma warning restore WPF0001
        }
    }

    private static async Task TestOutlineFocusAsync(string path)
    {
        var document = await PdfDocument.OpenAsync(path, null);
        var pane = new DocumentPane(document);
        var decorator = new AdornerDecorator { Child = pane };
        var surface = new Border { Child = decorator };
        surface.SetResourceReference(Border.BackgroundProperty, "SolidBackgroundFillColorBaseBrush");
        var window = new Window { Content = surface, Width = 900, Height = 600, ShowActivated = false, ShowInTaskbar = false };
        var navigation = typeof(KeyboardNavigation).GetProperty("Current", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var cues = typeof(KeyboardNavigation).GetProperty("AlwaysShowFocusVisual", BindingFlags.Static | BindingFlags.NonPublic)!;
        var oldCues = cues.GetValue(null);
#pragma warning disable WPF0001
        var previousTheme = Application.Current.ThemeMode;
#pragma warning restore WPF0001
        try
        {
            window.Show();
            await PdfiumWorker.Run(() => { }, WorkPriority.Low);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var chapter = new OutlineNode
            {
                Title = "A chapter with a long title that wraps across several lines",
                IsExpanded = true,
                IsCurrent = true,
                Children = [new OutlineNode { Title = "Section one" }, new OutlineNode { Title = "Section two" }, new OutlineNode { Title = "Section three" }],
            };
            var tree = (TreeView)pane.FindName("OutlineTree");
            typeof(DocumentPane).GetField("_outline", PrivateInstance)!.SetValue(pane, new List<OutlineNode> { chapter });
            typeof(DocumentPane).GetField("_showOutline", PrivateInstance)!.SetValue(pane, true);
            tree.ItemsSource = new[] { chapter };
            Invoke(pane, "UpdateSidebarTab");
            cues.SetValue(null, true);
#pragma warning disable WPF0001
            foreach (var theme in new[] { ThemeMode.Light, ThemeMode.Dark })
            {
                Application.Current.ThemeMode = theme;
#pragma warning restore WPF0001
                tree.Width = double.NaN;
                window.UpdateLayout();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var parent = (TreeViewItem)tree.ItemContainerGenerator.ContainerFromIndex(0);
                Require(parent.Margin == new Thickness(0), "The outline inherited extra Fluent item spacing.");
                Invoke(navigation, "ShowFocusVisual", parent);
                window.UpdateLayout();
                CheckFocus(parent);
                tree.Width = 160;
                window.UpdateLayout();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var rectangle = CheckFocus(parent);
                var header = (FrameworkElement)parent.Template.FindName("PART_Header", parent);
                Require(parent.ActualHeight > header.ActualHeight + 40, "The expanded focus fixture has no visible children.");
                Require(((FrameworkElement)parent.Template.FindName("CurrentMark", parent)).Visibility == Visibility.Visible,
                    "The current chapter indicator was lost.");
                var bitmap = new RenderTargetBitmap((int)Math.Ceiling(decorator.ActualWidth), (int)Math.Ceiling(decorator.ActualHeight), 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(surface);
                string capture = Path.Combine(Path.GetTempPath(), $"PdfAir-outline-focus-{theme}-{Guid.NewGuid():N}.png");
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(new CroppedBitmap(bitmap, new Int32Rect(0, 0, 230, Math.Min(420, bitmap.PixelHeight)))));
                using (var output = File.Create(capture)) encoder.Save(output);
                OutlineFocusChecks.Add(new { theme = theme.ToString(), headerHeight = header.ActualHeight,
                    focusHeight = rectangle.ActualHeight, expandedHeight = parent.ActualHeight, capture });
                var child = (TreeViewItem)parent.ItemContainerGenerator.ContainerFromIndex(0);
                Invoke(navigation, "ShowFocusVisual", child);
                window.UpdateLayout();
                CheckFocus(child);
                Require(AdornerLayer.GetAdornerLayer(parent)!.GetAdorners(parent) == null,
                    "The parent retained a focus frame when its child gained focus.");
                Invoke(navigation, "HideFocusVisual");
            }

            System.Windows.Shapes.Rectangle CheckFocus(TreeViewItem item)
            {
                var header = (FrameworkElement)item.Template.FindName("PART_Header", item);
                var adorner = AdornerLayer.GetAdornerLayer(item)!.GetAdorners(item)!
                    .Single(candidate => candidate.GetType().Name == "FocusVisualAdorner");
                var control = VisualElements(adorner).OfType<Control>().Single();
                var nativeTemplate = item.FocusVisualStyle.BasedOn.Setters.OfType<Setter>()
                    .Single(setter => setter.Property == Control.TemplateProperty).Value;
                Require(ReferenceEquals(control.Template, nativeTemplate), "The outline stopped using the native Fluent focus template.");
                var rectangle = VisualElements(adorner).OfType<System.Windows.Shapes.Rectangle>().Single();
                Require(Math.Abs(rectangle.ActualHeight - header.ActualHeight) <= 1 &&
                    Math.Abs(rectangle.TranslatePoint(new Point(), item).Y - header.TranslatePoint(new Point(), item).Y) <= 1,
                    "The focus frame is not confined to the bookmark header.");
                Require(rectangle.StrokeThickness == 2 && rectangle.RadiusX == 4 &&
                    ((SolidColorBrush)rectangle.Stroke).Color == ((SolidColorBrush)pane.FindResource("KeyboardFocusBorderColorBrush")).Color,
                    "The outline focus frame does not follow Fluent theme styling.");
                return rectangle;
            }
        }
        finally
        {
            Invoke(navigation, "HideFocusVisual");
            cues.SetValue(null, oldCues);
            pane.Close();
            window.Close();
            document.Close();
#pragma warning disable WPF0001
            Application.Current.ThemeMode = previousTheme;
#pragma warning restore WPF0001
        }
    }

    private static async Task BenchmarkSearchInputAsync(string directory)
    {
        string path = Path.Combine(directory, "search-input.pdf");
        var content = new StringBuilder("BT /F1 1 Tf\n");
        for (int row = 0; row < 120; row++)
            content.Append($"1 0 0 1 10 {290 - row * 2} Tm ({string.Concat(Enumerable.Repeat("a ", 50))}) Tj\n");
        content.Append("/F1 18 Tf 1 0 0 1 100 20 Tm (Needle) Tj ET\n");
        WritePdf(path, 0, pageContent: content.ToString());
        var document = await PdfDocument.OpenAsync(path, null);
        DocumentPane? pane = null;
        var window = new Window { Width = 1000, Height = 700, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            await document.GetTextLayoutAsync(0);
            var clock = Stopwatch.StartNew();
            var complete = await document.SearchPageAsync(0, "Needle", false, false, CancellationToken.None);
            double fullWordMs = clock.Elapsed.TotalMilliseconds;
            clock.Restart();
            var common = await document.SearchPageAsync(0, "a", false, false, CancellationToken.None);
            double commonMs = clock.Elapsed.TotalMilliseconds;
            Require(complete.Count == 1 && common.Count >= 5000, "The search input fixture did not produce the expected matches.");
            SearchBenchmarks.Add(new { nativeFullWordMs = fullWordMs, nativeCommonPrefixMs = commonMs, commonMatches = common.Count });

            pane = new DocumentPane(document);
            var view = (DocumentView)pane.FindName("View");
            window.Content = pane;
            window.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            foreach (bool sidebar in new[] { false, true })
            {
                var box = (TextBox)pane.FindName(sidebar ? "SidebarSearchBox" : "SearchBox");
                box.Clear();
                pane.CloseSearch();
                var word = complete[0].Rects[0];
                Invoke(view, "SelectWordAt", 0, new Point(word.Left + word.Width / 2, word.Top + word.Height / 2));
                Require(view.HasTextSelection, "The selected-word search fixture did not select its word.");
                double selectedWordMs = await MeasureSearchAsync(() => pane.ShowSearch(sidebar), 1);
                Require(box.Text == "Needle", "Opening search did not use the selected word.");
                view.ClearSelection();
                box.Clear();
                double typedMs = await MeasureSearchAsync(() => box.Text = "Needle", 1);
                double maxInputGapMs = 0;
                var inputClock = Stopwatch.StartNew();
                double lastTick = 0;
                var timer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(16) };
                timer.Tick += (_, _) =>
                {
                    double now = inputClock.Elapsed.TotalMilliseconds;
                    maxInputGapMs = Math.Max(maxInputGapMs, now - lastTick);
                    lastTick = now;
                };
                timer.Start();
                double commonUiMs;
                try
                {
                    commonUiMs = await MeasureSearchAsync(() => { box.Text = "a"; Invoke(pane, "RunSearch"); }, common.Count);
                    Require(view.SearchResults.Select(match => (match.CharIndex, match.Length))
                        .SequenceEqual(common.Select(match => (match.CharIndex, match.Length))),
                        "Batched publication changed search results or their order.");
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    maxInputGapMs = Math.Max(maxInputGapMs, inputClock.Elapsed.TotalMilliseconds - lastTick);
                }
                finally { timer.Stop(); }
                clock.Restart();
                box.Text = "Needle";
                double clearMatchesMs = clock.Elapsed.TotalMilliseconds;
                int interruptedAfterMatches = -1;
                bool replacementQueued = false;
                EventHandler replacePrefix = (_, _) =>
                {
                    if (replacementQueued || !view.IsSearching || view.SearchMatchCount == 0) return;
                    replacementQueued = true;
                    pane.Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
                    {
                        interruptedAfterMatches = view.SearchMatchCount;
                        box.Text = "Needle";
                        Invoke(pane, "RunSearch");
                    });
                };
                view.SearchChanged += replacePrefix;
                try
                {
                    await MeasureSearchAsync(() => { box.Text = "a"; Invoke(pane, "RunSearch"); }, 1);
                }
                finally { view.SearchChanged -= replacePrefix; }
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Require(interruptedAfterMatches > 0 && interruptedAfterMatches < common.Count,
                    "New input had to wait for every old prefix match to be published.");
                Require(view.SearchMatchCount == 1 && view.CurrentSearchMatch?.CharIndex == complete[0].CharIndex &&
                    !view.SearchResultsTruncated && !view.SearchFailed,
                    "Old prefix results leaked into the replacement query.");
                pane.CloseSearch();
                SearchBenchmarks.Add(new { sidebar, selectedWordMs, typedMs, commonUiMs, maxInputGapMs, clearMatchesMs, interruptedAfterMatches });
            }

            async Task<double> MeasureSearchAsync(Action start, int expectedMatches)
            {
                var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                EventHandler changed = (_, _) =>
                {
                    if (!view.IsSearching && view.SearchMatchCount == expectedMatches) finished.TrySetResult();
                    else if (view.SearchFailed) finished.TrySetException(new InvalidOperationException("Search failed."));
                };
                view.SearchChanged += changed;
                var watch = Stopwatch.StartNew();
                try
                {
                    start();
                    await finished.Task.WaitAsync(TimeSpan.FromSeconds(30));
                    return watch.Elapsed.TotalMilliseconds;
                }
                finally { view.SearchChanged -= changed; }
            }
        }
        finally { pane?.Close(); window.Close(); document.Close(); }
        await TestSearchResultOrderingAsync(directory, content.ToString());
    }

    private static async Task TestSearchResultOrderingAsync(string directory, string content)
    {
        string path = Path.Combine(directory, "search-order.pdf");
        WritePdf(path, 0, pageContent: content, pageCount: 2);
        var document = await PdfDocument.OpenAsync(path, null);
        var view = new DocumentView();
        try
        {
            view.Load(document, 1, ZoomMode.FitPage, 1, false, false, true);
            var size = new Size(800, 600);
            view.Measure(size);
            view.Arrange(new Rect(size));
            Require(view.CurrentPage == 1, "The cross-page search did not start on the last page.");
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler changed = (_, _) =>
            {
                if (!view.IsSearching && view.SearchMatchCount > 0) finished.TrySetResult();
            };
            view.SearchChanged += changed;
            try
            {
                view.Search("a", false, false);
                await finished.Task.WaitAsync(TimeSpan.FromSeconds(30));
            }
            finally { view.SearchChanged -= changed; }
            Require(view.SearchMatchCount == 10000 && view.SearchResultsTruncated && !view.SearchFailed,
                "Batched cross-page search changed the result limit.");
            Require(view.SearchResults.Select(match => (match.Page, match.CharIndex))
                .SequenceEqual(view.SearchResults.OrderBy(match => match.Page).ThenBy(match => match.CharIndex)
                    .Select(match => (match.Page, match.CharIndex))), "Cross-page results are not in document order.");
            Require(view.CurrentSearchMatch?.Page == 1 && view.SearchCurrentIndex == 4000,
                "Inserting earlier-page batches changed the selected match.");
            var selected = view.CurrentSearchMatch;
            view.FindNext();
            view.FindPrevious();
            Require(ReferenceEquals(view.CurrentSearchMatch, selected), "Next/previous navigation lost the selected match.");
        }
        finally { view.Unload(); document.Close(); }
    }

    private static async Task TestTabSwitchingAsync(string path)
    {
        var settings = AppSettings.Current;
        var recent = settings.RecentFiles;
        settings.RecentFiles = [];
        var window = new MainWindow { ShowActivated = false };
        window.Closing -= (CancelEventHandler)Delegate.CreateDelegate(typeof(CancelEventHandler), window,
            typeof(MainWindow).GetMethod("OnClosing", PrivateInstance | BindingFlags.DeclaredOnly)!);
        var panes = (ObservableCollection<DocumentPane>)typeof(MainWindow).GetField("_panes", PrivateInstance)!.GetValue(window)!;
        var host = (Panel)window.FindName("PaneHost");
        var toolbar = (UIElement)window.FindName("Toolbar");
        var menuButton = (UIElement)window.FindName("MenuButton");
        var owned = new List<DocumentPane>();
        try
        {
            window.Show();
            for (int index = 0; index < 3; index++)
            {
                var document = await PdfDocument.OpenAsync(path, null);
                var pane = (DocumentPane)typeof(MainWindow).GetMethod("CreatePane", PrivateInstance)!.Invoke(window, [document])!;
                owned.Add(pane);
                host.Children.Add(pane);
                panes.Add(pane);
                Invoke(window, "Activate", pane);
                await Dispatcher.Yield(DispatcherPriority.Loaded);
                pane.UpdateLayout();
                var view = (DocumentView)pane.FindName("View");
                Require(await Prepare(view).WaitAsync(TimeSpan.FromSeconds(30)), "The tab fixture failed to render.");
            }
            Invoke(window, "Activate", panes[0]);
            await Switching().WaitAsync(TimeSpan.FromSeconds(30));
            Require(Active() == panes[0], "The first tab was not restored.");
            var original = panes[0];
            var target = panes[2];
            await WithPausedPdfiumAsync(async () =>
            {
                Invoke(window, "Activate", target);
                var pending = Switching();
                Invoke(window, "DetachPane", original);
                Require(Active() == target && ((ListBox)window.FindName("TabList")).SelectedItem == target &&
                    target.Opacity == 1 && toolbar.IsHitTestVisible,
                    "Removing the displayed tab discarded the non-adjacent pending target.");
                await pending;
                Require(Active() == target, "The canceled preparation replaced the preserved target.");
            });
            Invoke(window, "AttachPane", original, 0);
            await Switching().WaitAsync(TimeSpan.FromSeconds(30));
            Require(Active() == original, "The detached fixture could not be restored.");
            await WithPausedPdfiumAsync(async () =>
            {
                var elapsed = Stopwatch.StartNew();
                Invoke(window, "Activate", target);
                await Switching().WaitAsync(TimeSpan.FromSeconds(5));
                Require(Active() == target && elapsed.Elapsed >= TimeSpan.FromSeconds(1.5) &&
                    elapsed.Elapsed < TimeSpan.FromSeconds(4), "Tab preparation did not fall back near the two-second deadline.");
                Require(toolbar.IsHitTestVisible && menuButton.IsHitTestVisible && host.IsHitTestVisible,
                    "The tab deadline left document input blocked.");
            }, releaseBeforeAwait: false);
            Invoke(window, "Activate", original);
            await Switching().WaitAsync(TimeSpan.FromSeconds(30));
            await WithPausedPdfiumAsync(async () =>
            {
                Invoke(window, "CycleTab", 1);
                var superseded = Switching();
                Require(Active() == panes[0] && panes[0].Visibility == Visibility.Visible &&
                    panes[1].Visibility == Visibility.Visible && panes[1].Opacity == 0 &&
                    toolbar.IsEnabled && menuButton.IsEnabled &&
                    !toolbar.IsHitTestVisible && !menuButton.IsHitTestVisible && !host.IsHitTestVisible,
                    "The target tab appeared before its viewport was ready.");
                Invoke(window, "CycleTab", 1);
                var latest = Switching();
                Require(panes[1].Visibility == Visibility.Collapsed && panes[1].Opacity == 1,
                    "The superseded tab was not released.");
                await Task.WhenAll(superseded, latest).WaitAsync(TimeSpan.FromSeconds(30));
                Require(Active() == panes[2] && panes[2].Opacity == 1 && panes[0].Visibility == Visibility.Collapsed &&
                    toolbar.IsEnabled && menuButton.IsEnabled && toolbar.IsHitTestVisible && menuButton.IsHitTestVisible &&
                    host.IsHitTestVisible, "The latest tab did not commit atomically.");
            });
            await WithPausedPdfiumAsync(async () =>
            {
                Invoke(window, "Activate", panes[1]);
                var canceled = Switching();
                Invoke(window, "Activate", panes[2]);
                await canceled;
                Require(Active() == panes[2] && panes[1].Visibility == Visibility.Collapsed,
                    "Returning to the active tab did not cancel preparation.");
            });
            Task resized = Task.CompletedTask;
            await WithPausedPdfiumAsync(async () =>
            {
                Invoke(window, "Activate", panes[0]);
                resized = Switching();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                window.WindowState = WindowState.Maximized;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var view = (DocumentView)panes[0].FindName("View");
                var dpi = VisualTreeHelper.GetDpi(view);
                Invoke(view, "OnDpiChanged", dpi, dpi);
                Require(!resized.IsCompleted && Active() == panes[2], "Resize or DPI notification prematurely committed the target.");
            }, releaseBeforeAwait: false);
            await resized.WaitAsync(TimeSpan.FromSeconds(30));
            var expandedView = (DocumentView)panes[0].FindName("View");
            Require(Active() == panes[0] && (bool)typeof(DocumentView).GetProperty("IsReadyForPresentation", PrivateInstance)!.GetValue(expandedView)!,
                "The resized tab committed before its final viewport was sharp.");
            await WithPausedPdfiumAsync(async () =>
            {
                Invoke(window, "Activate", panes[1]);
                var timedOut = Switching();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var view = (DocumentView)panes[1].FindName("View");
                typeof(DocumentView).GetField("_navigationStarted", PrivateInstance)!.SetValue(view, Environment.TickCount64 - 11000);
                await timedOut.WaitAsync(TimeSpan.FromSeconds(3));
                Require(Active() == panes[1] && ((ListBox)window.FindName("TabList")).SelectedItem == panes[1] &&
                    panes[1].Opacity == 1 && panes[1].Visibility == Visibility.Visible &&
                    toolbar.IsEnabled && menuButton.IsEnabled && toolbar.IsHitTestVisible && menuButton.IsHitTestVisible &&
                    host.IsHitTestVisible && !view.IsNavigationLoading &&
                    ((UIElement)window.FindName("TabSwitchProgress")).Visibility == Visibility.Collapsed,
                    "A timed-out presentation prevented access to the requested tab.");
                var pendingTiles = (System.Collections.IDictionary)typeof(DocumentView).GetField("_pendingTiles", PrivateInstance)!.GetValue(view)!;
                var pendingBase = (System.Collections.IDictionary)typeof(DocumentView).GetField("_pendingBase", PrivateInstance)!.GetValue(view)!;
                Require(pendingTiles.Count + pendingBase.Count > 0, "Timeout fallback discarded ongoing page rendering.");
            }, releaseBeforeAwait: false);
            await WithPausedPdfiumAsync(async () =>
            {
                Invoke(window, "Activate", panes[2]);
                var deadline = Switching();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var request = (CancellationTokenSource)typeof(MainWindow).GetField("_tabSwitchCancellation", PrivateInstance)!.GetValue(window)!;
                request.Cancel();
                await deadline.WaitAsync(TimeSpan.FromSeconds(3));
                Require(Active() == panes[2] && panes[2].Visibility == Visibility.Visible && panes[2].Opacity == 1 &&
                    toolbar.IsHitTestVisible && menuButton.IsHitTestVisible && host.IsHitTestVisible,
                    "The overall deadline prevented committing the latest tab request.");
            }, releaseBeforeAwait: false);
            Invoke(window, "Activate", panes[0]);
            await Switching().WaitAsync(TimeSpan.FromSeconds(30));
            Task failed = Task.CompletedTask;
            await WithPausedPdfiumAsync(async () =>
            {
                Invoke(window, "Activate", panes[1]);
                failed = Switching();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                panes[1].Document.Close();
            }, releaseBeforeAwait: false);
            await failed.WaitAsync(TimeSpan.FromSeconds(30));
            Require(Active() == panes[1] && panes[1].Visibility == Visibility.Visible && panes[1].Opacity == 1 &&
                toolbar.IsEnabled && toolbar.IsHitTestVisible && menuButton.IsEnabled && menuButton.IsHitTestVisible,
                "A failed render prevented access to the requested tab.");
            Invoke(window, "Activate", panes[0]);
            await Switching().WaitAsync(TimeSpan.FromSeconds(30));
            await WithPausedPdfiumAsync(async () =>
            {
                var removed = panes[1];
                Invoke(window, "Activate", removed);
                var canceled = Switching();
                Invoke(window, "DetachPane", removed);
                removed.Close();
                await canceled;
                await Switching().WaitAsync(TimeSpan.FromSeconds(30));
                Require(Active() != removed && removed.Opacity == 1, "A removed tab committed after cancellation.");
            });
            var reloading = panes[0];
            var preserved = panes[^1];
            Invoke(window, "Activate", reloading);
            await Switching().WaitAsync(TimeSpan.FromSeconds(30));
            using var renderGate = new ManualResetEventSlim(false);
            Task? blockedRender = null;
            var replaced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            System.Collections.Specialized.NotifyCollectionChangedEventHandler replacement = (_, args) =>
            {
                if (args.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Replace &&
                    args.OldItems?.Contains(reloading) == true) replaced.TrySetResult();
            };
            panes.CollectionChanged += replacement;
            try
            {
                await WithPausedPdfiumAsync(async () =>
                {
                    Invoke(window, "ReloadPane", reloading);
                    blockedRender = PdfiumWorker.Run(() => renderGate.Wait(), WorkPriority.High);
                    Invoke(window, "Activate", preserved);
                    await replaced.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Require(Active() == preserved && ((ListBox)window.FindName("TabList")).SelectedItem == preserved,
                        "Reloading the displayed document replaced the latest pending target.");
                });
            }
            finally
            {
                renderGate.Set();
                if (blockedRender != null) await blockedRender;
                panes.CollectionChanged -= replacement;
                foreach (var pane in panes)
                    if (!owned.Contains(pane)) owned.Add(pane);
            }
            await Switching().WaitAsync(TimeSpan.FromSeconds(30));
            Require(Active() == preserved && !panes.Contains(reloading), "A stale reload stole the active tab.");
            foreach (var pane in panes)
            {
                var view = (DocumentView)pane.FindName("View");
                Require(!view.CanGoBack, "Tab switching added navigation history.");
                if (pane != Active())
                {
                    var images = (System.Collections.IDictionary)typeof(DocumentView).GetField("_images", PrivateInstance)!.GetValue(view)!;
                    var tiles = (System.Collections.IDictionary)typeof(DocumentView).GetField("_tiles", PrivateInstance)!.GetValue(view)!;
                    Require(images.Count == 0 && tiles.Count == 0, "An inactive tab retained its page cache.");
                }
            }
        }
        finally
        {
            Invoke(window, "SetActive", new object[] { null! });
            foreach (var pane in owned) pane.Close();
            window.Close();
            settings.RecentFiles = recent;
        }

        DocumentPane? Active() => (DocumentPane?)typeof(MainWindow).GetField("_active", PrivateInstance)!.GetValue(window);
        Task Switching() => (Task)typeof(MainWindow).GetField("_tabSwitchTask", PrivateInstance)!.GetValue(window)!;
        static Task<bool> Prepare(DocumentView view) =>
            (Task<bool>)typeof(DocumentView).GetMethod("PrepareForPresentationAsync", PrivateInstance)!.Invoke(view, [CancellationToken.None])!;
    }

    private static async Task TestViewportPresentationAsync(string path)
    {
        var document = await PdfDocument.OpenAsync(path, null);
        var view = new DocumentView();
        var window = new Window { Content = view, Width = 800, Height = 600, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            Load(view, document);
            window.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var position = view.ReadingPosition;
            double zoom = view.Zoom;
            Require(await Prepare(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)), "The viewport never became ready for presentation.");
            Require(view.ReadingPosition == position && view.Zoom == zoom && !view.CanGoBack,
                "Preparing a viewport changed its reading position, zoom or history.");
            await WithPausedPdfiumAsync(async () =>
            {
                view.Visibility = Visibility.Collapsed;
                view.Visibility = Visibility.Visible;
                window.UpdateLayout();
                using var cancellation = new CancellationTokenSource();
                var preparing = Prepare(cancellation.Token);
                Require(!preparing.IsCompleted, "A cold viewport was presented before PDFium rendered it.");
                cancellation.Cancel();
                Require(!await preparing && !view.IsNavigationLoading, "Canceled presentation remained active.");
            });
            Require(await view.NavigateAsync(new PdfDestination(0, null, null), presentWhenReady: true)
                .WaitAsync(TimeSpan.FromSeconds(30)) && view.CanGoBack && !view.IsNavigationLoading,
                "Outline navigation stopped presenting or recording history after canceled tab preparation.");
        }
        finally { view.Unload(); window.Close(); document.Close(); }

        Task<bool> Prepare(CancellationToken token) =>
            (Task<bool>)typeof(DocumentView).GetMethod("PrepareForPresentationAsync", PrivateInstance)!.Invoke(view, [token])!;
    }

    private static async Task TestCachedViewportResizeAsync(string directory)
    {
        string path = Path.Combine(directory, "resize.pdf");
        WritePdf(path, 0, pageContent: "0.15 0.65 0.35 rg 0 0 300 300 re f\n");
        var document = await PdfDocument.OpenAsync(path, null);
        var expanded = new Size(2000, 1100);
        var restored = new Size(600, 400);
        var view = new DocumentView
        {
            Width = expanded.Width, Height = expanded.Height,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
        };
        var window = new Window { Content = view, Width = 640, Height = 480, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            view.Load(document, 0, ZoomMode.FitWidth, 1, false, false, true);
            window.Show();
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler rendering = (_, _) =>
            {
                object[] arguments = [false];
                bool sharp = (bool)typeof(DocumentView).GetMethod("IsViewportSharp", PrivateInstance)!.Invoke(view, arguments)!;
                if (sharp) completion.TrySetResult();
                else if ((bool)arguments[0]) completion.TrySetException(new InvalidOperationException("Viewport fixture failed to render."));
            };
            CompositionTarget.Rendering += rendering;
            try { await completion.Task.WaitAsync(TimeSpan.FromSeconds(30)); }
            finally { CompositionTarget.Rendering -= rendering; }
            CheckDrawing("initial expanded viewport");
            for (int cycle = 0; cycle < 3; cycle++)
            {
                view.Width = restored.Width;
                view.Height = restored.Height;
                view.Measure(restored);
                view.Arrange(new Rect(restored));
                view.Width = expanded.Width;
                view.Height = expanded.Height;
                view.Measure(expanded);
                Require(view.RenderSize == restored && view.ViewportWidth == expanded.Width,
                    "The fixture did not retain the old RenderSize during the viewport transition.");
                object[] arguments = [false];
                Require((bool)typeof(DocumentView).GetMethod("IsViewportSharp", PrivateInstance)!.Invoke(view, arguments)!,
                    "The repeated expansion did not reuse its cached tiles.");
                CheckDrawing($"cached expansion {cycle + 1} before arrange");
                view.Arrange(new Rect(expanded));
            }

            void CheckDrawing(string stage)
            {
                var visual = new DrawingVisual();
                using (var context = visual.RenderOpen()) Invoke(view, "RenderPages", context);
                var bitmap = new RenderTargetBitmap((int)expanded.Width, (int)expanded.Height, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(visual);
                var pixels = Pixels(bitmap);
                var page = (Rect)typeof(DocumentView).GetMethod("DrawRect", PrivateInstance)!
                    .Invoke(view, [0, VisualTreeHelper.GetDpi(view)])!;
                page.Intersect(new Rect(expanded));
                Require(!page.IsEmpty, "The viewport fixture has no visible page.");
                foreach (double horizontal in new[] { 0.15, 0.5, 0.85 })
                    foreach (double vertical in new[] { 0.15, 0.5, 0.85 })
                    {
                        int column = (int)(page.Left + page.Width * horizontal);
                        int row = (int)(page.Top + page.Height * vertical);
                        int offset = (row * bitmap.PixelWidth + column) * 4;
                        Require(pixels[offset] is >= 40 and <= 130 && pixels[offset + 1] >= 130 &&
                            pixels[offset + 2] <= 90 && pixels[offset + 3] == 255,
                            $"Missing cached page pixels at {horizontal},{vertical} during {stage}.");
                    }
            }
        }
        finally { view.Unload(); window.Close(); document.Close(); }
    }

    private static async Task TestRecentFileSizesAsync(string directory)
    {
        string sized = Path.Combine(directory, "sized.pdf");
        string empty = Path.Combine(directory, "empty.pdf");
        string missing = Path.Combine(directory, "missing.pdf");
        using (var file = File.Create(sized)) file.SetLength(1536);
        using (File.Create(empty)) { }
        var settings = AppSettings.Current;
        var previous = settings.RecentFiles;
        var gate = (SemaphoreSlim)typeof(MainWindow).GetField("RecentSizeReads", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        int held = 0;
        MainWindow? window = null;
        try
        {
            for (; held < 3; held++) await gate.WaitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            settings.RecentFiles = [new RecentFileEntry { Path = sized, LastOpened = DateTime.Now }];
            window = new MainWindow { ShowActivated = false };
            window.Closing -= (CancelEventHandler)Delegate.CreateDelegate(typeof(CancelEventHandler), window,
                typeof(MainWindow).GetMethod("OnClosing", PrivateInstance | BindingFlags.DeclaredOnly)!);
            window.Show();
            var recent = (ItemsControl)window.FindName("RecentList");
            var stale = ((System.Collections.IEnumerable)recent.ItemsSource).Cast<object>().ToArray();
            Task oldRequest = Sizes();
            Require(!oldRequest.IsCompleted && Text(stale[0], "SizeLabel") == "...", "File metadata blocked creation of the welcome list.");
            settings.RecentFiles = new[] { sized, empty, missing }.Select(path => new RecentFileEntry { Path = path, LastOpened = DateTime.Now }).ToList();
            Invoke(window, "UpdateRecent");
            Task current = Sizes();
            gate.Release(held);
            held = 0;
            await Task.WhenAll(oldRequest, current).WaitAsync(TimeSpan.FromSeconds(5));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var items = ((System.Collections.IEnumerable)recent.ItemsSource).Cast<object>().ToArray();
            Require(Text(stale[0], "SizeLabel") == "...", "An obsolete metadata request updated its previous row.");
            Require(Text(items[0], "SizeLabel") == $"{1.5:0.#} KB" && Text(items[0], "SizeFull").Contains($"{1536:N0} bytes") &&
                Text(items[1], "SizeLabel") == "0 bytes" && Text(items[2], "SizeLabel") == "--",
                "Recent file sizes did not distinguish normal, empty and missing files.");
            var labels = VisualElements(recent).OfType<TextBlock>().Where(text => text.Name == "RecentSizeText").Select(text => text.Text).ToArray();
            Require(labels.SequenceEqual(items.Select(item => Text(item, "SizeLabel"))), "File size changes did not reach the visible rows.");

            for (; held < 3; held++) await gate.WaitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Invoke(window, "UpdateRecent");
            Task canceled = Sizes();
            settings.RecentFiles = [];
            Invoke(window, "UpdateRecent");
            await canceled.WaitAsync(TimeSpan.FromSeconds(5));
            Require(recent.Items.Count == 0 && ((UIElement)window.FindName("RecentSection")).Visibility == Visibility.Collapsed,
                "Clearing the recent list retained rows or headers from a pending request.");
        }
        finally
        {
            window?.Close();
            if (held > 0) gate.Release(held);
            settings.RecentFiles = previous;
        }

        Task Sizes() => (Task)typeof(MainWindow).GetField("_recentSizeTask", PrivateInstance)!.GetValue(window)!;
        static string Text(object item, string property) => (string)item.GetType().GetProperty(property)!.GetValue(item)!;
    }

    private static async Task TestWelcomeHitTargetsAsync(string path)
    {
        var settings = AppSettings.Current;
        var previousRecent = settings.RecentFiles;
        settings.RecentFiles = [new RecentFileEntry { Path = path, LastOpened = DateTime.Now }];
        var window = new MainWindow { ShowActivated = false };
        window.Closing -= (CancelEventHandler)Delegate.CreateDelegate(typeof(CancelEventHandler), window,
            typeof(MainWindow).GetMethod("OnClosing", PrivateInstance | BindingFlags.DeclaredOnly)!);
#pragma warning disable WPF0001
        var previousTheme = Application.Current.ThemeMode;
#pragma warning restore WPF0001
        try
        {
            window.Show();
            var recent = (ItemsControl)window.FindName("RecentList");
            recent.ItemsSource = new[]
            {
                new { FilePath = path, FileName = "a.pdf", Directory = @"C:\", HasPageBadge = false, PageBadge = "", OpenedLabel = "Today", OpenedFull = "Today", SizeLabel = "12 KB", SizeFull = "12 KB", IsLast = false },
                new { FilePath = path, FileName = "a longer document name.pdf", Directory = @"C:\Documents", HasPageBadge = true, PageBadge = "Page 18", OpenedLabel = "Yesterday", OpenedFull = "Yesterday", SizeLabel = "2.5 MB", SizeFull = "2.5 MB", IsLast = true },
            };
            ((TextBlock)window.FindName("RecentCountText")).Text = recent.Items.Count.ToString();
            BitmapSource? firstFrame = null;
            foreach (var (scale, pixels) in new[] { (1d, 32), (1.25, 40), (1.5, 48), (2d, 64) })
            {
                Invoke(window, "UpdateRecentPdfIcon", new DpiScale(scale, scale));
                var image = (BitmapSource)window.Resources["RecentPdfIcon"];
                Require(image.IsFrozen && image.PixelWidth == pixels && image.PixelHeight == pixels,
                    "The PDF icon frame does not match the requested DPI.");
                firstFrame ??= image;
            }
            Invoke(window, "UpdateRecentPdfIcon", new DpiScale(1, 1));
            Require(ReferenceEquals(firstFrame, window.Resources["RecentPdfIcon"]), "DPI changes decoded the same icon again.");
            Invoke(window, "UpdateRecentPdfIcon", VisualTreeHelper.GetDpi(window));
#pragma warning disable WPF0001
            foreach (var theme in new[] { ThemeMode.Light, ThemeMode.Dark })
            {
                Application.Current.ThemeMode = theme;
#pragma warning restore WPF0001
                foreach (double width in new[] { 1200d, window.MinWidth })
                {
                    window.Width = width;
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    var drop = (Button)window.FindName("DropCue");
                    var zone = (Grid)window.FindName("CompactDropZone");
                    var emptyDrop = (Button)window.FindName("EmptyDropCue");
                    emptyDrop.ApplyTemplate();
                    var emptyBackground = (Border)emptyDrop.Template.FindName("DropBg", emptyDrop);
                    var emptyStroke = (System.Windows.Shapes.Rectangle)window.FindName("EmptyDropStroke");
                    Require(emptyBackground.CornerRadius == new CornerRadius(8) && emptyStroke.RadiusX == 8 && emptyStroke.RadiusY == 8,
                        "The empty welcome drop area's outline and background have different corner radii.");
                    Require(Math.Abs(drop.ActualWidth - zone.ActualWidth) <= 2, "The welcome drop button does not fill its banner.");
                    var point = zone.TranslatePoint(new Point(zone.ActualWidth - 10, zone.ActualHeight / 2), window);
                    Require(HasAncestor(window.InputHitTest(point) as DependencyObject, drop), "The right side of the drop banner is not clickable.");
                    var buttons = VisualElements(recent).OfType<Button>()
                        .Where(button => ReferenceEquals(button.Style, window.Resources["WelcomeFileButton"])).ToList();
                    Require(buttons.Count == 2, "The recent-file fixture was not realized.");
                    await TestRecentActionVisibilityAsync(window, buttons[0], drop);
                    double? datePosition = null;
                    foreach (var button in buttons)
                    {
                        var row = (Grid)button.Parent;
                        double available = row.ColumnDefinitions[0].ActualWidth;
                        Require(Math.Abs(button.ActualWidth - available) <= 2, "A recent-file button does not fill its column.");
                        var rowPoint = row.TranslatePoint(new Point(available - 8, row.ActualHeight / 2), window);
                        Require(HasAncestor(window.InputHitTest(rowPoint) as DependencyObject, button), "The right side of a recent-file row is not clickable.");
                        Require(button.FocusVisualStyle != null && drop.FocusVisualStyle != null, "Native focus styling was lost.");
                        var date = VisualElements(button).OfType<TextBlock>().Single(text => text.Name == "RecentOpenedText");
                        double position = date.TranslatePoint(new Point(), recent).X;
                        Require(datePosition == null || Math.Abs(datePosition.Value - position) <= 2, "Recent-file dates are not aligned.");
                        datePosition = position;
                        var name = VisualElements(button).OfType<TextBlock>().Single(text => text.Name == "RecentNameText");
                        var size = VisualElements(button).OfType<TextBlock>().Single(text => text.Name == "RecentSizeText");
                        var nameHeader = (TextBlock)window.FindName("RecentNameHeader");
                        var dateHeader = (TextBlock)window.FindName("RecentOpenedHeader");
                        var sizeHeader = (TextBlock)window.FindName("RecentSizeHeader");
                        Require(date.TextAlignment == TextAlignment.Left && dateHeader.TextAlignment == TextAlignment.Left &&
                            size.TextAlignment == TextAlignment.Right && sizeHeader.TextAlignment == TextAlignment.Right,
                            "The opened date and size columns use inconsistent text alignment.");
                        var page = VisualElements(button).OfType<TextBlock>().Single(text => text.Name == "RecentPageText");
                        var pageHeader = (TextBlock)window.FindName("RecentPageHeader");
                        Require(pageHeader.Text == "PAGE" && (!page.IsVisible ||
                            Math.Abs(page.TranslatePoint(new Point(), recent).X - pageHeader.TranslatePoint(new Point(), recent).X) <= 2),
                            "The PAGE header is not aligned with the reading position.");
                        Require(Math.Abs(name.TranslatePoint(new Point(), recent).X - nameHeader.TranslatePoint(new Point(), recent).X) <= 2 &&
                            Math.Abs(date.TranslatePoint(new Point(), recent).X - dateHeader.TranslatePoint(new Point(), recent).X) <= 2 &&
                            Math.Abs(size.TranslatePoint(new Point(size.ActualWidth, 0), recent).X - sizeHeader.TranslatePoint(new Point(sizeHeader.ActualWidth, 0), recent).X) <= 2,
                            "Recent column headers are not aligned with their rows.");
                        var image = VisualElements(button).OfType<Image>().Single();
                        Require(image.Source is BitmapSource { IsFrozen: true, PixelWidth: >= 32 } && image.Width == 32 && image.Height == 32 &&
                            ReferenceEquals(image.Source, window.Resources["RecentPdfIcon"]), "Recent did not use the DPI-matched PDF file icon.");
                    }
                    var section = (FrameworkElement)window.FindName("RecentSection");
                    if (width == 1200) Require(section.ActualWidth >= 900, "The recent list did not use the widened content area.");
                    var captureVisual = new DrawingVisual();
                    using (var context = captureVisual.RenderOpen())
                    {
                        context.DrawRectangle((Brush)window.FindResource("SolidBackgroundFillColorBaseBrush"), null, new Rect(section.RenderSize));
                        context.DrawRectangle(new VisualBrush(section), null, new Rect(section.RenderSize));
                    }
                    var dpi = VisualTreeHelper.GetDpi(section);
                    var bitmap = new RenderTargetBitmap((int)Math.Ceiling(section.ActualWidth * dpi.DpiScaleX),
                        (int)Math.Ceiling(section.ActualHeight * dpi.DpiScaleY), 96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
                    bitmap.Render(captureVisual);
                    string capture = Path.Combine(Path.GetTempPath(), $"PdfAir-recent-{theme}-{width}-{Guid.NewGuid():N}.png");
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using (var output = File.Create(capture)) encoder.Save(output);
                    RecentLayoutChecks.Add(new { theme = theme.ToString(), windowWidth = width, listWidth = section.ActualWidth, capture });
                }
            }
        }
        finally
        {
            window.Close();
            settings.RecentFiles = previousRecent;
#pragma warning disable WPF0001
            Application.Current.ThemeMode = previousTheme;
#pragma warning restore WPF0001
        }
    }

    private static async Task TestRecentActionVisibilityAsync(MainWindow window, Button fileButton, Button outside)
    {
        var row = (Grid)fileButton.Parent;
        var actions = row.Children.OfType<StackPanel>().Single(panel => panel.Name == "RecentActions");
        var hoverKey = (DependencyPropertyKey)typeof(UIElement)
            .GetField("IsMouseOverPropertyKey", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var source = PresentationSource.FromVisual(window)!;
        window.Activate();
        Require(fileButton.Focus(), "The recent-file button could not receive focus.");
        try
        {
            fileButton.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            {
                RoutedEvent = Mouse.PreviewMouseDownEvent,
            });
            row.SetValue(hoverKey, true);
            await CheckAsync(true, "Hover did not reveal the recent actions.");
            row.SetValue(hoverKey, false);
            outside.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            {
                RoutedEvent = Mouse.PreviewMouseUpEvent,
            });
            await CheckAsync(false, "A canceled mouse click left the recent actions visible.");
            Require(fileButton.IsKeyboardFocused, "Hiding recent actions cleared the file button's focus.");
            var actionPoint = actions.TranslatePoint(new Point(actions.ActualWidth / 2, actions.ActualHeight / 2), row);
            Require(ReferenceEquals(row.InputHitTest(actionPoint), row),
                "The hidden action area did not retain the row's hover target.");

            fileButton.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, Key.Tab)
            {
                RoutedEvent = Keyboard.PreviewKeyDownEvent,
            });
            await CheckAsync(true, "Keyboard navigation did not reveal the focused row's actions.");
            Require(fileButton.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)) &&
                actions.IsKeyboardFocusWithin, "Tab navigation could not reach the recent actions.");
            await CheckAsync(true, "Recent actions disappeared when an action received keyboard focus.");
            Require(outside.Focus(), "Focus could not leave the recent row.");
            await CheckAsync(false, "Recent actions remained visible after keyboard focus left.");

            row.SetValue(hoverKey, true);
            var action = actions.Children.OfType<Button>().First();
            action.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            {
                RoutedEvent = Mouse.PreviewMouseDownEvent,
            });
            Require(action.Focus(), "The hovered recent action could not receive focus.");
            await CheckAsync(true, "Switching to the mouse hid actions while the row was hovered.");
            row.SetValue(hoverKey, false);
            await CheckAsync(false, "Mouse focus on an action kept it visible after leaving the row.");
        }
        finally
        {
            row.SetValue(hoverKey, false);
            outside.Focus();
        }

        async Task CheckAsync(bool visible, string message)
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Require(actions.Opacity == (visible ? 1 : 0) && actions.IsHitTestVisible == visible, message);
        }
    }

    private static void TestDefaultZoomMapping()
    {
        foreach (var (setting, expected) in new[]
        {
            ("FitWidth", "FitWidth"), ("FitPage", "FitPage"), ("ActualSize", "Custom"), ("Unknown", "FitWidth"),
        })
        {
            var settings = new AppSettings { DefaultZoom = setting };
            var zoom = settings.GetDefaultZoom();
            Require(zoom.ZoomMode == expected && zoom.Zoom == 1, "Default zoom mapping was incorrect.");
            settings.AddRecent(@"C:\default-zoom-test.pdf");
            Require(settings.RecentFiles[0].ZoomMode == zoom.ZoomMode && settings.RecentFiles[0].Zoom == zoom.Zoom,
                "New recent files used a different default zoom mapping.");
        }
    }

    private static void TestImageEncoders()
    {
        const int width = 67, height = 32;
        var original = new byte[width * height * 4];
        for (int row = 0; row < height; row++)
            for (int column = 0; column < width; column++)
            {
                int offset = (row * width + column) * 4;
                original[offset] = column < 44 ? (byte)0 : (byte)60;
                original[offset + 1] = column < 44 ? (byte)0 : (byte)40;
                original[offset + 2] = column < 44 ? (byte)255 : (byte)20;
                original[offset + 3] = column < 22 ? (byte)0 : column < 44 ? (byte)128 : (byte)255;
            }
        var source = BitmapSource.Create(width, height, 144, 96, PixelFormats.Bgra32, null, original, width * 4);
        source.Freeze();
        foreach (string extension in new[] { ".png", ".jpg", ".jpeg", ".bmp" })
        {
            var encoder = ImageEncoder(source, extension);
            Require(encoder.Frames[0].PixelWidth == width && encoder.Frames[0].PixelHeight == height &&
                encoder.Frames[0].DpiX == source.DpiX && encoder.Frames[0].DpiY == source.DpiY,
                "Preparing an export changed dimensions or DPI.");
            using var stream = new MemoryStream();
            encoder.Save(stream);
            stream.Position = 0;
            var decoded = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
            var pixels = Pixels(decoded);
            if (extension == ".png")
            {
                Require(original.SequenceEqual(pixels), "PNG export changed transparency or source pixels.");
                continue;
            }
            Require(encoder.Frames[0].Format == PixelFormats.Bgr24, "Opaque export still contains alpha.");
            int tolerance = extension == ".bmp" ? 0 : 5;
            CheckPixel(11, 255, 255, 255);
            CheckPixel(33, 127, 127, 255);
            CheckPixel(55, 60, 40, 20);

            void CheckPixel(int column, byte blue, byte green, byte red)
            {
                int offset = (16 * width + column) * 4;
                Require(Math.Abs(pixels[offset] - blue) <= tolerance && Math.Abs(pixels[offset + 1] - green) <= tolerance &&
                    Math.Abs(pixels[offset + 2] - red) <= tolerance && pixels[offset + 3] == 255,
                    $"Incorrect white compositing in {extension} at column {column}.");
            }
        }
        var premultiplied = new FormatConvertedBitmap(source, PixelFormats.Pbgra32, null, 0);
        Require(Pixels(ImageEncoder(source, ".bmp").Frames[0]).SequenceEqual(Pixels(ImageEncoder(premultiplied, ".bmp").Frames[0])),
            "Premultiplied input was composited incorrectly.");
        Require(original.SequenceEqual(Pixels(source)), "Export modified its source bitmap.");
    }

    private static BitmapEncoder ImageEncoder(BitmapSource bitmap, string extension) =>
        (BitmapEncoder)typeof(DocumentPane).GetMethod("CreateImageEncoder", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [bitmap, "image" + extension])!;

    private static async Task TestCanceledMenuFailureAsync(string directory)
    {
        string path = Path.Combine(directory, "canceled-menu-failure.pdf");
        WritePdf(path, 0, pageContent: "q 120 0 0 60 50 50 cm /Im1 Do Q\n", sourceWidth: 5000, sourceHeight: 5000);
        var document = await PdfDocument.OpenAsync(path, null);
        DocumentPane? pane = null;
        try
        {
            pane = new DocumentPane(document);
            var view = (DocumentView)pane.FindName("View");
            Load(view, document);
            typeof(DocumentView).GetField("_pageRects", PrivateInstance)!.SetValue(view, new Rect[] { new(0, 0, 300, 300) });
            var cache = (Dictionary<int, PdfImageInfo[]>)typeof(DocumentView).GetField("_pageImages", PrivateInstance)!.GetValue(view)!;
            cache[0] = await document.GetImagesAsync(0);
            var errors = new List<string>();
            view.ImageOperationFailed += errors.Add;
            await WithPausedPdfiumAsync(async () =>
            {
                var menu = InvokeTask(pane, "UpdateContextMenu", new Point(100, 210));
                Require(!menu.IsCompleted, "The failure request was not pending.");
                Invoke(pane, "OnViewContextMenuClosed", pane, new RoutedEventArgs());
                await menu;
                Require(errors.Count == 0 && !view.HasImageSelection, "Closing the menu allowed a delayed image error.");
            });
            await InvokeTask(pane, "UpdateContextMenu", new Point(100, 210));
            Require(errors.Count == 1, "An active menu failure was incorrectly silenced.");
        }
        finally { pane?.Close(); document.Close(); }
    }

    private static async Task TestLazyImageValidationAsync(string path)
    {
        var document = await PdfDocument.OpenAsync(path, null);
        var view = new DocumentView();
        DocumentPane? pane = null;
        try
        {
            var candidates = await document.GetImagesAsync(0);
            Require(candidates.Length == 3 && candidates.All(image => !IsVisibilityResolved(image)),
                "Scanning eagerly resolved image visibility.");
            await document.GetTextLayoutAsync(0);
            Prepare(view);
            bool rejected = false;
            try { view.SelectImage(candidates[0]); }
            catch (ArgumentException) { rejected = true; }
            Require(rejected && !view.HasSelection && view.ImageAtPoint(new Point()) == null,
                "An unchecked bounding box was selectable.");

            PdfImageInfo? verified = null;
            await WithPausedPdfiumAsync(async () =>
            {
                var first = view.ImageAtPointAsync(new Point());
                var second = view.ImageAtPointAsync(new Point());
                Require(!first.IsCompleted && !second.IsCompleted && VisibilityRequests(view).Count == 1,
                    "Concurrent clicks did not share one visibility request.");
                Require(!view.HasImageSelection, "An image was selected before visibility verification.");
                verified = await first;
                Require(verified != null && ReferenceEquals(verified, await second), "Visibility requests were not coalesced.");
            });
            Require(ReferenceEquals(verified, await view.ImageAtPointAsync(new Point())) && VisibilityRequests(view).Count == 1,
                "A completed visibility result was not cached.");

            Prepare(view);
            await WithPausedPdfiumAsync(async () =>
            {
                typeof(DocumentView).GetField("_pendingImageClick", PrivateInstance)!.SetValue(view, new Point());
                var click = ObserveAsyncVoid(() => Invoke(view, "EndDrag", new Point()));
                Require(!click.IsCompleted && !view.HasImageSelection, "A cold click selected before validation.");
                view.ClearSelection();
                await click;
                Require(!view.HasImageSelection, "An expired click replaced a newer selection.");
            });

            pane = new DocumentPane(document);
            var menuView = (DocumentView)pane.FindName("View");
            Prepare(menuView);
            await WithPausedPdfiumAsync(async () =>
            {
                var menu = InvokeTask(pane, "UpdateContextMenu", new Point());
                Require(!menu.IsCompleted && !((MenuItem)pane.FindName("CopyMenuItem")).IsEnabled,
                    "The menu enabled image actions before validation.");
                Invoke(pane, "OnViewContextMenuClosed", pane, new RoutedEventArgs());
                await menu;
                Require(!menuView.HasImageSelection, "A closed menu committed an outdated image selection.");
            });
            await WithPausedPdfiumAsync(async () =>
            {
                var export = menuView.GetImageBitmapAsync(verified!);
                Invoke(pane, "OnViewContextMenuClosed", pane, new RoutedEventArgs());
                Require(await export != null, "Closing the menu canceled an already requested image export.");
            });
            Prepare(menuView);
            await WithPausedPdfiumAsync(async () =>
            {
                typeof(DocumentView).GetField("_pendingImageClick", PrivateInstance)!.SetValue(menuView, new Point());
                var click = ObserveAsyncVoid(() => Invoke(menuView, "EndDrag", new Point()));
                var menu = InvokeTask(pane, "UpdateContextMenu", new Point());
                await Task.WhenAll(click, menu);
                Require(menuView.HasImageSelection && ((MenuItem)pane.FindName("CopyMenuItem")).IsEnabled,
                    "An older left click invalidated the newer context menu.");
            });

            void Prepare(DocumentView target)
            {
                Load(target, document);
                typeof(DocumentView).GetField("_pageRects", PrivateInstance)!.SetValue(target,
                    new Rect[] { new(-100, -210, 300, 300) });
                var cache = (Dictionary<int, PdfImageInfo[]>)typeof(DocumentView).GetField("_pageImages", PrivateInstance)!.GetValue(target)!;
                cache[0] = candidates;
            }
        }
        finally { view.Unload(); pane?.Close(); document.Close(); }
    }

    private static async Task WithPausedPdfiumAsync(Func<Task> check, bool releaseBeforeAwait = true)
    {
        using var release = new ManualResetEventSlim(false);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocker = PdfiumWorker.Run(() => { entered.SetResult(); release.Wait(); }, WorkPriority.High);
        await entered.Task;
        try
        {
            var result = check();
            if (releaseBeforeAwait)
            {
                release.Set();
                await blocker;
            }
            await result;
        }
        finally { release.Set(); await blocker; }
    }

    private static Dictionary<PdfImageInfo, Task<PdfImageInfo?>> VisibilityRequests(DocumentView view) =>
        (Dictionary<PdfImageInfo, Task<PdfImageInfo?>>)typeof(DocumentView)
            .GetField("_imageVisibilityRequests", PrivateInstance)!.GetValue(view)!;

    private static bool IsVisibilityResolved(PdfImageInfo image) =>
        (bool)typeof(PdfImageInfo).GetProperty("IsVisibilityResolved", PrivateInstance)!.GetValue(image)!;

    private static async Task TestImageLimitsAsync(string directory)
    {
        foreach (var (width, height) in new[] { (5000, 5000), (20000, 1) })
        {
            string path = Path.Combine(directory, $"oversize-{width}-{height}.pdf");
            WritePdf(path, 0, pageContent: "q 120 0 0 60 50 50 cm /Im1 Do Q\n", sourceWidth: width, sourceHeight: height);
            var document = await PdfDocument.OpenAsync(path, null);
            var view = new DocumentView();
            var messages = new List<string>();
            view.ImageOperationFailed += messages.Add;
            try
            {
                var candidate = (await document.GetImagesAsync(0)).Single();
                bool rejected = false;
                try { await document.GetVisibleImageAsync(candidate); }
                catch (PdfImageException exception) { rejected = exception.Message.Contains("64 MiB"); }
                Require(rejected, "An oversized source was not rejected before mask rendering.");
                Load(view, document);
                Require(await view.GetImageBitmapAsync(candidate) == null && messages.Count == 1,
                    "A rejected export did not report its failure.");
                await ObserveAsyncVoid(() => view.CopyImage(candidate));
                Require(messages.Count == 2 && messages.All(message => message.Contains("64 MiB")),
                    "A rejected copy failed silently.");
                document.Close();
                Require(await view.GetImageBitmapAsync(candidate) == null && messages.Count == 2,
                    "Closing the document produced an image error prompt.");
            }
            finally { view.Unload(); document.Close(); }
        }

        var normal = await PdfDocument.OpenAsync(Path.Combine(directory, "images.pdf"), null);
        var normalView = new DocumentView();
        var failures = new List<string>();
        normalView.ImageOperationFailed += failures.Add;
        try
        {
            Load(normalView, normal);
            Require(await normalView.GetImageBitmapAsync(new PdfImageInfo(0, [], new Rect(0, 0, 1, 1))) == null && failures.Count == 1,
                "An invalid image failed silently.");
        }
        finally { normalView.Unload(); normal.Close(); }
    }

    private static async Task BenchmarkImageScansAsync(string directory)
    {
        foreach (int imageCount in new[] { 200, 512 })
        {
            var content = new StringBuilder();
            for (int index = 0; index < 20000; index++) content.Append("0 0 m 1 1 l S\n");
            for (int index = 0; index < imageCount; index++)
                content.Append($"q 2 0 0 2 {10 + index % 24 * 10} {10 + index / 24 * 10} cm /Im1 Do Q\n");
            string path = Path.Combine(directory, $"scan-{imageCount}.pdf");
            WritePdf(path, 0, pageContent: content.ToString());
            var document = await PdfDocument.OpenAsync(path, null);
            try
            {
                await document.GetTextLayoutAsync(0);
                await document.GetImagesAsync(0);
                var timings = new List<double>();
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    var watch = Stopwatch.StartNew();
                    var candidates = await document.GetImagesAsync(0);
                    watch.Stop();
                    Require(candidates.Length == imageCount && candidates.All(image => !IsVisibilityResolved(image)),
                        "The metadata scan resolved masks or lost candidates.");
                    timings.Add(watch.Elapsed.TotalMilliseconds);
                }
                timings.Sort();
                ScanBenchmarks.Add(new { images = imageCount, paths = 20000, warmScanMilliseconds = Math.Round(timings[1], 2) });
            }
            finally { document.Close(); }
        }
    }

    private static async Task TestExtractionAsync(string path)
    {
        var document = await PdfDocument.OpenAsync(path, null);
        try
        {
            var before = await document.RenderAsync(0, 600, 600, 0, null, false, WorkPriority.High);
            var images = await GetVisibleImagesAsync(document);
            Require(images.Length == 3 && images[1].ObjectPath.Length == 2, "Expected direct, nested and masked images.");
            foreach (var image in images)
            {
                var bitmap = await document.GetImageBitmapAsync(image);
                Require(bitmap is { PixelWidth: 600, PixelHeight: 300, IsFrozen: true }, "Image lost its original resolution.");
                var pixels = Pixels(bitmap!);
                if (image.ObjectPath[0] == 2)
                {
                    Require(pixels[(50 * 600 + 100) * 4 + 3] == 0, "Transparent pixels lost their mask.");
                    Require(Math.Abs(pixels[(50 * 600 + 300) * 4 + 3] - 128) <= 1, "Partial transparency was changed.");
                    Require(pixels[(50 * 600 + 500) * 4 + 3] == 255, "Opaque pixels were changed.");
                    foreach (string extension in new[] { ".jpg", ".bmp" })
                    {
                        var opaqueEncoder = ImageEncoder(bitmap!, extension);
                        var prepared = Pixels(opaqueEncoder.Frames[0]);
                        int hiddenColors = 0;
                        for (int offset = 0; offset < pixels.Length; offset += 4)
                        {
                            if (pixels[offset + 3] != 0) continue;
                            if (pixels[offset] != 0 || pixels[offset + 1] != 0 || pixels[offset + 2] != 0) hiddenColors++;
                            Require(prepared[offset] == 255 && prepared[offset + 1] == 255 &&
                                prepared[offset + 2] == 255 && prepared[offset + 3] == 255,
                                $"A PDF soft-mask pixel was not flattened to white for {extension}.");
                        }
                        Require(hiddenColors > 0, "The PDF fixture no longer exercises RGB hidden behind zero alpha.");
                        using var opaqueStream = new MemoryStream();
                        opaqueEncoder.Save(opaqueStream);
                        opaqueStream.Position = 0;
                        var opaqueResult = BitmapDecoder.Create(opaqueStream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
                        var decodedPixels = Pixels(opaqueResult);
                        int sample = (50 * 600 + 100) * 4;
                        Require(decodedPixels[sample] >= 250 && decodedPixels[sample + 1] >= 250 &&
                            decodedPixels[sample + 2] >= 250 && decodedPixels[sample + 3] == 255,
                            $"The encoded {extension} revealed hidden PDF pixels.");
                    }
                }
                else
                {
                    int offset = (10 * 600 + 10) * 4;
                    Require(pixels[offset] == 230 && pixels[offset + 1] == 120 &&
                        pixels[offset + 2] == (10 * 600 + 10) % 256 && pixels[offset + 3] == 255,
                        "Image pixels were resampled or recolored.");
                }
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap!));
                using var stream = new MemoryStream();
                encoder.Save(stream);
                stream.Position = 0;
                var decoded = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
                Require(pixels.SequenceEqual(Pixels(decoded)), "PNG round trip changed pixels or transparency.");
            }
            var restored = await GetVisibleImagesAsync(document);
            Require(images.Zip(restored).All(pair => pair.First.Rect == pair.Second.Rect &&
                pair.First.ObjectPath.SequenceEqual(pair.Second.ObjectPath)), "Extraction changed image bounds.");
            var after = await document.RenderAsync(0, 600, 600, 0, null, false, WorkPriority.High);
            Require(Pixels(before).SequenceEqual(Pixels(after)), "Extraction changed the rendered PDF page.");
        }
        finally { document.Close(); }
    }

    private static async Task TestClippedImagesAsync(string directory)
    {
        foreach (int rotation in new[] { 0, 90, 180, 270 })
        {
            string path = Path.Combine(directory, $"clipped-rotation-{rotation}.pdf");
            WritePdf(path, rotation, pageContent: "q 110 50 30 120 re W n 0 120 -60 0 170 50 cm /Im1 Do Q\n",
                splitColors: true, cropPage: true);
            var document = await PdfDocument.OpenAsync(path, null);
            try
            {
                var before = await document.RenderAsync(0, 600, 600, 0, null, false, WorkPriority.High);
                var images = await GetVisibleImagesAsync(document);
                Require(images.Length == 1, "The visible rotated image was lost.");
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    var bitmap = await document.GetImageBitmapAsync(images[0]);
                    Require(bitmap is { PixelWidth: 600, PixelHeight: 300 }, "Clipped image lost its native dimensions.");
                    var pixels = Pixels(bitmap!);
                    int visible = 0;
                    for (int offset = 0; offset < pixels.Length; offset += 4)
                    {
                        if (pixels[offset + 3] == 0) continue;
                        visible++;
                        Require(pixels[offset] == 0 && pixels[offset + 1] == 0 && pixels[offset + 2] == 255,
                            "A color outside the visible clip appeared in the exported image.");
                    }
                    Require(visible == 90000, "Rotated clipping was mapped to the wrong pixels.");
                }
                var after = await document.RenderAsync(0, 600, 600, 0, null, false, WorkPriority.High);
                Require(Pixels(before).SequenceEqual(Pixels(after)), "Isolated extraction altered the PDF page.");
            }
            finally { document.Close(); }
        }

        await CheckImageHitsAsync("hidden", "q 0 0 10 10 re W n 120 0 0 60 50 50 cm /Im1 Do Q\n",
            0, null, new Point(100, 210));
        await CheckImageHitsAsync("triangle", "q 50 50 m 170 50 l 50 110 l h W n 120 0 0 60 50 50 cm /Im1 Do Q\n",
            1, new Point(70, 240), new Point(150, 200));
        await CheckImageHitsAsync("parent-hidden", "q 0 0 10 10 re W n 2 0 0 2 100 120 cm /Fm1 Do Q\n",
            0, null, new Point(130, 165));
        await CheckImageHitsAsync("parent-clip", "q 120 120 20 30 re W n 2 0 0 2 100 120 cm /Fm1 Do Q\n",
            1, new Point(130, 165), new Point(110, 165));
        await CheckImageHitsAsync("form-bounds", "q 2 0 0 2 100 120 cm /Fm1 Do Q\n",
            1, new Point(130, 165), new Point(200, 165), "q 60 0 0 15 0 0 cm /Im1 Do Q\n");

        async Task CheckImageHitsAsync(string name, string content, int count, Point? visiblePoint, Point hiddenPoint,
            string? formContent = null)
        {
            string path = Path.Combine(directory, name + ".pdf");
            WritePdf(path, 0, pageContent: content, formContent: formContent);
            var document = await PdfDocument.OpenAsync(path, null);
            var view = new DocumentView();
            try
            {
                var before = await document.RenderAsync(0, 600, 600, 0, null, false, WorkPriority.High);
                var images = await GetVisibleImagesAsync(document);
                Require(images.Length == count, $"Unexpected visible image count for {name}.");
                var candidates = await document.GetImagesAsync(0);
                Load(view, document);
                typeof(DocumentView).GetField("_pageRects", PrivateInstance)!.SetValue(view,
                    new Rect[] { new(0, 0, 300, 300) });
                var cache = (Dictionary<int, PdfImageInfo[]>)typeof(DocumentView).GetField("_pageImages", PrivateInstance)!.GetValue(view)!;
                cache[0] = candidates;
                Require(await view.ImageAtPointAsync(hiddenPoint) == null, $"Invisible pixels were hit in {name}.");
                var checkedRequests = VisibilityRequests(view).Values.ToArray();
                Require(await view.ImageAtPointAsync(hiddenPoint) == null &&
                    checkedRequests.SequenceEqual(VisibilityRequests(view).Values), $"A hidden hit was not cached in {name}.");
                if (visiblePoint is { } point)
                    Require(await view.ImageAtPointAsync(point) != null, $"Visible pixels were not hit in {name}.");
                if (name == "parent-clip")
                {
                    var bitmap = await document.GetImageBitmapAsync(images[0]);
                    Require(bitmap is { PixelWidth: 600, PixelHeight: 300 }, "Parent clip changed source dimensions.");
                    var pixels = Pixels(bitmap!);
                    Require(pixels[(100 * 600 + 100) * 4 + 3] == 0 &&
                        pixels[(100 * 600 + 300) * 4 + 3] == 255 && pixels[(100 * 600 + 500) * 4 + 3] == 0,
                        "The parent Form clipping path was not applied to extraction.");
                }
                var after = await document.RenderAsync(0, 600, 600, 0, null, false, WorkPriority.High);
                Require(Pixels(before).SequenceEqual(Pixels(after)), $"Visibility probing altered {name}.");
            }
            finally { view.Unload(); document.Close(); }
        }
    }

    private static async Task TestReloadAsync(string path)
    {
        var settings = AppSettings.Current;
        var previous = (settings.TwoPage, settings.CoverPage, settings.Continuous, settings.RecentFiles);
        settings.TwoPage = false;
        settings.CoverPage = false;
        settings.Continuous = true;
        settings.RecentFiles = [];
        settings.AddRecent(path);
        var document = await PdfDocument.OpenAsync(path, null);
        var window = new MainWindow();
        window.Closing -= (CancelEventHandler)Delegate.CreateDelegate(typeof(CancelEventHandler), window,
            typeof(MainWindow).GetMethod("OnClosing", PrivateInstance | BindingFlags.DeclaredOnly)!);
        var panes = (ObservableCollection<DocumentPane>)typeof(MainWindow).GetField("_panes", PrivateInstance)!.GetValue(window)!;
        try
        {
            var pane = (DocumentPane)typeof(MainWindow).GetMethod("CreatePane", PrivateInstance)!.Invoke(window, [document])!;
            ((Panel)window.FindName("PaneHost")).Children.Add(pane);
            panes.Add(pane);
            pane.IsTwoPage = true;
            pane.IsCoverPage = true;
            pane.IsContinuous = false;
            pane.IsHandTool = true;
            pane.SetZoom(1.4);
            pane.Rotate(3);
            await ObserveAsyncVoid(() => Invoke(window, "ReloadPane", pane));
            Require(!ReferenceEquals(panes[0], pane), "The reload did not replace its document pane.");
            var reloadedView = (DocumentView)panes[0].FindName("View");
            Require(panes[0].IsTwoPage && panes[0].IsCoverPage && !panes[0].IsContinuous && panes[0].IsHandTool &&
                reloadedView.Rotation == 3 && reloadedView.ZoomMode == ZoomMode.Custom &&
                Math.Abs(reloadedView.Zoom - 1.4) < 0.001, "Reload lost the current view state.");
            Require(!settings.TwoPage && !settings.CoverPage && settings.Continuous,
                "Reload changed the defaults for future documents.");
        }
        finally
        {
            foreach (var pane in panes) pane.Close();
            document.Close();
            window.Close();
            (settings.TwoPage, settings.CoverPage, settings.Continuous, settings.RecentFiles) = previous;
        }
    }

    private static async Task TestSelectionAsync(string path)
    {
        var document = await PdfDocument.OpenAsync(path, null);
        var view = new DocumentView();
        try
        {
            Load(view, document);
            var images = await GetVisibleImagesAsync(document);
            var layout = await document.GetTextLayoutAsync(0);
            Point? textPoint = null;
            for (int row = 0; row < 100 && textPoint == null; row++)
                for (int column = 0; column < 100 && textPoint == null; column++)
                {
                    var point = new Point(column / 100.0, row / 100.0);
                    if (layout.HitTestChar(point, nearest: false) >= 0) textPoint = point;
                }
            Require(textPoint != null, "Fixture text was not found.");
            view.SelectImage(images[0]);
            Invoke(view, "SelectWordAt", 0, textPoint!.Value);
            Require(view.HasTextSelection && !view.HasImageSelection, "Word selection retained an image.");
            view.SelectImage(images[0]);
            Require(!view.HasTextSelection && view.HasImageSelection, "Image selection retained text.");
            view.SelectAll();
            Require(view.HasTextSelection && !view.HasImageSelection, "Select all retained an image.");
            view.ClearSelection();
            Require(!view.HasSelection, "Clear selection retained a selection.");

            typeof(DocumentView).GetField("_pageRects", PrivateInstance)!.SetValue(view,
                new Rect[] { new(-100, -210, 300, 300) });
            var imageCache = (Dictionary<int, PdfImageInfo[]>)typeof(DocumentView)
                .GetField("_pageImages", PrivateInstance)!.GetValue(view)!;
            imageCache[0] = images;
            for (int clickCount = 1; clickCount <= 3; clickCount++)
            {
                var down = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = Mouse.MouseDownEvent };
                typeof(MouseButtonEventArgs).GetProperty("ClickCount")!.SetValue(down, clickCount);
                Invoke(view, "OnMouseLeftButtonDown", down);
                await ObserveAsyncVoid(() => Invoke(view, "OnMouseLeftButtonUp", new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                    { RoutedEvent = Mouse.MouseUpEvent }));
                Require(clickCount == 3 ? view.HasTextSelection && !view.HasImageSelection :
                    !view.HasTextSelection && view.HasImageSelection, $"Unexpected selection after click {clickCount}.");
            }
            Require((await view.GetSelectedTextAsync())?.Trim() == "Hello world", "Triple click did not select page text.");
        }
        finally { view.Unload(); document.Close(); }
    }

    private static async Task TestContextMenuAsync(string path)
    {
        var document = await PdfDocument.OpenAsync(path, null);
        DocumentPane? pane = null;
        try
        {
            pane = new DocumentPane(document);
            var view = (DocumentView)pane.FindName("View");
            Load(view, document);
            await document.GetTextLayoutAsync(0);
            var images = await GetVisibleImagesAsync(document);
            typeof(DocumentView).GetField("_pageRects", PrivateInstance)!.SetValue(view,
                new Rect[] { new(0, 0, 300, 300) });
            var cache = (Dictionary<int, PdfImageInfo[]>)typeof(DocumentView)
                .GetField("_pageImages", PrivateInstance)!.GetValue(view)!;
            cache[0] = images;
            view.SelectAll();
            await InvokeTask(pane, "UpdateContextMenu", new Point(100, 210));
            Require(view.HasImageSelection && !view.HasTextSelection, "Right-clicking another image retained old text.");
            Require(((MenuItem)pane.FindName("CopyMenuItem")).Header.Equals("Copy image") &&
                ((MenuItem)pane.FindName("SaveImageMenuItem")).Visibility == Visibility.Visible,
                "Image context actions were not shown.");

            view.SelectAll();
            var rectangles = (Dictionary<int, Rect[]>)typeof(DocumentView).GetField("_selRects", PrivateInstance)!.GetValue(view)!;
            var textRectangle = rectangles[0][0];
            var textPoint = new Point((textRectangle.Left + textRectangle.Width / 2) * 300,
                (textRectangle.Top + textRectangle.Height / 2) * 300);
            cache[0] = [images[0] with { Rect = new Rect(0, 0, 1, 1) }];
            Require(view.IsPointInTextSelection(textPoint), "The selected text was not hit-tested.");
            await InvokeTask(pane, "UpdateContextMenu", textPoint);
            Require(view.HasTextSelection && !view.HasImageSelection &&
                ((MenuItem)pane.FindName("SaveImageMenuItem")).Visibility == Visibility.Collapsed,
                "Right-clicking selected text chose its background image.");
            await InvokeTask(pane, "UpdateContextMenu", new object[] { null! });
            Require(view.HasTextSelection && !view.HasImageSelection, "Keyboard context menu changed the text selection.");
            view.SelectImage(images[0]);
            await InvokeTask(pane, "UpdateContextMenu", new object[] { null! });
            Require(ReferenceEquals(view.SelectedImage, images[0]) &&
                ((MenuItem)pane.FindName("SaveImageMenuItem")).Visibility == Visibility.Visible,
                "Keyboard context menu lost the selected image.");
            cache[0] = images;
            await InvokeTask(pane, "UpdateContextMenu", new Point(290, 290));
            Require(!((MenuItem)pane.FindName("CopyMenuItem")).IsEnabled &&
                ((MenuItem)pane.FindName("SaveImageMenuItem")).Visibility == Visibility.Collapsed,
                "Right-clicking blank space retained the previous image actions.");
        }
        finally { pane?.Close(); document.Close(); }
    }

    private static async Task TestPreferenceDefaultsAsync(string path)
    {
        var settings = AppSettings.Current;
        var previous = (settings.TwoPage, settings.CoverPage, settings.Continuous);
        var document = await PdfDocument.OpenAsync(path, null);
        var view = new DocumentView();
        Window? dialog = null;
        DocumentPane? newPane = null;
        try
        {
            settings.TwoPage = false;
            settings.CoverPage = false;
            settings.Continuous = true;
            Load(view, document);
            view.IsContinuous = true;
            int saved = 0, applied = 0;
            Action apply = () =>
            {
                applied++;
                view.IsTwoPage = settings.TwoPage;
                view.IsCoverPage = settings.CoverPage;
                view.IsContinuous = settings.Continuous;
            };
            dialog = (Window)Activator.CreateInstance(typeof(PreferencesDialog), PrivateInstance, null,
                new object?[] { apply, (Action)(() => saved++) }, null)!;
            Require(saved == 0 && applied == 0, "Opening preferences changed settings or the document.");
            ((ComboBox)dialog.FindName("PageLayoutComboBox")).SelectedIndex = 1;
            ((ToggleButton)dialog.FindName("CoverPageToggle")).IsChecked = true;
            ((ToggleButton)dialog.FindName("ContinuousToggle")).IsChecked = false;
            Require(saved == 3 && applied == 0 && !view.IsTwoPage && !view.IsCoverPage && view.IsContinuous,
                "Changing defaults altered the existing document.");
            newPane = new DocumentPane(await PdfDocument.OpenAsync(path, null));
            Require(newPane.IsTwoPage && newPane.IsCoverPage && !newPane.IsContinuous,
                "New documents did not receive the updated defaults.");
            ((Button)dialog.FindName("ApplyPageDisplayButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Require(applied == 1 && saved == 3 && view.IsTwoPage && view.IsCoverPage && !view.IsContinuous,
                "Explicitly applying defaults did not update the current document.");
            dialog.Close();
            dialog = (Window)Activator.CreateInstance(typeof(PreferencesDialog), PrivateInstance, null,
                new object?[] { null, (Action)(() => saved++) }, null)!;
            Require(!((Button)dialog.FindName("ApplyPageDisplayButton")).IsEnabled,
                "Apply was enabled without a current document.");
        }
        finally
        {
            dialog?.Close();
            newPane?.Close();
            view.Unload();
            document.Close();
            (settings.TwoPage, settings.CoverPage, settings.Continuous) = previous;
        }
    }

    private static async Task TestPreferenceLayoutAsync()
    {
        var settings = AppSettings.Current;
        var previous = (settings.TwoPage, settings.HandToolSelectsText, settings.CoverPage, settings.Continuous);
        Window? dialog = null;
#pragma warning disable WPF0001
        var previousTheme = Application.Current.ThemeMode;
        Application.Current.ThemeMode = ThemeMode.Light;
#pragma warning restore WPF0001
        try
        {
            settings.TwoPage = false;
            int saved = 0;
            dialog = (Window)Activator.CreateInstance(typeof(PreferencesDialog), PrivateInstance, null,
                new object?[] { (Action)(() => { }), (Action)(() => saved++) }, null)!;
            dialog.ShowActivated = false;
            dialog.WindowStartupLocation = WindowStartupLocation.Manual;
            dialog.Left = SystemParameters.WorkArea.Left + 20;
            dialog.Top = SystemParameters.WorkArea.Top + 20;
            dialog.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Require(dialog.ResizeMode == ResizeMode.CanResize && double.IsPositiveInfinity(dialog.MaxWidth) &&
                double.IsPositiveInfinity(dialog.MaxHeight), "Preferences has a permanent size cap that prevents maximizing.");
            var categories = (ListBox)dialog.FindName("CategoryList");
            var scroll = (ScrollViewer)dialog.FindName("SettingsScroll");
            var close = (Button)dialog.FindName("CloseButton");
            ((Border)dialog.FindName("AssociationBadge")).Visibility = Visibility.Visible;
            ((TextBlock)dialog.FindName("AssociationBadgeText")).Text = "Path changed";
            ((Button)dialog.FindName("AssociationPrimaryButton")).Content = "Update";
            ((Button)dialog.FindName("AssociationRemoveButton")).Visibility = Visibility.Visible;
            foreach (var size in new[] { new Size(840, 560), new Size(740, 460), new Size(659, 380), new Size(640, 360) })
            {
                double requestedWidth = Math.Max(size.Width, dialog.MinWidth);
                double requestedHeight = Math.Max(size.Height, dialog.MinHeight);
                dialog.Width = requestedWidth;
                dialog.Height = requestedHeight;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Require(Math.Abs(dialog.ActualWidth - requestedWidth) <= 1 && Math.Abs(dialog.ActualHeight - requestedHeight) <= 1,
                    "Preferences unexpectedly changed the requested window size.");
                for (int category = 0; category < 3; category++)
                {
                    categories.SelectedIndex = category;
                    scroll.ScrollToTop();
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    var closeBounds = close.TransformToAncestor(dialog).TransformBounds(new Rect(new Point(), close.RenderSize));
                    Require(closeBounds.Bottom <= dialog.ActualHeight && closeBounds.Right <= dialog.ActualWidth,
                        "The Close button moved outside the window.");
                    foreach (var text in VisualElements(scroll).OfType<TextBlock>().Where(text => text.IsVisible))
                    {
                        var bounds = text.TransformToAncestor(scroll).TransformBounds(new Rect(new Point(), text.RenderSize));
                        Require(bounds.Left >= -1 && bounds.Right <= scroll.ActualWidth + 1,
                            $"Text overflow at {size}: {text.Text}");
                    }
                }
            }

            double previousScrollMaxHeight = scroll.MaxHeight;
            scroll.MaxHeight = 160;
            categories.SelectedIndex = 0;
            scroll.ScrollToBottom();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Require(scroll.VerticalOffset > 0, "The category scroll fixture did not overflow.");
            categories.SelectedIndex = 1;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Require(scroll.VerticalOffset == 0, "Switching categories retained the previous scroll offset.");
            scroll.MaxHeight = previousScrollMaxHeight;
            var coverCard = (Border)dialog.FindName("CoverPageCard");
            var cover = (ToggleButton)dialog.FindName("CoverPageToggle");
            var coverToggle = (IToggleProvider)new ToggleButtonAutomationPeer(cover).GetPattern(PatternInterface.Toggle)!;
            Require(!coverCard.IsEnabled && !cover.IsEnabled && coverCard.Opacity == 1 &&
                VisualElements(coverCard).OfType<TextBlock>().All(text =>
                    ReferenceEquals(text.Foreground, dialog.FindResource("TextFillColorDisabledBrush"))),
                "The disabled cover option must use disabled text colors without dimming its switch again.");
            bool rejected = false;
            try { coverToggle.Toggle(); }
            catch (ElementNotEnabledException) { rejected = true; }
            Require(rejected && saved == 0, "A disabled setting could be changed.");
            ((ComboBox)dialog.FindName("PageLayoutComboBox")).SelectedIndex = 1;
            Require(coverCard.IsEnabled && cover.IsEnabled && coverCard.Opacity == 1,
                "The cover row did not re-enable after choosing two pages.");
            foreach (string name in new[] { "HandToolSelectTextToggle", "CoverPageToggle", "ContinuousToggle" })
            {
                categories.SelectedIndex = name == "HandToolSelectTextToggle" ? 0 : 1;
                var toggle = (ToggleButton)dialog.FindName(name);
                toggle.BringIntoView();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var row = (Grid)toggle.Parent;
                var parent = (Border)row.Parent;
                Require(toggle.ActualWidth == 40 && toggle.ActualHeight >= 32 && toggle.Content == null,
                    $"{name} does not have an independent switch hit target.");
                var title = VisualElements(row).OfType<TextBlock>().First(text => text.Text.Length > 5);
                double titleInset = title.TranslatePoint(new Point(), parent).X;
                double expectedTitleInset = parent.BorderThickness.Left + parent.Padding.Left + 32 + 4;
                Require(Math.Abs(titleInset - expectedTitleInset) <= 2,
                    $"{name} title is shifted: {titleInset}; expected {expectedTitleInset}.");
                var indicator = (FrameworkElement)toggle.Template.FindName("SwitchTrack", toggle);
                var indicatorBounds = indicator.TransformToAncestor(parent).TransformBounds(new Rect(new Point(), indicator.RenderSize));
                double rightInset = parent.ActualWidth - indicatorBounds.Right;
                Require(rightInset >= 16 && rightInset <= 20, $"{name} indicator has incorrect right padding: {rightInset}.");
                foreach (var text in VisualElements(row).OfType<TextBlock>().Where(text => text.IsVisible))
                {
                    var point = text.TranslatePoint(new Point(text.ActualWidth / 2, text.ActualHeight / 2), dialog);
                    Require(!HasAncestor(dialog.InputHitTest(point) as DependencyObject, toggle),
                        $"Clicking the title, description or icon would toggle {name}.");
                }
                var gap = toggle.TranslatePoint(new Point(-8, toggle.ActualHeight / 2), dialog);
                Require(!HasAncestor(dialog.InputHitTest(gap) as DependencyObject, toggle),
                    $"Clicking the setting row's empty space would toggle {name}.");
                var switchPoint = toggle.TranslatePoint(new Point(toggle.ActualWidth / 2, toggle.ActualHeight / 2), dialog);
                Require(HasAncestor(dialog.InputHitTest(switchPoint) as DependencyObject, toggle),
                    $"The switch area of {name} is not clickable.");
                Require(indicator.ActualWidth == 40 && indicator.ActualHeight == 20 && !toggle.IsThreeState && toggle.FocusVisualStyle != null,
                    $"{name} lost its switch dimensions or native focus behavior.");
                bool? wasChecked = toggle.IsChecked;
                int beforeSave = saved;
                ((IToggleProvider)new ToggleButtonAutomationPeer(toggle).GetPattern(PatternInterface.Toggle)!).Toggle();
                Require(toggle.IsChecked != wasChecked && saved == beforeSave + 1,
                    $"{name} did not toggle and persist exactly once.");
                await WaitForSwitchStateAsync(toggle);
                var thumb = (FrameworkElement)toggle.Template.FindName("SwitchThumb", toggle);
                Require(Math.Abs(((TranslateTransform)thumb.RenderTransform).X - (toggle.IsChecked == true ? 9 : -9)) < 0.1,
                    $"{name} thumb did not follow its checked state.");
            }

            await TestSwitchVisualStatesAsync(dialog, () => saved);
            dialog.Width = 840;
            dialog.Height = 560;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var restoredSize = new Size(dialog.ActualWidth, dialog.ActualHeight);
            dialog.WindowState = WindowState.Maximized;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            AssertMaximizedBounds(dialog);
            dialog.WindowState = WindowState.Minimized;
            dialog.WindowState = WindowState.Maximized;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            AssertMaximizedBounds(dialog);
            dialog.WindowState = WindowState.Normal;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Require(Math.Abs(dialog.ActualWidth - restoredSize.Width) <= 1 &&
                Math.Abs(dialog.ActualHeight - restoredSize.Height) <= 1,
                $"Maximizing changed the restored window size: {dialog.ActualWidth}x{dialog.ActualHeight}; expected {restoredSize}.");
        }
        finally
        {
            dialog?.Close();
            (settings.TwoPage, settings.HandToolSelectsText, settings.CoverPage, settings.Continuous) = previous;
#pragma warning disable WPF0001
            Application.Current.ThemeMode = previousTheme;
#pragma warning restore WPF0001
        }
    }

    private static async Task TestSwitchVisualStatesAsync(Window dialog, Func<int> saveCount)
    {
        var policy = typeof(ToggleSwitchVisualStateManager).GetMethod("ShouldAnimate", BindingFlags.Static | BindingFlags.NonPublic)!;
        foreach (var (requested, loaded, enabled, contrast, expected) in new[]
        {
            (true, true, true, false, true), (false, true, true, false, false),
            (true, false, true, false, false), (true, true, false, false, false), (true, true, true, true, false),
        })
            Require((bool)policy.Invoke(null, [requested, loaded, enabled, contrast])! == expected,
                "Switch motion did not honor startup, reduced-motion or high-contrast policy.");

        var categories = (ListBox)dialog.FindName("CategoryList");
        categories.SelectedIndex = 0;
        var toggle = (ToggleButton)dialog.FindName("HandToolSelectTextToggle");
        toggle.BringIntoView();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Require(ToggleSwitchVisualStateManager.GetAnimationsEnabled(toggle) == SystemParameters.ClientAreaAnimation &&
            ToggleSwitchVisualStateManager.GetHighContrast(toggle) == SystemParameters.HighContrast,
            "Switch policy bindings do not follow Windows settings.");
        Require(!VisualElements(dialog).OfType<CheckBox>().Any(), "Preferences retained an old checkbox.");
        var peer = new ToggleButtonAutomationPeer(toggle);
        Require(peer.GetAutomationControlType() == AutomationControlType.Button && !string.IsNullOrEmpty(peer.GetName()),
            "The switch lost its native automation role or accessible name.");
        var provider = (IToggleProvider)peer.GetPattern(PatternInterface.Toggle)!;
        bool? original = toggle.IsChecked;
        int before = saveCount();
        toggle.Focus();
        var source = PresentationSource.FromVisual(toggle)!;
        toggle.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, Key.Space)
            { RoutedEvent = Keyboard.KeyDownEvent });
        var thumb = (Border)toggle.Template.FindName("SwitchThumb", toggle);
        Require(toggle.IsPressed && thumb.Width == 17, "Space did not show the switch's pressed feedback.");
        toggle.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, Key.Space)
            { RoutedEvent = Keyboard.KeyUpEvent });
        await WaitForSwitchStateAsync(toggle);
        Require(toggle.IsChecked != original && saveCount() == before + 1,
            "Space did not toggle and save exactly once.");
        before = saveCount();
        original = toggle.IsChecked;
        provider.Toggle();
        provider.Toggle();
        await WaitForSwitchStateAsync(toggle);
        Require(toggle.IsChecked == original && saveCount() == before + 2,
            "Rapid switch changes lost the final state or duplicated persistence.");
        var mouseOverKey = (DependencyPropertyKey)typeof(UIElement).GetField("IsMouseOverPropertyKey", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        try
        {
            toggle.SetValue(mouseOverKey, true);
            Require(thumb.Width == 14 && thumb.Height == 14, "The switch did not show its pointer-over feedback.");
        }
        finally { toggle.ClearValue(mouseOverKey); }

        ToggleSwitchVisualStateManager.SetAnimationsEnabled(toggle, false);
        provider.Toggle();
        await WaitForSwitchStateAsync(toggle);
        ToggleSwitchVisualStateManager.SetHighContrast(toggle, true);
        var track = (System.Windows.Shapes.Rectangle)toggle.Template.FindName("SwitchTrack", toggle);
        var outline = (System.Windows.Shapes.Rectangle)toggle.Template.FindName("SwitchTrackOutline", toggle);
        foreach (bool isOn in new[] { false, true })
        {
            toggle.IsChecked = isOn;
            await WaitForSwitchStateAsync(toggle);
            Require(((SolidColorBrush)track.Fill).Color == (isOn ? SystemColors.HighlightColor : SystemColors.WindowColor) &&
                outline.Visibility == Visibility.Visible &&
                ((SolidColorBrush)outline.Stroke).Color == (isOn ? SystemColors.HighlightColor : SystemColors.WindowTextColor) &&
                ((SolidColorBrush)thumb.Background).Color == (isOn ? SystemColors.HighlightTextColor : SystemColors.WindowTextColor),
                "High-contrast switch colors did not use Windows system colors.");
        }
        toggle.IsEnabled = false;
        try
        {
            foreach (bool isOn in new[] { false, true })
            {
                toggle.IsChecked = isOn;
                await WaitForSwitchStateAsync(toggle);
                Require(outline.Visibility == Visibility.Visible && ((SolidColorBrush)outline.Stroke).Color == SystemColors.GrayTextColor &&
                    ((SolidColorBrush)thumb.Background).Color == (isOn ? SystemColors.WindowColor : SystemColors.GrayTextColor),
                    "The disabled switch lost its high-contrast state feedback.");
                int unchanged = saveCount();
                bool rejected = false;
                try { provider.Toggle(); }
                catch (ElementNotEnabledException) { rejected = true; }
                Require(rejected && saveCount() == unchanged, "Automation changed a disabled switch.");
            }
        }
        finally { toggle.IsEnabled = true; }
        toggle.ClearValue(ToggleSwitchVisualStateManager.AnimationsEnabledProperty);
        toggle.ClearValue(ToggleSwitchVisualStateManager.HighContrastProperty);

        var cover = (ToggleButton)dialog.FindName("CoverPageToggle");
        var continuous = (ToggleButton)dialog.FindName("ContinuousToggle");
        var layout = (ComboBox)dialog.FindName("PageLayoutComboBox");
#pragma warning disable WPF0001
        foreach (var theme in new[] { ThemeMode.Light, ThemeMode.Dark })
        {
            Application.Current.ThemeMode = theme;
#pragma warning restore WPF0001
            categories.SelectedIndex = 0;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            await TestSwitchTrackRenderingAsync(toggle, theme.ToString());
            foreach (bool disabled in new[] { false, true })
            {
                dialog.Width = disabled ? dialog.MinWidth : 960;
                dialog.Height = 680;
                categories.SelectedIndex = 1;
                layout.SelectedIndex = disabled ? 0 : 1;
                cover.IsChecked = disabled;
                continuous.IsChecked = true;
                ((ScrollViewer)dialog.FindName("SettingsScroll")).ScrollToTop();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                await WaitForSwitchStateAsync(cover);
                await WaitForSwitchStateAsync(continuous);
                var coverThumb = (FrameworkElement)cover.Template.FindName("SwitchThumb", cover);
                var continuousThumb = (FrameworkElement)continuous.Template.FindName("SwitchThumb", continuous);
                Require(!ReferenceEquals(coverThumb.RenderTransform, continuousThumb.RenderTransform) &&
                    Math.Abs(((TranslateTransform)coverThumb.RenderTransform).X - (cover.IsChecked == true ? 9 : -9)) < 0.1 &&
                    Math.Abs(((TranslateTransform)continuousThumb.RenderTransform).X - 9) < 0.1,
                    "Switch instances shared an animated transform or overwrote another switch's state.");
                dialog.UpdateLayout();
                var content = (FrameworkElement)dialog.Content;
                var visual = new DrawingVisual();
                using (var context = visual.RenderOpen())
                {
                    context.DrawRectangle((Brush)dialog.FindResource("SolidBackgroundFillColorBaseBrush"), null, new Rect(content.RenderSize));
                    context.DrawRectangle(new VisualBrush(content)
                    {
                        ViewboxUnits = BrushMappingMode.Absolute,
                        Viewbox = new Rect(content.RenderSize),
                        Stretch = Stretch.Fill,
                    }, null, new Rect(content.RenderSize));
                }
                var dpi = VisualTreeHelper.GetDpi(content);
                var bitmap = new RenderTargetBitmap((int)Math.Ceiling(content.ActualWidth * dpi.DpiScaleX),
                    (int)Math.Ceiling(content.ActualHeight * dpi.DpiScaleY), 96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
                bitmap.Render(visual);
                string capture = Path.Combine(Path.GetTempPath(), $"PdfAir-settings-switch-{theme}-{disabled}-{Guid.NewGuid():N}.png");
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using (var output = File.Create(capture)) encoder.Save(output);
                SettingsSwitchChecks.Add(new { theme = theme.ToString(), disabledCover = disabled, width = dialog.ActualWidth, capture });
            }
        }
    }

    private static async Task TestStandaloneSwitchModuleAsync()
    {
        var window = new Window { Width = 240, Height = 120, ShowInTaskbar = false, ShowActivated = false };
        window.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/PdfAir;component/Controls/ToggleSwitch/ToggleSwitch.xaml", UriKind.Relative),
        });
        var source = new ToggleButton { IsChecked = false };
        var toggle = new ToggleButton { Style = (Style)window.FindResource("ToggleSwitchStyle") };
        toggle.SetBinding(ToggleButton.IsCheckedProperty, new System.Windows.Data.Binding(nameof(ToggleButton.IsChecked))
        {
            Source = source,
            Mode = System.Windows.Data.BindingMode.TwoWay,
        });
        var panel = new StackPanel();
        panel.Children.Add(source);
        panel.Children.Add(toggle);
        window.Content = panel;
        try
        {
            window.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Require(toggle.UseLayoutRounding && toggle.Template.FindName("SwitchTrack", toggle) != null &&
                source.Template.FindName("SwitchTrack", source) == null,
                "The standalone switch module is not self-contained or changed ordinary toggle buttons.");
            source.IsChecked = true;
            await WaitForSwitchStateAsync(toggle);
            Require(toggle.IsChecked == true, "The standalone switch did not receive its bound value.");
            ((IToggleProvider)new ToggleButtonAutomationPeer(toggle).GetPattern(PatternInterface.Toggle)!).Toggle();
            await WaitForSwitchStateAsync(toggle);
            Require(source.IsChecked == false, "The standalone switch did not update its two-way binding.");
            await TestSwitchTrackRenderingAsync(toggle, "Standalone");
        }
        finally { window.Close(); }
    }

    private static async Task TestSwitchTrackRenderingAsync(ToggleButton toggle, string theme)
    {
        var mouseOverKey = (DependencyPropertyKey)typeof(UIElement).GetField("IsMouseOverPropertyKey", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var pressedKey = (DependencyPropertyKey)typeof(ButtonBase).GetField("IsPressedPropertyKey", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        bool? original = toggle.IsChecked;
        ToggleSwitchVisualStateManager.SetHighContrast(toggle, false);
        try
        {
            foreach (bool isOn in new[] { false, true })
            foreach (bool enabled in new[] { true, false })
            foreach (string state in new[] { "Normal", "PointerOver", "Pressed" })
            {
                toggle.IsChecked = isOn;
                toggle.IsEnabled = enabled;
                toggle.SetValue(mouseOverKey, state != "Normal");
                toggle.SetValue(pressedKey, enabled && state == "Pressed");
                await WaitForSwitchStateAsync(toggle);
                toggle.UpdateLayout();
                var track = (System.Windows.Shapes.Rectangle)toggle.Template.FindName("SwitchTrack", toggle);
                var outline = (System.Windows.Shapes.Rectangle)toggle.Template.FindName("SwitchTrackOutline", toggle);
                Require(track.StrokeThickness == 0 && track.Stroke == null && outline.Fill == null && outline.StrokeThickness == 1 &&
                    track.RenderSize == new Size(40, 20) && outline.RenderSize == track.RenderSize &&
                    outline.Visibility == (isOn ? Visibility.Hidden : Visibility.Visible),
                    $"{theme}/{isOn}/{enabled}/{state}: switch fill and outline are not independent full-size layers.");
                string fillKey = isOn ? !enabled ? "AccentFillColorDisabledBrush" : state switch
                {
                    "PointerOver" => "AccentFillColorSecondaryBrush",
                    "Pressed" => "AccentFillColorTertiaryBrush",
                    _ => "AccentFillColorDefaultBrush",
                } : !enabled ? "ControlAltFillColorDisabledBrush" : state switch
                {
                    "PointerOver" => "ControlAltFillColorTertiaryBrush",
                    "Pressed" => "ControlAltFillColorQuarternaryBrush",
                    _ => "ControlAltFillColorSecondaryBrush",
                };
                Require(ReferenceEquals(track.Fill, toggle.FindResource(fillKey)),
                    $"{theme}/{isOn}/{enabled}/{state}: track uses the wrong theme brush.");
                Require(ReferenceEquals(outline.Stroke, toggle.FindResource(enabled ?
                    "ControlStrongStrokeColorDefaultBrush" : "ControlStrongStrokeColorDisabledBrush")),
                    $"{theme}/{enabled}/{state}: outline uses the wrong theme brush.");
                var thumb = (Border)toggle.Template.FindName("SwitchThumb", toggle);
                string thumbKey = isOn ? enabled ? "TextOnAccentFillColorPrimaryBrush" : "TextOnAccentFillColorDisabledBrush" :
                    enabled ? "TextFillColorSecondaryBrush" : "TextFillColorDisabledBrush";
                Require(ReferenceEquals(thumb.Background, toggle.FindResource(thumbKey)),
                    $"{theme}/{isOn}/{enabled}/{state}: thumb uses the wrong theme brush.");
                var thumbBounds = thumb.TransformToVisual(track).TransformBounds(new Rect(thumb.RenderSize));
                if (enabled && state == "Pressed")
                    Require(thumb.Width == 17 && thumb.Height == 14 &&
                        Math.Abs((isOn ? 40 - thumbBounds.Right : thumbBounds.Left) - 3) < 0.1,
                        $"{theme}/{isOn}: pressing the switch did not preserve its 3-DIP outer inset: {thumbBounds}.");
                else
                    Require(thumb.HorizontalAlignment == HorizontalAlignment.Center && thumb.Margin == new Thickness(0) &&
                        thumb.Width == (enabled && state == "PointerOver" ? 14 : 12),
                        $"{theme}/{isOn}/{state}: the switch retained its pressed geometry.");
                if (!isOn) continue;
                foreach (double dpi in new[] { 96.0, 120.0, 144.0, 192.0 })
                    AssertSwitchTrackCoverage(track, dpi, $"{theme}/{enabled}/{state}");
            }
            SettingsSwitchChecks.Add(new { theme, trackCoverage = true, dpi = new[] { 96, 120, 144, 192 } });
        }
        finally
        {
            toggle.ClearValue(mouseOverKey);
            toggle.ClearValue(pressedKey);
            toggle.ClearValue(UIElement.IsEnabledProperty);
            toggle.IsChecked = original;
            toggle.ClearValue(ToggleSwitchVisualStateManager.HighContrastProperty);
        }
    }

    private static void AssertSwitchTrackCoverage(System.Windows.Shapes.Rectangle track, double dpi, string state)
    {
        var bounds = new Rect(track.RenderSize);
        var actual = new DrawingVisual();
        using (var context = actual.RenderOpen())
            context.DrawRectangle(new VisualBrush(track)
            {
                ViewboxUnits = BrushMappingMode.Absolute,
                Viewbox = bounds,
                Stretch = Stretch.Fill,
            }, null, bounds);
        var expected = new DrawingVisual();
        using (var context = expected.RenderOpen())
            context.DrawRoundedRectangle(track.Fill, null, bounds, 10, 10);
        int width = (int)Math.Ceiling(bounds.Width * dpi / 96);
        int height = (int)Math.Ceiling(bounds.Height * dpi / 96);
        byte[] Render(DrawingVisual visual)
        {
            var bitmap = new RenderTargetBitmap(width, height, dpi, dpi, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var pixels = new byte[width * height * 4];
            bitmap.CopyPixels(pixels, width * 4, 0);
            return pixels;
        }
        byte[] actualPixels = Render(actual);
        byte[] expectedPixels = Render(expected);
        byte interiorAlpha = expectedPixels[((height / 2) * width + width / 2) * 4 + 3];
        Require(interiorAlpha > 0, $"{state}: the reference track is blank.");
        int compared = 0;
        for (int index = 3; index < expectedPixels.Length; index += 4)
        {
            if (expectedPixels[index] != interiorAlpha) continue;
            compared++;
            Require(Math.Abs(actualPixels[index] - interiorAlpha) <= 2,
                $"{state}/{dpi} DPI: track has an interior seam at ({index / 4 % width}, {index / 4 / width}); alpha {actualPixels[index]}, expected {interiorAlpha}.");
        }
        Require(compared > 200, $"{state}/{dpi} DPI: insufficient interior coverage samples.");
    }

    private static async Task WaitForSwitchStateAsync(ToggleButton toggle)
    {
        double expected = toggle.IsChecked == true ? 9 : -9;
        bool IsAtTarget() => toggle.Template.FindName("SwitchThumb", toggle) is FrameworkElement
            { RenderTransform: TranslateTransform transform } && Math.Abs(transform.X - expected) < 0.1;
        if (IsAtTarget()) return;
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler rendering = (_, _) =>
        {
            if (IsAtTarget()) finished.TrySetResult();
        };
        CompositionTarget.Rendering += rendering;
        try
        {
            toggle.InvalidateVisual();
            await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException exception)
        {
            var current = (FrameworkElement)toggle.Template.FindName("SwitchThumb", toggle);
            throw new InvalidOperationException($"{toggle.Name}: checked={toggle.IsChecked}, visible={toggle.IsVisible}, offset={((TranslateTransform)current.RenderTransform).X}, expected={expected}.", exception);
        }
        finally { CompositionTarget.Rendering -= rendering; }
    }

    private static void AssertMaximizedBounds(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        var monitor = new NativeMonitorInfo { Size = Marshal.SizeOf<NativeMonitorInfo>() };
        Require(GetMonitorInfo(MonitorFromWindow(handle, 2), ref monitor), "Cannot read monitor work area.");
        var expected = monitor.Work;
        Require(DwmGetWindowAttribute(handle, 9, out var actual, Marshal.SizeOf<NativeBounds>()) == 0,
            "Cannot read visible window bounds.");
        Require(Math.Abs(actual.Left - expected.Left) <= 1 && Math.Abs(actual.Top - expected.Top) <= 1 &&
            Math.Abs(actual.Right - expected.Right) <= 1 && Math.Abs(actual.Bottom - expected.Bottom) <= 1,
            $"Maximized preferences left a gap: {actual.Left},{actual.Top},{actual.Right},{actual.Bottom}; " +
            $"expected {expected.Left},{expected.Top},{expected.Right},{expected.Bottom}.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeBounds { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMonitorInfo { public int Size; public NativeBounds Monitor, Work; public uint Flags; }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr handle, int flags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref NativeMonitorInfo info);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr handle, out NativeBounds bounds);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr handle, uint attribute, out NativeBounds bounds, int size);

    private static IEnumerable<DependencyObject> VisualElements(DependencyObject root)
    {
        yield return root;
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            foreach (var child in VisualElements(VisualTreeHelper.GetChild(root, index))) yield return child;
    }

    private static bool HasAncestor(DependencyObject? child, DependencyObject ancestor)
    {
        while (child != null)
        {
            if (ReferenceEquals(child, ancestor)) return true;
            child = child is Visual ? VisualTreeHelper.GetParent(child) : LogicalTreeHelper.GetParent(child);
        }
        return false;
    }

    private static async Task TestPendingReadAsync(string path, bool closeDocument)
    {
        var document = await PdfDocument.OpenAsync(path, null);
        var replacement = closeDocument ? null : await PdfDocument.OpenAsync(path, null);
        DocumentPane? pane = null;
        using var releaseWorker = new ManualResetEventSlim(false);
        Task? blocker = null;
        try
        {
            pane = new DocumentPane(document);
            var view = (DocumentView)pane.FindName("View");
            var image = (await GetVisibleImagesAsync(document))[0];
            view.SelectImage(image);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            blocker = PdfiumWorker.Run(() => { entered.SetResult(); releaseWorker.Wait(); }, WorkPriority.High);
            await entered.Task;
            var pending = view.GetImageBitmapAsync(image);
            Task copy = Task.CompletedTask, save = Task.CompletedTask;
            if (closeDocument)
            {
                copy = ObserveAsyncVoid(() => view.CopyImage(image));
                save = ObserveAsyncVoid(() => Invoke(pane, "OnSaveImageClick", pane, new RoutedEventArgs(ButtonBase.ClickEvent)));
                pane.Close();
            }
            else
            {
                Load(view, replacement!);
            }
            releaseWorker.Set();
            Require(await pending == null, "A stale image escaped after closing or replacing its document.");
            await Task.WhenAll(copy, save);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        }
        finally
        {
            releaseWorker.Set();
            if (blocker != null) await blocker;
            pane?.Close();
            document.Close();
            replacement?.Close();
        }
    }

    private static async Task TestCompletedReadAsync(string path)
    {
        var document = await PdfDocument.OpenAsync(path, null);
        var view = new DocumentView();
        try
        {
            Load(view, document);
            var image = (await document.GetImagesAsync(0))[0];
            var pending = view.GetImageBitmapAsync(image);
            PdfiumWorker.Run(() => { }).GetAwaiter().GetResult();
            view.Unload();
            Require(await pending == null, "A completed worker result escaped after unloading the view.");
        }
        finally { view.Unload(); document.Close(); }
    }

    private static Task ObserveAsyncVoid(Action action)
    {
        var previous = SynchronizationContext.Current!;
        var context = new CompletionContext(previous);
        SynchronizationContext.SetSynchronizationContext(context);
        try { action(); }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        return context.Completion.Task;
    }

    private sealed class CompletionContext(SynchronizationContext inner) : SynchronizationContext
    {
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _operations;
        public override void OperationStarted() => _operations++;
        public override void OperationCompleted() { if (--_operations == 0) Completion.TrySetResult(); }
        public override void Post(SendOrPostCallback callback, object? state) => inner.Post(callback, state);
    }

    private static void Load(DocumentView view, PdfDocument document) =>
        view.Load(document, 0, ZoomMode.FitPage, 1, false, false, false);

    private static void Invoke(object target, string method, params object[] arguments) =>
        target.GetType().GetMethod(method, PrivateInstance)!.Invoke(target, arguments);

    private static Task InvokeTask(object target, string method, params object[] arguments) =>
        (Task)target.GetType().GetMethod(method, PrivateInstance)!.Invoke(target, arguments)!;

    private static async Task<PdfImageInfo[]> GetVisibleImagesAsync(PdfDocument document)
    {
        var visible = new List<PdfImageInfo>();
        foreach (var candidate in await document.GetImagesAsync(0))
            if (await document.GetVisibleImageAsync(candidate) is { } image) visible.Add(image);
        return [.. visible];
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static byte[] Pixels(BitmapSource bitmap)
    {
        var converted = new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
        int stride = converted.PixelWidth * 4;
        var bytes = new byte[stride * converted.PixelHeight];
        converted.CopyPixels(bytes, stride, 0);
        return bytes;
    }

    private static void WritePdf(string path, int rotation, string? pageContent = null, string? formContent = null,
        bool splitColors = false, bool cropPage = false, int sourceWidth = 600, int sourceHeight = 300, int pageCount = 1)
    {
        var pixels = new byte[600 * 300 * 3];
        var mask = new byte[600 * 300];
        for (int index = 0; index < mask.Length; index++)
        {
            pixels[index * 3] = (byte)(index % 256);
            pixels[index * 3 + 1] = 120;
            pixels[index * 3 + 2] = 230;
            if (splitColors)
            {
                pixels[index * 3] = index / 600 < 150 ? (byte)255 : (byte)0;
                pixels[index * 3 + 1] = 0;
                pixels[index * 3 + 2] = index / 600 < 150 ? (byte)0 : (byte)255;
            }
            mask[index] = index % 600 < 200 ? (byte)0 : index % 600 < 400 ? (byte)128 : (byte)255;
        }
        string imageDictionary = $"/Type /XObject /Subtype /Image /Width {sourceWidth} /Height {sourceHeight} /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /FlateDecode";
        byte[] imageBytes = Compress(pixels);
        string contents = pageContent ?? "q 120 0 0 60 50 50 cm /Im1 Do Q\nq 0 2 -2 0 190 130 cm /Fm1 Do Q\n" +
            "q 40 0 0 40 210 30 cm /Masked Do Q\nBT /F1 18 Tf 50 260 Td (Hello world) Tj ET\n";
        List<byte[]> objects =
        [
            Encoding.ASCII.GetBytes("<< /Type /Catalog /Pages 2 0 R >>"),
            Encoding.ASCII.GetBytes("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            Encoding.ASCII.GetBytes($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Rotate {rotation} " +
                (cropPage ? "/CropBox [25 25 275 275] " : "") +
                "/Resources << /XObject << /Im1 4 0 R /Fm1 7 0 R /Masked 8 0 R >> /Font << /F1 6 0 R >> >> /Contents 5 0 R >>"),
            StreamObject(imageDictionary, imageBytes),
            StreamObject("", Encoding.ASCII.GetBytes(contents)),
            Encoding.ASCII.GetBytes("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"),
            StreamObject("/Type /XObject /Subtype /Form /BBox [0 0 30 15] /Resources << /XObject << /Im1 4 0 R >> >>",
                Encoding.ASCII.GetBytes(formContent ?? "q 30 0 0 15 0 0 cm /Im1 Do Q\n")),
            StreamObject(imageDictionary + " /SMask 9 0 R", imageBytes),
            StreamObject("/Type /XObject /Subtype /Image /Width 600 /Height 300 /ColorSpace /DeviceGray /BitsPerComponent 8 /Filter /FlateDecode", Compress(mask)),
        ];
        if (pageCount > 1)
        {
            var pages = new List<string> { "3 0 R" };
            for (int index = 1; index < pageCount; index++)
            {
                pages.Add($"{objects.Count + 1} 0 R");
                objects.Add(objects[2]);
            }
            objects[1] = Encoding.ASCII.GetBytes($"<< /Type /Pages /Kids [{string.Join(" ", pages)}] /Count {pageCount} >>");
        }
        using var output = File.Create(path);
        void Text(string text) => output.Write(Encoding.ASCII.GetBytes(text));
        Text("%PDF-1.7\n");
        var offsets = new List<long>();
        for (int index = 0; index < objects.Count; index++)
        {
            offsets.Add(output.Position);
            Text($"{index + 1} 0 obj\n");
            output.Write(objects[index]);
            Text("\nendobj\n");
        }
        long crossReference = output.Position;
        Text($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (long offset in offsets) Text($"{offset:0000000000} 00000 n \n");
        Text($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{crossReference}\n%%EOF\n");
    }

    private static byte[] Compress(byte[] bytes)
    {
        using var output = new MemoryStream();
        using (var zip = new ZLibStream(output, CompressionLevel.Fastest, leaveOpen: true)) zip.Write(bytes);
        return output.ToArray();
    }

    private static byte[] StreamObject(string dictionary, byte[] bytes)
    {
        using var output = new MemoryStream();
        output.Write(Encoding.ASCII.GetBytes($"<< {dictionary} /Length {bytes.Length} >>\nstream\n"));
        output.Write(bytes);
        output.Write(Encoding.ASCII.GetBytes("\nendstream"));
        return output.ToArray();
    }
}
