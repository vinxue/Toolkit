using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using Luma.Models;

namespace Luma.Services;

public static class AppLauncherService
{
    public static bool TryLaunch(AppItem item, bool asAdmin, out string? error)
    {
        error = null;
        string target = Environment.ExpandEnvironmentVariables(AppItem.NormalizePath(item.Path));
        if (string.IsNullOrWhiteSpace(target))
        {
            error = "Application path is empty.";
            return false;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = target,
                Arguments = item.Arguments,
                UseShellExecute = true
            };

            if (File.Exists(target))
            {
                psi.WorkingDirectory = Path.GetDirectoryName(target) ?? string.Empty;
            }

            if (asAdmin)
            {
                psi.Verb = "runas";
            }

            Process.Start(psi);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static void OpenLocation(AppItem item)
    {
        string target = Environment.ExpandEnvironmentVariables(AppItem.NormalizePath(item.Path));
        string? arguments = File.Exists(target) ? $"/select,\"{target}\""
            : Directory.Exists(target) ? $"\"{target}\""
            : null;
        if (arguments is null)
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = arguments, UseShellExecute = true });
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            Trace.TraceWarning("Luma could not open {0}: {1}", target, error.Message);
        }
    }
}
