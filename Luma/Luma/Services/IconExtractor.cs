using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Luma.Models;

namespace Luma.Services;

public static class IconExtractor
{
    private const uint ShgfiIcon = 0x000000100;
    private const uint ShgfiLargeIcon = 0x000000000;
    private const uint ShgfiSysIconIndex = 0x000004000;
    private const uint ShgfiUseFileAttributes = 0x000000010;
    private const uint FileAttributeNormal = 0x00000080;

    private const int ShilExtraLarge = 0x2; // 48x48 high-DPI crisp icon
    private const int IldTransparent = 0x00000001;

    private static readonly Guid IidIImageList = new("46EB5926-582E-4017-9FDF-E8998DAA0950");
    private static readonly ConcurrentDictionary<string, ImageSource?> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static ImageSource? GetIcon(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return null;
        }

        string trimmed = AppItem.NormalizePath(rawPath);
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("ms-settings:", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return Cache.GetOrAdd(trimmed, ExtractInternal);
    }

    public static void Invalidate(string rawPath)
    {
        if (!string.IsNullOrWhiteSpace(rawPath))
        {
            Cache.TryRemove(AppItem.NormalizePath(rawPath), out _);
        }
    }

    private static ImageSource? ExtractInternal(string path)
    {
        string? resolved = ResolvePath(path);
        if (resolved is null)
        {
            return null;
        }

        // Prefer 48x48 ExtraLarge shell icon for crisp rendering on 150%/200% DPI screens.
        IntPtr hIcon = ExtractExtraLargeIcon(resolved);
        if (hIcon == IntPtr.Zero)
        {
            hIcon = ExtractStandardLargeIcon(resolved);
        }

        if (hIcon == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            BitmapSource source = Imaging.CreateBitmapSourceFromHIcon(
                hIcon,
                Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        catch
        {
            return null;
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static IntPtr ExtractExtraLargeIcon(string resolvedPath)
    {
        var shfi = new ShFileInfo();
        uint flags = ShgfiSysIconIndex;
        if (!File.Exists(resolvedPath) && !Directory.Exists(resolvedPath))
        {
            flags |= ShgfiUseFileAttributes;
        }

        IntPtr res = SHGetFileInfo(resolvedPath, FileAttributeNormal, ref shfi, (uint)Marshal.SizeOf<ShFileInfo>(), flags);
        if (res == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        Guid iid = IidIImageList;
        if (SHGetImageList(ShilExtraLarge, ref iid, out IImageList? imageList) != 0 || imageList is null)
        {
            return IntPtr.Zero;
        }

        try
        {
            int hr = imageList.GetIcon(shfi.iIcon, IldTransparent, out IntPtr hIcon);
            return hr == 0 ? hIcon : IntPtr.Zero;
        }
        finally
        {
            Marshal.ReleaseComObject(imageList);
        }
    }

    private static IntPtr ExtractStandardLargeIcon(string resolvedPath)
    {
        var shfi = new ShFileInfo();
        uint flags = ShgfiIcon | ShgfiLargeIcon;
        if (!File.Exists(resolvedPath) && !Directory.Exists(resolvedPath))
        {
            flags |= ShgfiUseFileAttributes;
        }

        IntPtr result = SHGetFileInfo(resolvedPath, FileAttributeNormal, ref shfi, (uint)Marshal.SizeOf<ShFileInfo>(), flags);
        return result != IntPtr.Zero ? shfi.hIcon : IntPtr.Zero;
    }

    private static string? ResolvePath(string path)
    {
        string expanded = Environment.ExpandEnvironmentVariables(path);
        if (File.Exists(expanded) || Directory.Exists(expanded))
        {
            return expanded;
        }

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv) && !expanded.Contains('\\') && !expanded.Contains('/'))
        {
            foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    string candidate = Path.Combine(dir.Trim(), expanded);
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
                catch (ArgumentException)
                {
                    // Skip invalid PATH entries.
                }
            }
        }

        return null;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileInfo
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    [ComImport]
    [Guid("46EB5926-582E-4017-9FDF-E8998DAA0950")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IImageList
    {
        int Add(IntPtr hbmImage, IntPtr hbmMask, ref int pi);
        int ReplaceIcon(int i, IntPtr hicon, ref int pi);
        int SetOverlayImage(int iImage, int iOverlay);
        int Replace(int i, IntPtr hbmImage, IntPtr hbmMask);
        int AddMasked(IntPtr hbmImage, int crMask, ref int pi);
        int Draw(IntPtr pimldp);
        int Remove(int i);
        int GetIcon(int i, int flags, out IntPtr picon);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(
        string pszPath,
        uint dwFileAttributes,
        ref ShFileInfo psfi,
        uint cbSizeFileInfo,
        uint uFlags);

    [DllImport("shell32.dll", EntryPoint = "#727")]
    private static extern int SHGetImageList(int iImageList, ref Guid riid, out IImageList? ppv);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
