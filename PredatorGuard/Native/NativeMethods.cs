using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PredatorGuard.Native;

/// <summary>Минимальный набор Win32 API для общения с драйвером PawnIO.</summary>
internal static unsafe partial class Kernel32
{
    public const uint GENERIC_READ = 0x80000000;
    public const uint GENERIC_WRITE = 0x40000000;
    public const uint FILE_SHARE_READ = 0x1;
    public const uint FILE_SHARE_WRITE = 0x2;
    public const uint OPEN_EXISTING = 3;
    public const uint LPTR = 0x0040; // LMEM_FIXED | LMEM_ZEROINIT

    public const int ERROR_FILE_NOT_FOUND = 2;
    public const int ERROR_PATH_NOT_FOUND = 3;
    public const int ERROR_ACCESS_DENIED = 5;

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial SafeFileHandle CreateFile(
        string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DeviceIoControl(
        SafeFileHandle device, uint ioControlCode,
        void* inBuffer, uint inBufferSize,
        void* outBuffer, uint outBufferSize,
        out uint bytesReturned, IntPtr overlapped);

    [LibraryImport("kernel32.dll")]
    public static partial IntPtr LocalAlloc(uint flags, nuint bytes);

    [LibraryImport("kernel32.dll")]
    public static partial IntPtr LocalFree(IntPtr memory);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetSystemPowerStatus(out SystemPowerStatus status);

    /// <summary>FILETIME читаются как 64-битные числа (единицы по 100 нс); kernel включает idle.</summary>
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetSystemTimes(out long idle, out long kernel, out long user);

    /// <returns>Прежняя маска; 0 — ошибка.</returns>
    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial nuint SetThreadAffinityMask(IntPtr thread, nuint mask);

    [LibraryImport("kernel32.dll")]
    public static partial IntPtr GetCurrentThread();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetProcessInformation(IntPtr process, int informationClass, void* information, uint size);

    /// <summary>
    /// Экономичный режим процесса (EcoQoS): true — решает Windows, false — запрещён, процесс работает на полной частоте.
    /// </summary>
    public static bool SetPowerThrottling(bool systemManaged)
    {
        const int processPowerThrottling = 4;
        // PROCESS_POWER_THROTTLING_STATE: Version = 1, ControlMask (1 = EXECUTION_SPEED), StateMask (0 = не замедлять)
        uint* state = stackalloc uint[3];
        state[0] = 1;
        state[1] = systemManaged ? 0u : 1u;
        state[2] = 0;
        return SetProcessInformation(-1, processPowerThrottling, state, 3 * sizeof(uint));   // -1 — текущий процесс
    }
}

/// <summary>SYSTEM_POWER_STATUS: ACLineStatus 0 = батарея, 1 = сеть, 255 = неизвестно.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct SystemPowerStatus
{
    public byte ACLineStatus;
    public byte BatteryFlag;
    public byte BatteryLifePercent;
    public byte SystemStatusFlag;
    public uint BatteryLifeTime;
    public uint BatteryFullLifeTime;
}

/// <summary>DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS для уведомлений питания без окна (DEVICE_NOTIFY_CALLBACK).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct DeviceNotifySubscribeParameters
{
    public IntPtr Callback;
    public IntPtr Context;
}

/// <summary>
/// Power Management API (powrprof.dll) — официальный способ управлять Speed Shift (HWP):
/// Windows сама пишет IA32_HWP_REQUEST (MSR 0x774) на всех логических процессорах из этих настроек.
/// </summary>
internal static unsafe partial class PowrProf
{
    [LibraryImport("powrprof.dll")]
    public static partial uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

    [LibraryImport("powrprof.dll")]
    public static partial uint PowerSetActiveScheme(IntPtr userRootPowerKey, Guid* schemeGuid);

    [LibraryImport("powrprof.dll")]
    public static partial uint PowerDuplicateScheme(IntPtr rootPowerKey, Guid* sourceSchemeGuid, IntPtr* destinationSchemeGuid);

    [LibraryImport("powrprof.dll")]
    public static partial uint PowerDeleteScheme(IntPtr rootPowerKey, Guid* schemeGuid);

    [LibraryImport("powrprof.dll")]
    public static partial uint PowerReadFriendlyName(IntPtr rootPowerKey, Guid* schemeGuid, Guid* subGroupGuid,
        Guid* powerSettingGuid, byte* buffer, uint* bufferSize);

    [LibraryImport("powrprof.dll")]
    public static partial uint PowerWriteFriendlyName(IntPtr rootPowerKey, Guid* schemeGuid, Guid* subGroupGuid,
        Guid* powerSettingGuid, byte* buffer, uint bufferSize);

    [LibraryImport("powrprof.dll")]
    public static partial uint PowerWriteACValueIndex(IntPtr rootPowerKey, Guid* schemeGuid, Guid* subGroupGuid,
        Guid* powerSettingGuid, uint acValueIndex);

    [LibraryImport("powrprof.dll")]
    public static partial uint PowerWriteDCValueIndex(IntPtr rootPowerKey, Guid* schemeGuid, Guid* subGroupGuid,
        Guid* powerSettingGuid, uint dcValueIndex);

    [LibraryImport("powrprof.dll")]
    public static partial uint PowerReadACValueIndex(IntPtr rootPowerKey, Guid* schemeGuid, Guid* subGroupGuid,
        Guid* powerSettingGuid, uint* acValueIndex);

    [LibraryImport("powrprof.dll")]
    public static partial uint PowerReadDCValueIndex(IntPtr rootPowerKey, Guid* schemeGuid, Guid* subGroupGuid,
        Guid* powerSettingGuid, uint* dcValueIndex);

    // ── Уведомления питания без окна/цикла сообщений (работают и под SYSTEM в сеансе 0) ──

    [LibraryImport("powrprof.dll")]
    public static partial uint PowerSettingRegisterNotification(Guid* settingGuid, uint flags, IntPtr recipient, out IntPtr registrationHandle);

    [LibraryImport("powrprof.dll")]
    public static partial uint PowerSettingUnregisterNotification(IntPtr registrationHandle);

    [LibraryImport("powrprof.dll")]
    public static partial uint PowerRegisterSuspendResumeNotification(uint flags, IntPtr recipient, out IntPtr registrationHandle);

    [LibraryImport("powrprof.dll")]
    public static partial uint PowerUnregisterSuspendResumeNotification(IntPtr registrationHandle);
}
