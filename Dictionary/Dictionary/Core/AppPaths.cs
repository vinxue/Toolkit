using System.Diagnostics;
using System.IO;

namespace DictionaryApp.Core
{
    /// <summary>
    /// Resolves portable app config/default files under &lt;exe_dir&gt;\data,
    /// while allowing the read-only stardict.db dictionary to reside anywhere on disk.
    /// </summary>
    public static class AppPaths
    {
        public const string DatabaseDownloadUrl = "https://github.com/skywind3000/ECDICT/releases";

        public static string DataDirectory { get; } = Path.Combine(AppContext.BaseDirectory, "data");

        public static string DatabasePath { get; } = Path.Combine(DataDirectory, "stardict.db");

        public static string ConfigPath { get; } = Path.Combine(DataDirectory, "settings.json");

        public static string ConfigTempPath { get; } = Path.Combine(DataDirectory, "settings.json.tmp");

        private static string LegacyTempDirectory { get; } = Path.Combine(DataDirectory, "temp");

        public static string ResolveDatabasePath(string? customPath) =>
            string.IsNullOrWhiteSpace(customPath) ? DatabasePath : customPath.Trim();

        public static bool IsDefaultDatabasePath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return true;
            }

            try
            {
                return string.Equals(
                    Path.GetFullPath(path.Trim()),
                    Path.GetFullPath(DatabasePath),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        public static bool TryEnsureDirectories()
        {
            try
            {
                Directory.CreateDirectory(DataDirectory);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        public static void CleanupTempFiles()
        {
            try
            {
                if (File.Exists(ConfigTempPath))
                {
                    File.Delete(ConfigTempPath);
                }

                if (Directory.Exists(LegacyTempDirectory))
                {
                    Directory.Delete(LegacyTempDirectory, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        public static void OpenDataFolder()
        {
            TryEnsureDirectories();
            TryLaunchShellTarget(DataDirectory);
        }

        public static void OpenDatabaseDownloadPage() =>
            TryLaunchShellTarget(DatabaseDownloadUrl);

        private static void TryLaunchShellTarget(string target)
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = target,
                    UseShellExecute = true,
                });
            }
            catch
            {
            }
        }
    }
}
