using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace PdfAir.Core;

public enum FileAssociationStatus
{
    NotRegistered,
    Registered,
    PathChanged,
}

/// <summary>
/// Per-user (HKCU) Windows file association for .pdf so PDF Air appears in Explorer's
/// "Open with" menu and Windows Settings -> Default apps without requiring admin rights.
/// </summary>
public static partial class FileAssociation
{
    private const string ProgId = "PdfAir.Document";
    private const string AppExeName = "PdfAir.exe";
    private const string AppDisplayName = "PDF Air";
    private const string AppDescription = "Fast, lightweight PDF viewer";

    private const string ProgIdKey = @"Software\Classes\" + ProgId;
    private const string OpenWithProgIdsKey = @"Software\Classes\.pdf\OpenWithProgids";
    private const string ApplicationsKey = @"Software\Classes\Applications\" + AppExeName;
    private const string CapabilitiesKey = @"Software\PdfAir\Capabilities";
    private const string RegisteredApplicationsKey = @"Software\RegisteredApplications";
    private const string DocIconResourceName = "PdfAir.PdfFileIcon.ico";

    private static readonly string DocIconPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PdfAir", "PdfFileIcon.ico");

    private const int SHCNE_ASSOCCHANGED = 0x08000000;
    private const uint SHCNF_IDLIST = 0x0000;

    public static string? CurrentExePath => Environment.ProcessPath;

    public static FileAssociationStatus GetStatus()
    {
        string? registered = GetRegisteredPath();
        if (string.IsNullOrWhiteSpace(registered))
            return FileAssociationStatus.NotRegistered;

        if (!HasOpenWithProgId())
            return FileAssociationStatus.NotRegistered;

        string? current = CurrentExePath;
        if (string.IsNullOrWhiteSpace(current))
            return FileAssociationStatus.PathChanged;

        return string.Equals(registered, current, StringComparison.OrdinalIgnoreCase) && IsDocIconUpToDate()
            ? FileAssociationStatus.Registered
            : FileAssociationStatus.PathChanged;
    }

