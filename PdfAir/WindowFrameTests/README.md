# Window Frame Regression Tests

Focused regression checks for the reader's maximized native client-area fix.
The project links the production WindowFrame, FullscreenWindowController,
CaptionButtons and AppSettings sources. It does not load PDFium, documents,
user settings or the reader's application startup.

## Run

Requires Windows, the .NET 10 SDK and an interactive desktop session. From the
repository root:

```powershell
dotnet run --project PdfAir/WindowFrameTests -c Release
```

The runner briefly displays an isolated window on every attached monitor using
Fluent, production caption hooks and full glass. It checks:

- Maximized client bounds stay inside the current monitor's work area.
- Restored windows are not constrained and retain their original bounds.
- Shrinking the window and double-clicking its native caption requests a full redraw when maximizing.
- WM_NCCALCSIZE preserves the WPF contract: WVR_REDRAW for nonzero wParam, zero otherwise.
- Minimize/maximize restores the bounded client area.
- Fullscreen bypasses the work-area constraint and covers the whole monitor.
- Leaving fullscreen restores maximized state and the original topmost state.
- Settings load from the configured file, using defaults for missing, unreadable
  or malformed files. These checks use temporary files, never user data.

PDF Air reads and writes settings only in `%LOCALAPPDATA%\PdfAir\settings.json`.

Results are written as JSON to standard output. Exit code 0 means success;
exit code 1 reports an exception on standard error. The test window is closed
on completion, including when an assertion fails.

The tests do not change taskbar settings or certify live scrolling smoothness.
Automatic taskbar reveal and the complete reader workflow still require manual
validation. The client-area constraint retains WindowChrome's WM_NCCALCSIZE
redraw semantics; passing these checks does not establish a specific GPU/driver
root cause.
