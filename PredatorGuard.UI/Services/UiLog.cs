using System;
using System.IO;

namespace PredatorGuard.UI.Services;

/// <summary>Журнал приложения: %LocalAppData%\PredatorGuard\ui.log (ошибки и необработанные исключения).</summary>
public static class UiLog
{
    private static readonly object Sync = new();

    public static string FilePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PredatorGuard", "ui.log");

    public static void Info(string message) => Write("INFO ", message);

    public static void Error(string where, Exception ex) => Write("ERROR", $"{where}: {ex}");

    private static void Write(string level, string message)
    {
        try
        {
            lock (Sync)
            {
                string path = FilePath;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);

                var info = new FileInfo(path);
                if (info.Exists && info.Length > 512 * 1024)
                    File.Delete(path);

                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{level}] {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // журнал не должен ронять приложение
        }
    }
}
