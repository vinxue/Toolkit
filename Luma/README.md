# Luma

A lightweight Windows app launcher built with .NET 10 and WPF.

## Features & Usage

- **Toggle**: Press `Ctrl+Alt+Space` or click the system tray icon to show or hide Luma.
- **Add items**: Add applications, files, folders, commands, or URLs — or drag and drop files directly onto the window.
- **Search & Launch**: Type to filter in list view (ranked by exact/prefix name, aliases, substrings, and target filenames; use `\`, `/`, or `:` to match paths). Press `Enter` to launch, or `Ctrl+Shift+Enter` to run as administrator.
- **Organize**: Drag tiles in grid view to reorder. Removing an item offers a 10-second **Undo** banner.
- **Window**: Drag empty areas of the header or content area to move. Closing hides Luma to the tray; use the tray menu to exit. Follows Windows light/dark themes with Acrylic backdrop (opaque in High Contrast).

## Data

App entries are stored in `%LOCALAPPDATA%\Luma\settings.json` (automatically migrating from legacy `apps.json` on first load if present). Corrupted files are backed up to a `.bak` file rather than overwritten.

## Build & Test

From the repository root (requires Windows, .NET 10 SDK, and an interactive desktop session):

```powershell
dotnet build Luma/Luma/Luma.csproj -c Release
dotnet run --project Luma/Tests/Luma.Tests.csproj -c Release
```
