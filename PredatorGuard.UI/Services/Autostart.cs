using System;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace PredatorGuard.UI.Services;

/// <summary>
/// Автозапуск агента (трей + кнопка Predator + уведомления + виджет) при входе пользователя.
/// Делается заданием планировщика с автоперезапуском при сбое: если агент упал, он поднимется снова через минуту.
/// Права администратора не нужны (задание от имени текущего пользователя).
/// </summary>
public static class Autostart
{
    private const string TaskName = "PredatorGuard UI Agent";
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "PredatorGuard.UI";
    private const string AppKey = @"Software\PredatorGuard\UI";

    private const string DisabledValue = "AutostartDisabled";

    public static bool IsEnabled() =>
        !IsDisabledByUser() && (RunSchtasks($"/Query /TN \"{TaskName}\"") == 0 || ReadRunKey() is not null);

    /// <summary>
    /// Вызывается при каждом запуске агента: без работающего агента кнопка Predator не действует, поэтому
    /// пропавший или указывающий на старый путь автозапуск создаётся заново (если пользователь сам его не выключил).
    /// </summary>
    public static void Ensure()
    {
        try
        {
            if (IsDisabledByUser())
                return;

            string exe = Environment.ProcessPath ?? "";
            if (exe.Length == 0)
                return;

            bool taskOk = RunSchtasks($"/Query /TN \"{TaskName}\" /XML", out string xml) == 0
                          && xml.Contains($"<Command>{Escape(exe)}</Command>", StringComparison.OrdinalIgnoreCase)
                          && !xml.Contains("<Enabled>false</Enabled>", StringComparison.OrdinalIgnoreCase);
            bool runKeyOk = string.Equals(ReadRunKey(), RunKeyCommand(exe), StringComparison.OrdinalIgnoreCase);

            if (!taskOk && !runKeyOk)
                Set(true);
        }
        catch (Exception ex)
        {
            UiLog.Error("Autostart.Ensure", ex);
        }
    }

    public static void Set(bool enabled)
    {
        try
        {
            using (var app = Registry.CurrentUser.CreateSubKey(AppKey))
                app.SetValue(DisabledValue, enabled ? 0 : 1);

            RemoveRunKey();

            if (!enabled)
            {
                RunSchtasks($"/Delete /TN \"{TaskName}\" /F");
                return;
            }

            string exe = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? "";
            if (exe.Length == 0)
                return;

            string user = WindowsIdentity.GetCurrent().Name;
            string xml = BuildTaskXml(Escape(user), Escape(exe));
            string file = Path.Combine(Path.GetTempPath(), $"PredatorGuardUI-{Guid.NewGuid():N}.xml");
            File.WriteAllText(file, xml, Encoding.Unicode);
            try
            {
                if (RunSchtasks($"/Create /TN \"{TaskName}\" /XML \"{file}\" /F") != 0)
                {
                    UiLog.Info("schtasks /Create не удался — включаю автозапуск через ключ Run.");
                    using var run = Registry.CurrentUser.CreateSubKey(RunKeyPath);
                    run.SetValue(RunValue, RunKeyCommand(exe));
                }
            }
            finally
            {
                try { File.Delete(file); } catch { /* ignore */ }
            }
        }
        catch (Exception ex)
        {
            UiLog.Error("Autostart.Set", ex);
        }
    }

    private static string Escape(string text) =>
        text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    private static string BuildTaskXml(string user, string exe) => $"""
        <?xml version="1.0" encoding="UTF-16"?>
        <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
          <RegistrationInfo>
            <Description>PredatorGuard: трей, кнопка Predator, уведомления и виджет</Description>
          </RegistrationInfo>
          <Triggers>
            <LogonTrigger>
              <Enabled>true</Enabled>
              <UserId>{user}</UserId>
              <Delay>PT5S</Delay>
            </LogonTrigger>
          </Triggers>
          <Principals>
            <Principal id="Author">
              <UserId>{user}</UserId>
              <LogonType>InteractiveToken</LogonType>
              <RunLevel>LeastPrivilege</RunLevel>
            </Principal>
          </Principals>
          <Settings>
            <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
            <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
            <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
            <AllowHardTerminate>true</AllowHardTerminate>
            <StartWhenAvailable>true</StartWhenAvailable>
            <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
            <RestartOnFailure>
              <Interval>PT1M</Interval>
              <Count>99</Count>
            </RestartOnFailure>
            <Enabled>true</Enabled>
          </Settings>
          <Actions Context="Author">
            <Exec>
              <Command>{exe}</Command>
              <Arguments>--agent</Arguments>
            </Exec>
          </Actions>
        </Task>
        """;

    private static bool IsDisabledByUser()
    {
        using var key = Registry.CurrentUser.OpenSubKey(AppKey);
        return key?.GetValue(DisabledValue) is 1;
    }

    private static string RunKeyCommand(string exe) => $"\"{exe}\" --agent";

    private static string? ReadRunKey()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
        return key?.GetValue(RunValue) as string;
    }

    private static void RemoveRunKey()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            key?.DeleteValue(RunValue, throwOnMissingValue: false);
        }
        catch
        {
            // ключа нет
        }
    }

    private static int RunSchtasks(string arguments) => RunSchtasks(arguments, out _);

    private static int RunSchtasks(string arguments, out string output)
    {
        output = "";
        try
        {
            var psi = new ProcessStartInfo("schtasks.exe", arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var process = Process.Start(psi);
            if (process is null)
                return -1;
            // читаем оба потока, иначе на длинном выводе (/XML) процесс зависнет на заполненном буфере
            var stdout = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(15000))
                return -1;
            output = stdout.GetAwaiter().GetResult();
            return process.ExitCode;
        }
        catch
        {
            return -1;
        }
    }
}
