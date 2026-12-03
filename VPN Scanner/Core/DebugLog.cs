using System.IO;

namespace VpnScanner.Core;

public static class DebugLog
{
    private static readonly object Sync = new();
    public static string LogPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "VpnScanner", "Logs", "debug.log");

    public static void Write(string message)
    {
        try
        {
            lock (Sync)
            {
                var directory = Path.GetDirectoryName(LogPath);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                File.AppendAllText(LogPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // Logging must never crash the application.
        }
    }

    public static void WriteException(string context, Exception exception)
        => Write($"ERROR: {context}{Environment.NewLine}{exception}");
}
