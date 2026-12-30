using System.Text.Json;
using PredatorGuard.Shared;

namespace PredatorGuard;

/// <summary>
/// Настройки профилей, подсветки, вентиляторов, виджета — %ProgramData%\PredatorGuard\settings.json.
/// Пишет только демон (SYSTEM); приложение меняет их через IPC.
/// Если файла нет, он создаётся из флагов командной строки (--ac-profile, --dc-profile, --mode-key, …).
/// </summary>
public sealed class SettingsStore
{
    public static string FilePath =>
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PredatorGuard", "settings.json");

    private static readonly JsonSerializerOptions FileOptions = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };
    private readonly object _lock = new();

    public AppSettings Current { get; private set; }

    public SettingsStore(Options options)
    {
        AppSettings? loaded = null;
        try
        {
            if (File.Exists(FilePath))
                loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), FileOptions);
        }
        catch (Exception ex)
        {
            Log.Warn($"settings.json не прочитан ({ex.Message}) — создаю заново.");
        }

        bool isNew = loaded is null;
        loaded ??= Seed(options);
        loaded.Normalize();
        Current = loaded;

        if (isNew)
            Save(Current);
    }

    private static AppSettings Seed(Options options) => new()
    {
        AcProfile = options.AcThermal?.ToString(),
        DcProfile = options.DcThermal?.ToString(),
        ModeKeyEnabled = options.ModeKey,
        AllowTurbo = options.AllowTurbo,
        StartupRev = options.StartupRev,
    };

    public void Replace(AppSettings settings)
    {
        settings.Normalize();
        lock (_lock)
        {
            Current = settings;
            Save(settings);
        }
    }

    private static void Save(AppSettings settings)
    {
        try
        {
            string dir = System.IO.Path.GetDirectoryName(FilePath)!;
            Directory.CreateDirectory(dir);
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(settings, FileOptions));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Warn($"settings.json не сохранён: {ex.Message}");
        }
    }
}
