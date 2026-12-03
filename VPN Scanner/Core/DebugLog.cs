using System.IO;

namespace VpnScanner.Core;

public static class DebugLog
{
    private static readonly object Sync = new();
    public static string LogDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "VpnScanner", "Logs");
    public static string LogPath { get; } = Path.Combine(LogDirectory, "debug.log");

    public static void Write(string message)
    {
        try
        {
            lock (Sync)
            {
                Directory.CreateDirectory(LogDirectory);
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

    public static string ReadAll()
    {
        try
        {
            lock (Sync)
            {
                if (!File.Exists(LogPath)) return "No diagnostic log entries recorded yet.";
                return File.ReadAllText(LogPath);
            }
        }
        catch (Exception ex)
        {
            return $"Unable to read log file ({LogPath}): {ex.Message}";
        }
    }

    public static void Clear()
    {
        try
        {
            lock (Sync)
            {
                if (File.Exists(LogPath)) File.WriteAllText(LogPath, string.Empty);
            }
        }
        catch { }
    }
}
