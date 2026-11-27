using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Input;
using DictionaryApp.Core;

namespace DictionaryApp.Services
{
    public sealed class HotkeyBinding
    {
        public ModifierKeys Modifiers { get; set; }
        public Key Key { get; set; }

        [JsonIgnore]
        public bool IsEnabled => Key != Key.None && Modifiers != ModifierKeys.None;

        public HotkeyBinding Clone() => new() { Modifiers = Modifiers, Key = Key };

        public string FormatDisplay()
        {
            if (!IsEnabled)
            {
                return "Disabled";
            }

            var parts = new List<string>(4);
            if (Modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
            if (Modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
            if (Modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
            if (Modifiers.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
            parts.Add(FormatKeyName(Key));
            return string.Join(" + ", parts);
        }

        private static string FormatKeyName(Key key) => key switch
        {
            >= Key.D0 and <= Key.D9 => ((char)('0' + (key - Key.D0))).ToString(),
            Key.OemTilde => "`",
            Key.OemMinus => "-",
            Key.OemPlus => "=",
            Key.OemOpenBrackets => "[",
            Key.OemCloseBrackets => "]",
            Key.OemPipe => "\\",
            Key.OemSemicolon => ";",
            Key.OemQuotes => "'",
            Key.OemComma => ",",
            Key.OemPeriod => ".",
            Key.OemQuestion => "/",
            _ => key.ToString(),
        };
    }

    public sealed class AppConfig
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? CustomDatabasePath { get; set; }

        public HotkeyBinding ToggleHotkey { get; set; } = new()
        {
            Modifiers = ModifierKeys.Alt,
            Key = Key.D,
        };

        public HotkeyBinding SelectionHotkey { get; set; } = new()
        {
            Modifiers = ModifierKeys.Control | ModifierKeys.Alt,
            Key = Key.D,
        };
    }

    /// <summary>
    /// Persists settings.json strictly inside &lt;exe_dir&gt;\data using atomic temp-file replacement.
    /// </summary>
    public static class ConfigStore
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            Converters = { new JsonStringEnumConverter() },
        };

        private static AppConfig? _config;

        public static AppConfig Config => _config ??= Load();

        public static void Save()
        {
            if (!AppPaths.TryEnsureDirectories())
            {
                return;
            }

            try
            {
                string json = JsonSerializer.Serialize(Config, JsonOptions);
                File.WriteAllText(AppPaths.ConfigTempPath, json, Encoding.UTF8);
                File.Move(AppPaths.ConfigTempPath, AppPaths.ConfigPath, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Degrade gracefully when running from a write-protected directory.
            }
        }

        private static AppConfig Load()
        {
            if (!File.Exists(AppPaths.ConfigPath))
            {
                return new AppConfig();
            }

            try
            {
                var loaded = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(AppPaths.ConfigPath), JsonOptions)
                    ?? new AppConfig();
                if (AppPaths.IsDefaultDatabasePath(loaded.CustomDatabasePath))
                {
                    loaded.CustomDatabasePath = null;
                }

                loaded.ToggleHotkey ??= new HotkeyBinding { Modifiers = ModifierKeys.Alt, Key = Key.D };
                loaded.SelectionHotkey ??= new HotkeyBinding { Modifiers = ModifierKeys.Control | ModifierKeys.Alt, Key = Key.D };
                return loaded;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
            {
                BackupCorruptConfig();
                return new AppConfig();
            }
        }

        private static void BackupCorruptConfig()
        {
            try
            {
                string backupPath = Path.Combine(
                    AppPaths.DataDirectory,
                    $"settings.corrupt.{DateTime.Now:yyyyMMddHHmmss}.json");
                File.Move(AppPaths.ConfigPath, backupPath, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
