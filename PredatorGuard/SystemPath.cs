using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace PredatorGuard;

/// <summary>Добавление/удаление папки в системном PATH (HKLM) без раскрытия %SystemRoot% и т.п.</summary>
public static partial class SystemPath
{
    private const string KeyPath = @"SYSTEM\CurrentControlSet\Control\Session Manager\Environment";

    /// <returns>true, если PATH изменён</returns>
    public static bool Add(string dir) => Update(dir, add: true);

    /// <returns>true, если PATH изменён</returns>
    public static bool Remove(string dir) => Update(dir, add: false);

    private static bool Update(string dir, bool add)
    {
        using var key = Registry.LocalMachine.OpenSubKey(KeyPath, writable: true)
            ?? throw new InvalidOperationException("Не найден ключ реестра Environment");

        string current = key.GetValue("Path", "", RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";
        var parts = current.Split(';', StringSplitOptions.RemoveEmptyEntries).ToList();

        static string Norm(string p) => Environment.ExpandEnvironmentVariables(p).Trim().TrimEnd('\\');
        string target = Norm(dir);
        bool Same(string p) => string.Equals(Norm(p), target, StringComparison.OrdinalIgnoreCase);

        bool present = parts.Any(Same);
        if (add == present)
            return false;

        if (add) parts.Add(dir);
        else parts.RemoveAll(Same);

        key.SetValue("Path", string.Join(';', parts), RegistryValueKind.ExpandString);

        // Сообщить Explorer'у и терминалам, что окружение изменилось
        SendMessageTimeout(new IntPtr(0xFFFF), 0x001A /*WM_SETTINGCHANGE*/, IntPtr.Zero,
            "Environment", 0x0002 /*SMTO_ABORTIFHUNG*/, 5000, out _);
        return true;
    }

    [LibraryImport("user32.dll", EntryPoint = "SendMessageTimeoutW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, string lParam,
        uint flags, uint timeout, out IntPtr result);
}