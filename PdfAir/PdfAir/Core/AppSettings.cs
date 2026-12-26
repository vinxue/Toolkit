using System.IO;
using System.Text.Json;

namespace PdfAir.Core;

public sealed class RecentFileEntry
{
    public string Path { get; set; } = string.Empty;
    public int Page { get; set; }
    public string ZoomMode { get; set; } = "FitWidth";
    public double Zoom { get; set; } = 1;
    public DateTime LastOpened { get; set; }
}

public sealed class AppSettings
{
    private const int MaxRecentFiles = 15;

    private static readonly string Folder =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PdfAir");
    private static readonly string FilePath = Path.Combine(Folder, "settings.json");
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public List<RecentFileEntry> RecentFiles { get; set; } = [];

    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public double WindowWidth { get; set; } = 1200;
    public double WindowHeight { get; set; } = 820;
    public bool WindowMaximized { get; set; }

    public bool SidebarVisible { get; set; } = true;
    public double SidebarWidth { get; set; } = 210;
    public bool TwoPage { get; set; }
    public string Theme { get; set; } = "System";
    public bool CoverPage { get; set; }
    public bool Continuous { get; set; } = true;
    public string DefaultZoom { get; set; } = "FitWidth";
    public bool HandToolSelectsText { get; set; }

    public static AppSettings Current { get; private set; } = new();

    public (string ZoomMode, double Zoom) GetDefaultZoom() => DefaultZoom switch
    {
        "ActualSize" => ("Custom", 1),
        "FitPage" => ("FitPage", 1),
        _ => ("FitWidth", 1),
    };

    public static void Load() => LoadFrom(FilePath);

    internal static void LoadFrom(string filePath)
    {
        try
        {
            string json = File.ReadAllText(filePath);
            Current = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Current = new();
        }
    }

    public static void Save()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            var temp = FilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(Current, JsonOptions));
            File.Move(temp, FilePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public void AddRecent(string path)
    {
        int existing = RecentFiles.FindIndex(e => string.Equals(e.Path, path, StringComparison.OrdinalIgnoreCase));
        RecentFileEntry entry;
        if (existing >= 0)
        {
            entry = RecentFiles[existing];
            entry.Path = path;
            RecentFiles.RemoveAt(existing);
        }
        else
        {
            var zoom = GetDefaultZoom();
            entry = new RecentFileEntry
            {
                Path = path,
                ZoomMode = zoom.ZoomMode,
                Zoom = zoom.Zoom,
            };
        }
        entry.LastOpened = DateTime.UtcNow;
        RecentFiles.Insert(0, entry);
        if (RecentFiles.Count > MaxRecentFiles)
            RecentFiles.RemoveRange(MaxRecentFiles, RecentFiles.Count - MaxRecentFiles);
    }

    public void RemoveRecent(string path) =>
        RecentFiles.RemoveAll(e => string.Equals(e.Path, path, StringComparison.OrdinalIgnoreCase));

    public void ClearRecent() => RecentFiles.Clear();

    public RecentFileEntry? GetFileState(string path) =>
        RecentFiles.FirstOrDefault(e => string.Equals(e.Path, path, StringComparison.OrdinalIgnoreCase));

    public void SetFileState(string path, int page, string zoomMode, double zoom)
    {
        var entry = GetFileState(path);
        if (entry == null) return;
        entry.Page = page;
        entry.ZoomMode = zoomMode;
        entry.Zoom = zoom;
        entry.LastOpened = DateTime.UtcNow;
    }
}
