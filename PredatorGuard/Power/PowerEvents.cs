using System.ComponentModel;
using System.Runtime.InteropServices;
using PredatorGuard.Native;

namespace PredatorGuard.Power;

public enum PowerSource { Unknown, Ac, Battery }

/// <summary>
/// Уведомления Windows о смене источника питания (AC/батарея) и о выходе из сна/гибернации.
/// Без окна, без цикла сообщений и без опроса: процесс спит, пока Windows сама не позовёт callback.
/// Работает и из задачи планировщика под SYSTEM.
/// </summary>
public sealed unsafe class PowerEvents : IDisposable
{
    // GUID_ACDC_POWER_SOURCE: данные = DWORD (0 = сеть, 1 = батарея, 2 = ИБП)
    private static readonly Guid AcDcPowerSource = new("5d3e9a59-e9d5-4b00-a6bd-ff34ff516548");

    private const uint DeviceNotifyCallback = 2;
    private const uint PbtApmResumeSuspend = 0x7;
    private const uint PbtApmResumeAutomatic = 0x12;
    private const uint PbtPowerSettingChange = 0x8013;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint NotifyCallback(IntPtr context, uint type, IntPtr setting);

    private readonly NotifyCallback _callback;   // держим ссылку, чтобы делегат не собрал GC
    private readonly IntPtr _params;
    private IntPtr _settingHandle;
    private IntPtr _resumeHandle;
    private int _sourceChanged;
    private int _resumed;

    /// <summary>Сигнализируется при любом событии; подробности — через <see cref="Take"/>.</summary>
    public AutoResetEvent Signal { get; } = new(false);

    private PowerEvents()
    {
        _callback = OnNotify;
        _params = Marshal.AllocHGlobal(sizeof(DeviceNotifySubscribeParameters));
        *(DeviceNotifySubscribeParameters*)_params = new DeviceNotifySubscribeParameters
        {
            Callback = Marshal.GetFunctionPointerForDelegate(_callback),
            Context = IntPtr.Zero,
        };
    }

    /// <returns>null, если регистрация не удалась (тогда вызывающий откатывается на редкий опрос).</returns>
    public static PowerEvents? TryStart()
    {
        var events = new PowerEvents();
        try
        {
            events.Register();
            return events;
        }
        catch (Exception ex)
        {
            Log.Warn($"Уведомления питания недоступны: {ex.Message}");
            events.Dispose();
            return null;
        }
    }

    private void Register()
    {
        Guid g = AcDcPowerSource;
        uint r = PowrProf.PowerSettingRegisterNotification(&g, DeviceNotifyCallback, _params, out _settingHandle);
        if (r != 0)
            throw new Win32Exception((int)r, "PowerSettingRegisterNotification");

        r = PowrProf.PowerRegisterSuspendResumeNotification(DeviceNotifyCallback, _params, out _resumeHandle);
        if (r != 0)
            throw new Win32Exception((int)r, "PowerRegisterSuspendResumeNotification");
    }

    private uint OnNotify(IntPtr context, uint type, IntPtr setting)
    {
        switch (type)
        {
            case PbtPowerSettingChange:
                Interlocked.Exchange(ref _sourceChanged, 1);
                Signal.Set();
                break;
            case PbtApmResumeAutomatic:
            case PbtApmResumeSuspend:
                Interlocked.Exchange(ref _resumed, 1);
                Signal.Set();
                break;
        }
        return 0;
    }

    /// <summary>Забрать накопленные события (сбрасывает флаги).</summary>
    public (bool SourceChanged, bool Resumed) Take() =>
        (Interlocked.Exchange(ref _sourceChanged, 0) == 1,
         Interlocked.Exchange(ref _resumed, 0) == 1);

    public static PowerSource GetCurrentSource()
    {
        if (!Kernel32.GetSystemPowerStatus(out var status))
            return PowerSource.Unknown;

        return status.ACLineStatus switch
        {
            1 => PowerSource.Ac,
            0 => PowerSource.Battery,
            _ => PowerSource.Unknown,
        };
    }

    public void Dispose()
    {
        if (_settingHandle != IntPtr.Zero)
        {
            PowrProf.PowerSettingUnregisterNotification(_settingHandle);
            _settingHandle = IntPtr.Zero;
        }
        if (_resumeHandle != IntPtr.Zero)
        {
            PowrProf.PowerUnregisterSuspendResumeNotification(_resumeHandle);
            _resumeHandle = IntPtr.Zero;
        }
        Marshal.FreeHGlobal(_params);
        Signal.Dispose();
    }
}
