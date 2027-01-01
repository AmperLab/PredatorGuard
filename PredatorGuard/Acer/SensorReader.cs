using PredatorGuard.Hardware;

namespace PredatorGuard.Acer;

/// <summary>
/// Датчики для виджета и кривой вентиляторов.
///
/// Температура CPU читается из MSR (микросекунды, без выделения памяти). Остальное доступно только через WMI: вызов занимает
/// миллисекунды и делит канал с подсветкой, поэтому значение общее для всех потребителей и обновляется не чаще раза в 2 секунды.
/// </summary>
internal sealed class SensorReader
{
    private const int MaxAgeMs = 1900;

    private readonly AcerGaming _gaming;
    private readonly IntelMsr _msr;
    private readonly int _tjMax;
    private readonly Lock _sync = new();
    private readonly long[] _readAt = new long[16];   // индекс — номер датчика
    private readonly int?[] _values = new int?[16];

    public SensorReader(AcerGaming gaming, IntelMsr msr)
    {
        _gaming = gaming;
        _msr = msr;
        _tjMax = msr.TryRead(IntelMsr.IA32_TEMPERATURE_TARGET, out ulong target) ? (int)((target >> 16) & 0xFF) : 0;
        Array.Fill(_readAt, -MaxAgeMs);
    }

    /// <summary>Самая горячая точка CPU, °C; null — датчик не читается.</summary>
    public int? CpuTemp()
    {
        if (_tjMax > 0 && _msr.TryRead(IntelMsr.IA32_PACKAGE_THERM_STATUS, out ulong status))
            return Valid(_tjMax - (int)((status >> 16) & 0x7F));
        return Valid(ReadCached(AcerGaming.SensorCpuTemp));
    }

    /// <summary>null — датчик не читается или видеокарта спит.</summary>
    public int? GpuTemp() => Valid(ReadCached(AcerGaming.SensorGpuTemp));

    public int? CpuFanRpm() => ReadCached(AcerGaming.SensorCpuFan);

    public int? GpuFanRpm() => ReadCached(AcerGaming.SensorGpuFan);

    private int? ReadCached(byte id)
    {
        lock (_sync)
        {
            long now = Environment.TickCount64;
            if (now - _readAt[id] >= MaxAgeMs)
            {
                try { _values[id] = _gaming.ReadSensor(id); }
                catch (AcerWmiException) { _values[id] = null; }
                _readAt[id] = now;
            }
            return _values[id];
        }
    }

    // 0 и невозможные значения — сбой чтения (или GPU спит), а не температура
    private static int? Valid(int? temp) => temp is > 0 and <= 120 ? temp : null;
}
