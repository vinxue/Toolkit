# Image Selection and Preferences Regression Tests

Run on Windows with the .NET 10 SDK:

```powershell
dotnet run --project PdfAir/ImageSelectionTests -c Release
```

Run only the recent-files metadata and layout checks:

```powershell
dotnet run --project PdfAir/ImageSelectionTests -c Release -- --recent
```

Run only Preferences defaults, switch interaction and layout checks:

```powershell
dotnet run --project PdfAir/ImageSelectionTests -c Release -- --preferences
```

The runner references the production reader and PDFium, generates temporary PDF
fixtures, and exercises real document views in an isolated WPF application. The
reader is built to the test project's private output directory so a running PDF
Air instance does not need to be closed. The production App is never started.
The preferences checks briefly show an isolated, non-activating window and use
an injected save action instead of writing user settings.

Checks cover:

- Shared embedded PDF file icons, aligned NAME/PAGE/OPENED/SIZE headers and rows, full-row hit targets, and a 960-DIP maximum welcome width that adapts to the minimum window size in both themes.
- A 32-DIP square PDF icon selecting cached 32/40/48/64-pixel ICO frames for 100/125/150/200 percent scaling, with Recent captures rendered at the actual window DPI.
- Background file-size updates for normal, empty and missing files, with bounded concurrency and cancellation when the recent list is replaced or cleared.
- Selected-word and typed searches through both search boxes, with informational timings for full words and 6,000 common-prefix matches.
- Input replacing a query during result publication, without waiting for or retaining all old results.
- Batched search results preserving document order, the selected match and next/previous navigation, including the 10,000-result cap when searching from a later page.
- Existing PDF tabs preparing an exact-resolution viewport before replacing the old content, without changing reading position or navigation history.
- Rapid tab cycling, returning to the current tab, removing the pending tab, and releasing inactive page caches.
- Removing or reloading the displayed document while another tab is pending preserves the latest target rather than selecting a neighbor or the reloaded document.
- A blocked tab preparation falls back near its two-second deadline and restores pointer interaction; outline navigation retains its separate timeout.
- Render failure and both presentation and overall deadline expiry allowing entry to the latest requested tab, while obsolete requests never commit and timeout fallback preserves ongoing rendering.
- Pending switches blocking pointer interaction without putting the toolbar or menu into their disabled visual state, and restoring interaction on completion or cancellation.
- Resizing during tab preparation and a simulated DPI notification revalidating the target viewport before presentation.
- Fit-width cached tiles covering the full expanded viewport through repeated restore/expand cycles, including drawing before the parent's RenderSize updates.
- Original image dimensions and pixels, including nested, rotated Form objects.
- Transparent, partially transparent and opaque pixels from a soft mask.
- Lossless PNG encoding and decoding, including transparency.
- JPEG/BMP white-background compositing for transparent and semitransparent pixels, including RGB retained under PDF soft masks.
- Export dimensions/DPI and source pixels remaining unchanged, with premultiplied input handled correctly.
- Image bounds and rendered page pixels remaining unchanged after extraction.
- Extraction from pages with intrinsic rotation.
- Rotated image clipping at original pixel dimensions, including all page rotations and nonzero CropBox origins.
- Invisible images being excluded, with nonrectangular, parent Form and Form bounding-box clips respected by hit testing.
- Cheap metadata scans returning unchecked candidates, with masks generated only when a point needs validation.
- Shared pending visibility requests, cached visible/invisible results, and rejection of unverified direct selection.
- Older clicks and closed menus not committing delayed image selections.
- Closed menus suppressing delayed image-validation errors without suppressing active failures or canceling an already requested export.
- Oversized and invalid image operations reporting failures, while document closure remains silent.
- One shared default-zoom mapping, including recent-file initialization and unknown-value fallback.
- Mutually exclusive image and text selection, including image triple-clicks.
- Context menus choosing the clicked image while preserving selected-text and keyboard-menu operations.
- New-document defaults remaining separate from the current document until explicitly applied.
- Reloading retaining the current layout, zoom, rotation and hand tool without changing document defaults.
- Switching preferences categories resetting the content scroll position.
- User-sized preferences retaining their requested dimensions, with responsive content down to the declared minimum size and no horizontal text overflow.
- Native ToggleButton switches with independent 40x32-DIP hit targets and 40x20-DIP tracks; titles, descriptions, icons and row whitespace do not activate them.
- Consistent text alignment and switch insets, one save per toggle, and whole-row disabled feedback while keyboard focus remains on the switch.
- Space-key pressed feedback, native Toggle automation, rapid state reversal, pointer-over feedback, and disabled automation rejection in both on/off states.
- Independent animated transforms across multiple switch instances, including opposite states after category and theme changes.
- Switch motion policy honoring initial load, Windows client-area animation and high contrast, plus simulated high-contrast system-brush mapping without changing Windows settings.
- Light/dark switch captures at regular and minimum window widths, including a retained on-state while the cover option is disabled.
- Native maximize/minimize/restore covering the full monitor work area and preserving restored dimensions, without custom window sizing or permanent size caps.
- Welcome drop outlines and backgrounds using matching eight-DIP corner radii in both themes.
- Bookmark focus using the inherited Fluent focus template and theme brush, with its visible rectangle restricted to the header after expansion, width changes and parent/child focus transitions; item margins remain zero.
- Pending copy and save operations completing safely when their document closes.
- Pending reads being discarded when the view loads a different document.
- Already-rendered results being discarded when the view unloads before its UI continuation.

Results are printed as JSON; exit code 0 means success. These tests do not access
user settings, modify file associations, write to the clipboard, display save
dialogs, or send system mouse/keyboard input. They do not certify live clipboard
interoperability, native save-dialog interactions, or physical cross-monitor DPI transitions.

`scanBenchmarks` reports median warm-page scan times from three runs for 200 and
512 images plus 20,000 paths. Timing is informational, not a machine-dependent
pass/fail threshold. Registration commands are not executed by these tests.

`searchBenchmarks` separates native matching, selected-word search, typed-search
latency, common-prefix publication and input-dispatch gaps. Timings are diagnostic;
the cancellation and result-correctness assertions do not depend on machine speed.

`GetImagesAsync` returns bounding-box candidates, not confirmed visible images.
Call `GetVisibleImageAsync` or the view's `ImageAtPointAsync` before selection;
`SelectImage` rejects candidates whose visibility has not been verified.
The cached visibility mask has a maximum side of 128 pixels, so clip-edge hit
precision is approximate. Image processing is limited to 64 MiB of pixel data
and 16,384 pixels per side; this is not a cap on total process memory. Images below
the limit retain their source dimensions and full-resolution clipping. PNG retains
alpha; JPEG/BMP are composited onto white before encoding.
