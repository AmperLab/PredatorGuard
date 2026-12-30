using System.Diagnostics;
using System.Security.Cryptography.X509Certificates;
using PredatorGuard.Hardware;

namespace PredatorGuard;

/// <summary>
/// Самостоятельная установка/восстановление драйвера PawnIO — чтобы после переустановки Windows
/// (или если корневой узел Root\PawnIO пропал) не приходилось вручную искать и ставить его.
///
/// PawnIO — драйвер ядра (PawnIO.sys), а не DLL: инструкции rdmsr/wrmsr выполняются только в ring 0.
/// Наш процесс лишь открывает его устройство и загружает в него подписанный модуль IntelMSR.bin.
/// Поставить драйвер может только официальный установщик (создаёт PnP-узел Root\PawnIO и ставит пакет),
/// поэтому берём его с официального релиза, проверяем подпись и запускаем «PawnIO_setup.exe -install -silent».
///
/// Демон (SYSTEM) сам НИЧЕГО не скачивает: он может лишь запустить копию установщика, которую при
/// --install положили в Program Files (папка, доступная на запись только администраторам), и только после проверки подписи.
/// </summary>
public static class DriverSetup
{
    private const string InstallerUrl = "https://github.com/namazso/PawnIO.Setup/releases/latest/download/PawnIO_setup.exe";
    private const string InstallerName = "PawnIO_setup.exe";

    public static string CachedInstallerPath => Path.Combine(TaskInstaller.InstallDirectory, InstallerName);

    /// <summary>Есть ли рабочее устройство PawnIO (открывается и принимает модуль).</summary>
    public static bool DeviceAvailable()
    {
        try
        {
            using var msr = IntelMsr.Open();
            return true;
        }
        catch (PawnIoException ex) when (ex.Win32Error is 2 or 3)
        {
            return false;
        }
        catch (Exception)
        {
            // другая ошибка (нет прав, модуль и т.п.) — устройство при этом существует
            return true;
        }
    }

    /// <summary>--setup-driver / шаг --install: убедиться, что PawnIO установлен; при необходимости скачать и поставить.</summary>
    public static bool EnsureInstalled(bool cacheForDaemon)
    {
        if (DeviceAvailable())
        {
            Log.Ok("PawnIO: драйвер установлен и устройство доступно.");
        }
        else
        {
            Log.Warn("PawnIO: устройство не найдено — устанавливаю драйвер официальным установщиком.");

            string? installer = FindLocalInstaller() ?? Download();
            if (installer is null)
            {
                Log.Error("Не удалось получить установщик. Установите вручную: winget install namazso.PawnIO");
                return false;
            }

            if (!InstallFrom(installer))
                return false;
        }

        if (cacheForDaemon)
            CacheInstaller();

        return true;
    }

    /// <summary>Вызывается демоном: запустить только кэшированный установщик (без скачивания).</summary>
    public static bool RepairFromCache()
    {
        string path = CachedInstallerPath;
        if (!File.Exists(path))
        {
            Log.Warn($"Кэшированного установщика PawnIO нет ({path}). Выполните: PredatorGuard.exe --setup-driver");
            return false;
        }

        Log.Warn("PawnIO: устройство не появилось — пробую переустановить драйвер из кэшированного установщика.");
        return InstallFrom(path);
    }

    private static bool InstallFrom(string installer)
    {
        if (!VerifySignature(installer))
        {
            Log.Error("Подпись установщика не прошла проверку — не запускаю.");
            return false;
        }

        try
        {
            var psi = new ProcessStartInfo(installer, "-install -silent")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var process = Process.Start(psi);
            if (process is null)
            {
                Log.Error("Не удалось запустить установщик PawnIO.");
                return false;
            }

            if (!process.WaitForExit(180_000))
            {
                Log.Error("Установщик PawnIO не завершился за 3 минуты.");
                return false;
            }

            Log.Info($"PawnIO_setup.exe -install -silent: код {process.ExitCode} (0 и 3010 — успех)");
            if (process.ExitCode is not (0 or 3010))
                return false;
        }
        catch (Exception ex)
        {
            Log.Error($"Установка PawnIO: {ex.Message}");
            return false;
        }

        // Узел устройства появляется не мгновенно
        for (int i = 0; i < 15; i++)
        {
            if (DeviceAvailable())
            {
                Log.Ok("PawnIO: драйвер установлен, устройство доступно.");
                return true;
            }
            Thread.Sleep(1000);
        }

        Log.Warn("Установщик отработал, но устройство пока не видно (возможно, нужна перезагрузка).");
        return false;
    }

    private static string? FindLocalInstaller()
    {
        foreach (string dir in new[] { AppContext.BaseDirectory, TaskInstaller.InstallDirectory })
        {
            string candidate = Path.Combine(dir, InstallerName);
            if (File.Exists(candidate))
                return candidate;
        }
        return null;
    }

    private static string? Download()
    {
        string target = Path.Combine(Path.GetTempPath(), $"PawnIO_setup-{Guid.NewGuid():N}.exe");
        try
        {
            Log.Info($"Скачиваю установщик PawnIO: {InstallerUrl}");
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
            using var response = http.GetAsync(InstallerUrl, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult();
            response.EnsureSuccessStatusCode();
            using (var input = response.Content.ReadAsStream())
            using (var output = File.Create(target))
                input.CopyTo(output);
            return target;
        }
        catch (Exception ex)
        {
            Log.Warn($"Скачивание не удалось: {ex.Message}");
            try { File.Delete(target); } catch { /* ignore */ }
            return null;
        }
    }

    /// <summary>Положить установщик рядом с установленным демоном (папка только для админов), чтобы ремонт работал без сети.</summary>
    private static void CacheInstaller()
    {
        try
        {
            if (File.Exists(CachedInstallerPath))
                return;

            string? source = FindLocalInstaller() ?? Download();
            if (source is null)
            {
                Log.Warn("Копию установщика для авторемонта сохранить не удалось (нет сети?). Выполните --setup-driver позже.");
                return;
            }
            if (!VerifySignature(source))
            {
                Log.Warn("Подпись установщика не прошла проверку — в кэш не кладу.");
                return;
            }

            Directory.CreateDirectory(TaskInstaller.InstallDirectory);
            File.Copy(source, CachedInstallerPath, overwrite: true);
            Log.Ok($"Установщик PawnIO сохранён для авторемонта: {CachedInstallerPath}");
        }
        catch (Exception ex)
        {
            Log.Warn($"Кэш установщика: {ex.Message}");
        }
    }

    /// <summary>Подпись Authenticode: цепочка должна быть доверенной, а подписант — namazso/PawnIO.</summary>
    private static bool VerifySignature(string path)
    {
        try
        {
            var cert = new X509Certificate2(X509Certificate.CreateFromSignedFile(path));
            using var chain = new X509Chain();
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            bool trusted = chain.Build(cert);
            bool nameOk = cert.Subject.Contains("namazso", StringComparison.OrdinalIgnoreCase)
                          || cert.Subject.Contains("PawnIO", StringComparison.OrdinalIgnoreCase);

            Log.Info($"Подпись установщика: {cert.Subject}; цепочка {(trusted ? "доверенная" : "НЕдоверенная")}");
            return trusted && nameOk;
        }
        catch (Exception ex)
        {
            Log.Warn($"Проверка подписи: {ex.Message}");
            return false;
        }
    }
}
