using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using PredatorGuard.Native;

namespace PredatorGuard.Hardware;

public sealed class PawnIoException(string message, int win32Error = 0) : Exception(message)
{
    public int Win32Error { get; } = win32Error;
}

/// <summary>
/// Клиент драйвера PawnIO (https://pawnio.eu) — замена WinRing0.
///
/// Отличие от WinRing0: драйвер подписан, совместим с HVCI/Memory Integrity и НЕ даёт
/// произвольный доступ к железу. Он исполняет только подписанные модули (Pawn-байткод),
/// а модуль сам решает, что разрешено. Модуль IntelMSR разрешает писать лишь несколько MSR
/// (в т.ч. 0x610 PKG_POWER_LIMIT), так что чужой процесс не сможет использовать драйвер
/// как «ключ от ядра», как это было с WinRing0.
///
/// Работаем напрямую через DeviceIoControl — PawnIOLib.dll не нужна.
/// Протокол: PawnIO/include/pawnio_um.h и PawnIOLib/PawnIOLib.cpp.
/// </summary>
public sealed class PawnIoModule : IDisposable
{
    private const string DevicePath = @"\\?\GLOBALROOT\Device\PawnIO";
    private const uint DeviceType = 41394;
    private const int FnNameLength = 32;

    // CTL_CODE(DeviceType, Function, METHOD_BUFFERED (0), FILE_ANY_ACCESS (0))
    private static uint CtlCode(uint function) => (DeviceType << 16) | (function << 2);
    private static readonly uint IoctlLoadBinary = CtlCode(0x821);
    private static readonly uint IoctlExecuteFn = CtlCode(0x841);

    private readonly SafeFileHandle _handle;
    private readonly Lock _sync = new();

    private PawnIoModule(SafeFileHandle handle) => _handle = handle;

    /// <summary>Версия установленного PawnIO из реестра (null — не установлен).</summary>
    public static Version? InstalledVersion
    {
        get
        {
            try
            {
                using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var key = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO");
                return Version.TryParse(key?.GetValue("DisplayVersion") as string, out var v) ? v : null;
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>Открыть драйвер и загрузить в него подписанный модуль.</summary>
    public static unsafe PawnIoModule Load(ReadOnlySpan<byte> moduleBlob)
    {
        var handle = Kernel32.CreateFile(DevicePath,
            Kernel32.GENERIC_READ | Kernel32.GENERIC_WRITE,
            Kernel32.FILE_SHARE_READ | Kernel32.FILE_SHARE_WRITE,
            IntPtr.Zero, Kernel32.OPEN_EXISTING, 0, IntPtr.Zero);

        if (handle.IsInvalid)
        {
            int err = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw err switch
            {
                Kernel32.ERROR_FILE_NOT_FOUND or Kernel32.ERROR_PATH_NOT_FOUND => new PawnIoException(
                    "Драйвер PawnIO не найден. Установите его: https://pawnio.eu (или winget install namazso.PawnIO).", err),
                Kernel32.ERROR_ACCESS_DENIED => new PawnIoException(
                    "Нет доступа к PawnIO. Запустите от имени администратора.", err),
                _ => new PawnIoException($"Не удалось открыть PawnIO: {Win32Message(err)}", err)
            };
        }

        fixed (byte* p = moduleBlob)
        {
            if (!Kernel32.DeviceIoControl(handle, IoctlLoadBinary, p, (uint)moduleBlob.Length,
                    null, 0, out _, IntPtr.Zero))
            {
                int err = Marshal.GetLastPInvokeError();
                handle.Dispose();
                throw new PawnIoException(
                    $"PawnIO отклонил модуль ({Win32Message(err)}). " +
                    "Проверьте, что модуль подписан и подходит к версии драйвера (обновите PawnIO / IntelMSR.bin), " +
                    "и что процессор — Intel.", err);
            }
        }

        return new PawnIoModule(handle);
    }

    /// <summary>
    /// Вызвать функцию модуля. Возвращает 0 при успехе или код ошибки Win32
    /// (NTSTATUS модуля транслируется системой, напр. STATUS_ACCESS_DENIED → 5).
    /// </summary>
    public unsafe int Execute(string function, ReadOnlySpan<ulong> input, Span<ulong> output, out int returnedCount)
    {
        ObjectDisposedException.ThrowIf(_handle.IsClosed, this);
        if (function.Length >= FnNameLength)
            throw new ArgumentException("Имя функции слишком длинное", nameof(function));

        int inBytes = FnNameLength + input.Length * sizeof(ulong);
        Span<byte> request = inBytes <= 512 ? stackalloc byte[inBytes] : new byte[inBytes];
        request.Clear();
        Encoding.ASCII.GetBytes(function, request[..FnNameLength]);
        MemoryMarshal.AsBytes(input).CopyTo(request[FnNameLength..]);

        lock (_sync)
        {
            fixed (byte* pIn = request)
            fixed (ulong* pOut = output)
            {
                bool ok = Kernel32.DeviceIoControl(_handle, IoctlExecuteFn,
                    pIn, (uint)inBytes,
                    pOut, (uint)(output.Length * sizeof(ulong)),
                    out uint written, IntPtr.Zero);

                if (!ok)
                {
                    returnedCount = 0;
                    int err = Marshal.GetLastPInvokeError();
                    return err == 0 ? -1 : err;
                }

                returnedCount = (int)(written / sizeof(ulong));
                return 0;
            }
        }
    }

    public static string Win32Message(int error) =>
        $"0x{error:X} {Marshal.GetPInvokeErrorMessage(error)}".Trim();

    public void Dispose() => _handle.Dispose();
}
