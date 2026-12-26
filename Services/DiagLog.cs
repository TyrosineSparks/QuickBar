using System.IO;

namespace QuickBar.Services;

internal static class DiagLog
{
    private const long MaxLogBytes = 512 * 1024;
    private static readonly object Sync = new();
    private static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "QuickBar",
        "quickbar.log");

    public static string LogFilePath => LogPath;

    public static void Info(string message)
    {
        try
        {
            lock (Sync)
            {
                string? dir = Path.GetDirectoryName(LogPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var info = new FileInfo(LogPath);
                if (info.Exists && info.Length > MaxLogBytes)
                {
                    File.WriteAllText(LogPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [ROTATE] Log cleared\r\n");
                }

                File.AppendAllText(LogPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}\r\n");
            }
        }
        catch
        {
            // Never allow logging failures to disrupt runtime behavior.
        }
    }
}