    public static string? GetRegisteredPath()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(ProgIdKey + @"\shell\open\command");
            var command = key?.GetValue(null) as string;
            return ExtractExePath(command);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            return null;
        }
    }

    public static bool Register()
    {
        string? exePath = CurrentExePath;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            return false;

        string command = $"\"{exePath}\" \"%1\"";
        string appIcon = $"\"{exePath}\",0";
        string docIcon = EnsureDocIconExtracted() ? $"\"{DocIconPath}\",0" : appIcon;

        try
        {
            using (var progId = Registry.CurrentUser.CreateSubKey(ProgIdKey))
            {
                progId.SetValue(null, "PDF Document");
                progId.SetValue("FriendlyTypeName", "PDF Document");
            }
            using (var defaultIcon = Registry.CurrentUser.CreateSubKey(ProgIdKey + @"\DefaultIcon"))
            {
                defaultIcon.SetValue(null, docIcon);
            }
            using (var openKey = Registry.CurrentUser.CreateSubKey(ProgIdKey + @"\shell\open"))
            {
                openKey.SetValue("FriendlyAppName", AppDisplayName);
            }
            using (var openCommand = Registry.CurrentUser.CreateSubKey(ProgIdKey + @"\shell\open\command"))
            {
                openCommand.SetValue(null, command);
            }

            using (var openWith = Registry.CurrentUser.CreateSubKey(OpenWithProgIdsKey))
            {
                openWith.SetValue(ProgId, Array.Empty<byte>(), RegistryValueKind.None);
            }

            using (var appKey = Registry.CurrentUser.CreateSubKey(ApplicationsKey))
            {
                appKey.SetValue("FriendlyAppName", AppDisplayName);
            }
            using (var appIconKey = Registry.CurrentUser.CreateSubKey(ApplicationsKey + @"\DefaultIcon"))
            {
                appIconKey.SetValue(null, appIcon);
            }
            using (var supported = Registry.CurrentUser.CreateSubKey(ApplicationsKey + @"\SupportedTypes"))
            {
                supported.SetValue(".pdf", string.Empty);
            }
            using (var appCommand = Registry.CurrentUser.CreateSubKey(ApplicationsKey + @"\shell\open\command"))
            {
                appCommand.SetValue(null, command);
            }

            using (var caps = Registry.CurrentUser.CreateSubKey(CapabilitiesKey))
            {
                caps.SetValue("ApplicationName", AppDisplayName);
                caps.SetValue("ApplicationDescription", AppDescription);
            }
            using (var assoc = Registry.CurrentUser.CreateSubKey(CapabilitiesKey + @"\FileAssociations"))
            {
                assoc.SetValue(".pdf", ProgId);
            }
            using (var regApps = Registry.CurrentUser.CreateSubKey(RegisteredApplicationsKey))
            {
                regApps.SetValue("PdfAir", CapabilitiesKey);
            }

            NotifyShell();
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            return false;
        }
    }

    public static bool Unregister()
    {
        try
        {
            using (var openWith = Registry.CurrentUser.OpenSubKey(OpenWithProgIdsKey, writable: true))
            {
                openWith?.DeleteValue(ProgId, throwOnMissingValue: false);
            }

            Registry.CurrentUser.DeleteSubKeyTree(ProgIdKey, throwOnMissingSubKey: false);
            Registry.CurrentUser.DeleteSubKeyTree(ApplicationsKey, throwOnMissingSubKey: false);
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\PdfAir", throwOnMissingSubKey: false);

            using (var regApps = Registry.CurrentUser.OpenSubKey(RegisteredApplicationsKey, writable: true))
            {
                regApps?.DeleteValue("PdfAir", throwOnMissingValue: false);
            }

            TryDeleteDocIcon();
            NotifyShell();
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            return false;
        }
    }

    public static void OpenDefaultAppsSettings()
    {
        if (GetStatus() != FileAssociationStatus.Registered)
            Register();

        Process.Start(new ProcessStartInfo("ms-settings:defaultapps") { UseShellExecute = true });
    }

    private static bool IsDocIconUpToDate()
    {
        try
        {
            if (!File.Exists(DocIconPath)) return false;
            using var key = Registry.CurrentUser.OpenSubKey(ProgIdKey + @"\DefaultIcon");
            var value = key?.GetValue(null) as string;
            return string.Equals(value, $"\"{DocIconPath}\",0", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            return false;
        }
    }

    private static bool EnsureDocIconExtracted()
    {
        try
        {
            using var stream = typeof(FileAssociation).Assembly.GetManifestResourceStream(DocIconResourceName);
            if (stream == null) return false;

            string? dir = Path.GetDirectoryName(DocIconPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            string temp = DocIconPath + ".tmp";
            using (var file = File.Create(temp))
                stream.CopyTo(file);
            File.Move(temp, DocIconPath, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return File.Exists(DocIconPath);
        }
    }

    private static void TryDeleteDocIcon()
    {
        try
        {
            if (File.Exists(DocIconPath)) File.Delete(DocIconPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static bool HasOpenWithProgId()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(OpenWithProgIdsKey);
            return key?.GetValueNames().Any(n => string.Equals(n, ProgId, StringComparison.OrdinalIgnoreCase)) == true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            return false;
        }
    }

    private static string? ExtractExePath(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        string trimmed = command.Trim();
        if (trimmed.StartsWith('"'))
        {
            int end = trimmed.IndexOf('"', 1);
            return end > 1 ? trimmed[1..end] : null;
        }
        int space = trimmed.IndexOf(' ');
        return space > 0 ? trimmed[..space] : trimmed;
    }

    private static void NotifyShell() =>
        SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, IntPtr.Zero, IntPtr.Zero);

    [LibraryImport("shell32.dll")]
    private static partial void SHChangeNotify(int wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);
}
