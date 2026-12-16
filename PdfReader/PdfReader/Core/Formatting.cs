namespace PdfReader.Core;

internal static class Formatting
{
    public static string FileSize(long bytes, bool withExactBytes = false)
    {
        string[] units = ["bytes", "KB", "MB", "GB"];
        double size = bytes;
        int unit = 0;
        while (size >= 1024 && unit < units.Length - 1)
        {
            size /= 1024;
            unit++;
        }
        if (unit == 0) return $"{bytes:N0} bytes";
        return withExactBytes ? $"{size:0.#} {units[unit]} ({bytes:N0} bytes)" : $"{size:0.#} {units[unit]}";
    }
}
