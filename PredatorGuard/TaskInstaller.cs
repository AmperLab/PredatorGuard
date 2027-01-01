using System.Diagnostics;
using System.Security;
using System.Text;

namespace PredatorGuard;

/// <summary>
/// Автозапуск через Планировщик заданий (SYSTEM, при загрузке) — без ThrottleStop и без ручного запуска.
///
/// Отличия от команды schtasks из оригинального README:
///  • задание создаётся из XML: «/sc onstart» по умолчанию НЕ запускается от батареи
///    и убивается через 72 часа — здесь это отключено;
///  • exe копируется в %ProgramFiles%\PredatorGuard: задание от SYSTEM не должно запускать
///    файл из папки, куда может писать обычный пользователь (иначе это повышение привилегий).
/// </summary>
public static class TaskInstaller
{
    public const string TaskName = "PredatorGuard";

    public static string InstallDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PredatorGuard");

    public static int Install(string watchArguments)
    {
        string? sourceExe = Environment.ProcessPath;
        if (sourceExe is null)
        {
            Log.Error("Не удалось определить путь к exe.");
            return 1;
        }

        // Single-file publish: Assembly.Location пустой. Обычная сборка из bin\Debug тянет за собой
        // кучу DLL — копировать её в Program Files смысла нет.
        bool singleFile = !File.Exists(Path.Combine(AppContext.BaseDirectory, "PredatorGuard.dll"));
        string sourceDir = Path.GetDirectoryName(sourceExe)!;
        bool alreadyInPlace = PathEquals(sourceDir, InstallDirectory);

        if (!singleFile && !alreadyInPlace)
        {
            Log.Error("Установка делается из опубликованного single-file exe.");
            Log.Error("Visual Studio: ПКМ по проекту → Publish → FolderProfile (результат в bin\\publish\\),");
            Log.Error("или: dotnet publish -c Release");
            return 1;
        }

        // Остановить работающий экземпляр, чтобы exe не был занят
        RunSchtasks($"/End /TN \"{TaskName}\"", quiet: true);

        string targetExe = Path.Combine(InstallDirectory, "PredatorGuard.exe");
        if (!alreadyInPlace)
        {
            try
            {
                Directory.CreateDirectory(InstallDirectory);
                CopyWithRetry(sourceExe, targetExe);

                string module = Path.Combine(sourceDir, "IntelMSR.bin");
                string targetModule = Path.Combine(InstallDirectory, "IntelMSR.bin");
                if (File.Exists(module))
                    CopyWithRetry(module, targetModule);
                else if (File.Exists(targetModule))
                    File.Delete(targetModule); // старый внешний модуль не должен перекрывать вшитый
            }
            catch (Exception ex)
            {
                Log.Error($"Копирование в {InstallDirectory}: {ex.Message}");
                return 1;
            }
            Log.Ok($"Скопировано в {InstallDirectory}");
        }
        else
        {
            targetExe = sourceExe;
        }

        string xmlPath = Path.Combine(Path.GetTempPath(), $"PredatorGuard-{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(xmlPath, BuildTaskXml(targetExe, watchArguments), Encoding.Unicode);
            if (RunSchtasks($"/Create /TN \"{TaskName}\" /XML \"{xmlPath}\" /F") != 0)
                return 1;
        }
        finally
        {
            try { File.Delete(xmlPath); } catch { /* ignore */ }
        }

        Log.Ok($"Задание «{TaskName}» создано: при загрузке, от SYSTEM, без ограничений по батарее/времени.");
        Log.Line($"  Команда: \"{targetExe}\" {watchArguments}");

        try
        {
            string dir = Path.GetDirectoryName(targetExe)!;
            if (SystemPath.Add(dir))
                Log.Ok($"Папка добавлена в системный PATH: {dir} (откройте новое окно терминала)");
        }
        catch (Exception ex)
        {
            Log.Warn($"PATH не изменён: {ex.Message}");
        }

        if (RunSchtasks($"/Run /TN \"{TaskName}\"") == 0)
            Log.Ok("Задание запущено. Лог: " + Path.Combine(Log.LogDirectory, "PredatorGuard.log"));

        return 0;
    }

    public static void StopTask() => RunSchtasks($"/End /TN \"{TaskName}\"", quiet: true);

    public static void StartTask()
    {
        if (RunSchtasks($"/Run /TN \"{TaskName}\"") == 0)
            Log.Ok("Демон снова запущен.");
    }

    public static int Uninstall()
    {
        RunSchtasks($"/End /TN \"{TaskName}\"", quiet: true);
        int rc = RunSchtasks($"/Delete /TN \"{TaskName}\" /F");
        if (rc == 0)
        {
            Log.Ok($"Задание «{TaskName}» удалено.");
            try
            {
                if (SystemPath.Remove(InstallDirectory))
                    Log.Ok($"Папка удалена из системного PATH: {InstallDirectory}");
            }
            catch (Exception ex)
            {
                Log.Warn($"PATH не изменён: {ex.Message}");
            }
            Log.Line($"  Файлы остались в {InstallDirectory} — удалите вручную при желании.");
            Log.Line("  Блокировка MSR 0x610 снимется после перезагрузки.");
            Log.Line("  Вернуть стандартную схему питания: PredatorGuard.exe --restore-plan");
        }
        return rc == 0 ? 0 : 1;
    }

    private static string BuildTaskXml(string exe, string arguments)
    {
        string e(string s) => SecurityElement.Escape(s) ?? "";
        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Description>PredatorGuard: PL1/PL2 + LOCK MSR 0x610 (PawnIO), Speed Shift через схему питания. Следит за сбросом блокировки после сна/гибернации.</Description>
              </RegistrationInfo>
              <Triggers>
                <BootTrigger>
                  <Enabled>true</Enabled>
                  <Delay>PT10S</Delay>
                </BootTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>S-1-5-18</UserId>
                  <RunLevel>HighestAvailable</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>true</AllowHardTerminate>
                <StartWhenAvailable>true</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <IdleSettings>
                  <StopOnIdleEnd>false</StopOnIdleEnd>
                  <RestartOnIdle>false</RestartOnIdle>
                </IdleSettings>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>false</Hidden>
                <RunOnlyIfIdle>false</RunOnlyIfIdle>
                <WakeToRun>false</WakeToRun>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>5</Priority>
                <RestartOnFailure>
                  <Interval>PT1M</Interval>
                  <Count>5</Count>
                </RestartOnFailure>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{e(exe)}</Command>
                  <Arguments>{e(arguments)}</Arguments>
                  <WorkingDirectory>{e(Path.GetDirectoryName(exe)!)}</WorkingDirectory>
                </Exec>
              </Actions>
            </Task>
            """;
    }

    private static int RunSchtasks(string arguments, bool quiet = false)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"), arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var p = Process.Start(psi)!;
        string stdout = p.StandardOutput.ReadToEnd();
        string stderr = p.StandardError.ReadToEnd();
        p.WaitForExit();

        if (p.ExitCode != 0 && !quiet)
            Log.Error($"schtasks {arguments.Split(' ')[0]}: {(stderr + stdout).Trim()}");
        return p.ExitCode;
    }

    private static void CopyWithRetry(string source, string target)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                File.Copy(source, target, overwrite: true);
                return;
            }
            catch (IOException) when (attempt < 10)
            {
                Thread.Sleep(500); // ждём завершения остановленного экземпляра
            }
        }
    }

    private static bool PathEquals(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
}
