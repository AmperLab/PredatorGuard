namespace PredatorGuard;

/// <summary>Вывод в консоль (с цветом) и, в режиме --watch, в файл %ProgramData%\PredatorGuard\PredatorGuard.log.</summary>
public static class Log
{
    private const long MaxFileSize = 1024 * 1024;
    private static readonly Lock Sync = new();
    private static string? _file;

    public static string LogDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PredatorGuard");

    public static void EnableFile()
    {
        try
        {
            Directory.CreateDirectory(LogDirectory);
            _file = Path.Combine(LogDirectory, "PredatorGuard.log");
        }
        catch
        {
            _file = null;
        }
    }

    public static void Line(string text = "") => Write(text, null, "    ");
    public static void Info(string text) => Write(text, null, "INFO");
    public static void Ok(string text) => Write(text, ConsoleColor.Green, " OK ");
    public static void Warn(string text) => Write(text, ConsoleColor.Yellow, "WARN");
    public static void Error(string text) => Write(text, ConsoleColor.Red, "FAIL");

    private static void Write(string text, ConsoleColor? color, string level)
    {
        lock (Sync)
        {
            try
            {
                var writer = level is "FAIL" ? Console.Error : Console.Out;
                if (color is { } c && !Console.IsOutputRedirected)
                {
                    Console.ForegroundColor = c;
                    writer.WriteLine(text);
                    Console.ResetColor();
                }
                else
                {
                    writer.WriteLine(text);
                }
            }
            catch
            {
                // нет консоли (задача планировщика под SYSTEM) — пишем только в файл
            }

            if (_file is null || text.Length == 0)
                return;

            try
            {
                var fi = new FileInfo(_file);
                if (fi.Exists && fi.Length > MaxFileSize)
                    File.Move(_file, _file + ".old", overwrite: true);
                File.AppendAllText(_file, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{level}] {text.Trim()}{Environment.NewLine}");
            }
            catch
            {
                // лог не критичен
            }
        }
    }
}
