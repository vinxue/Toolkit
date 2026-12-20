using System.IO;
using System.Text.Json;
using Luma.Models;

namespace Luma.Services;

public sealed class AppStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private string? _writeBlockReason;

    public string StoreFilePath { get; }
    public string? LoadWarning { get; private set; }

    public AppStore(string? storeFilePath = null)
    {
        StoreFilePath = storeFilePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Luma", "settings.json");
    }

    public List<AppItem> Load()
    {
        LoadWarning = null;
        _writeBlockReason = null;
        string sourcePath = StoreFilePath;
        try
        {
            string json;
            try
            {
                json = File.ReadAllText(sourcePath);
            }
            catch (FileNotFoundException) when (string.Equals(Path.GetFileName(StoreFilePath), "settings.json", StringComparison.OrdinalIgnoreCase))
            {
                sourcePath = Path.Combine(Path.GetDirectoryName(StoreFilePath) ?? string.Empty, "apps.json");
                json = File.ReadAllText(sourcePath);
            }

            var items = JsonSerializer.Deserialize<List<AppItem?>>(json, JsonOptions)
                ?? throw new JsonException("The app list must be a JSON array.");
            var validItems = new List<AppItem>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            bool repaired = false;
            foreach (AppItem? item in items)
            {
                if (item is null || string.IsNullOrWhiteSpace(item.Name) || string.IsNullOrWhiteSpace(item.Path))
                {
                    repaired = true;
                    continue;
                }

                if (item.Aliases is null || item.Arguments is null || item.LaunchCount < 0)
                {
                    item.Aliases ??= string.Empty;
                    item.Arguments ??= string.Empty;
                    item.LaunchCount = Math.Max(0, item.LaunchCount);
                    repaired = true;
                }

                if (string.IsNullOrWhiteSpace(item.Id) || !ids.Add(item.Id))
                {
                    item.Id = Guid.NewGuid().ToString("N");
                    ids.Add(item.Id);
                    repaired = true;
                }

                validItems.Add(item);
            }

            if (repaired)
            {
                LoadWarning = PreserveOriginal(sourcePath, "Invalid app entries were skipped or repaired.", out _writeBlockReason);
            }

            return validItems;
        }
        catch (FileNotFoundException)
        {
            return CreateDefaultApps();
        }
        catch (DirectoryNotFoundException)
        {
            return CreateDefaultApps();
        }
        catch (JsonException)
        {
            LoadWarning = PreserveOriginal(sourcePath, "The app list is damaged. Starter apps are shown temporarily.", out _writeBlockReason);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _writeBlockReason = $"The original app list could not be read. Fix access to {sourcePath} and restart Luma before saving. {error.Message}";
            LoadWarning = _writeBlockReason;
        }

        return CreateDefaultApps();
    }

    private static string PreserveOriginal(string filePath, string message, out string? writeBlockReason)
    {
        writeBlockReason = null;
        string backupPath = $"{filePath}.{DateTime.UtcNow:yyyyMMddHHmmssfff}.{Guid.NewGuid():N}.bak";
        try
        {
            File.Copy(filePath, backupPath);
            return $"{message} Original saved to {backupPath}";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            writeBlockReason = $"The original file could not be backed up. Fix access to {filePath} and restart Luma before saving. {error.Message}";
            return $"{message} {writeBlockReason}";
        }
    }

    public void Save(IEnumerable<AppItem> items)
    {
        if (_writeBlockReason is not null)
        {
            throw new IOException(_writeBlockReason);
        }

        WriteJson(StoreFilePath, items);
    }

    private static void WriteJson<T>(string filePath, T value)
    {
        string tempPath = filePath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            string? dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string json = JsonSerializer.Serialize(value, JsonOptions);
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, filePath, overwrite: true);
        }
        finally
        {
            try
            {
                File.Delete(tempPath);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static List<AppItem> CreateDefaultApps()
    {
        string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string sysDir = Environment.GetFolderPath(Environment.SpecialFolder.System);

        return
        [
            new AppItem
            {
                Name = "Explorer",
                Path = Path.Combine(winDir, "explorer.exe"),
                Aliases = "files folder dir"
            },
            new AppItem
            {
                Name = "Terminal",
                Path = "wt.exe",
                Aliases = "wt cmd powershell shell"
            },
            new AppItem
            {
                Name = "Notepad",
                Path = Path.Combine(sysDir, "notepad.exe"),
                Aliases = "txt note editor"
            },
            new AppItem
            {
                Name = "Settings",
                Path = "ms-settings:",
                Aliases = "config system control"
            }
        ];
    }
}
