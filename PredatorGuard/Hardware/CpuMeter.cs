using PredatorGuard.Native;

namespace PredatorGuard.Hardware;

/// <param name="Seconds">За какой интервал усреднены мощность и загрузка.</param>
internal readonly record struct CpuSample(
    double Seconds, double Watts, double Load, int PackageTemp, bool Thermal, bool PowerLimited);

/// <summary>Мощность, загрузка и температура CPU между двумя вызовами <see cref="TryRead"/>.</summary>
internal sealed class CpuMeter
{
    private readonly IntelMsr _msr;
    private readonly RaplUnits _units;
    private ulong _energy;
    private long _tick, _idle, _kernel, _user;

    public CpuMeter(IntelMsr msr)
    {
        _msr = msr;
        _units = msr.TryRead(IntelMsr.MSR_RAPL_POWER_UNIT, out ulong u) ? RaplUnits.FromMsr(u) : RaplUnits.Default;
        msr.TryRead(IntelMsr.MSR_PKG_ENERGY_STATUS, out _energy);
        Kernel32.GetSystemTimes(out _idle, out _kernel, out _user);
        _tick = Environment.TickCount64;
    }

    public bool TryRead(out CpuSample sample)
    {
        sample = default;
        if (!_msr.TryRead(IntelMsr.MSR_PKG_ENERGY_STATUS, out ulong energy) ||
            !_msr.TryRead(IntelMsr.IA32_PACKAGE_THERM_STATUS, out ulong therm) ||
            !_msr.TryRead(IntelMsr.IA32_TEMPERATURE_TARGET, out ulong target))
            return false;
        Kernel32.GetSystemTimes(out long idle, out long kernel, out long user);
        long tick = Environment.TickCount64;

        double seconds = (tick - _tick) / 1000.0;
        double watts = seconds > 0 ? ((energy - _energy) & 0xFFFF_FFFF) * _units.EnergyUnit / seconds : 0;
        long total = kernel - _kernel + (user - _user);   // kernel включает idle
        double load = total > 0 ? 100.0 * (total - (idle - _idle)) / total : 0;
        (_energy, _tick, _idle, _kernel, _user) = (energy, tick, idle, kernel, user);

        sample = new CpuSample(seconds, watts, load,
            PackageTemp: (int)((target >> 16) & 0xFF) - (int)((therm >> 16) & 0x7F),
            Thermal: (therm & 1) != 0,
            PowerLimited: (therm & (1 << 10)) != 0);
        return true;
    }

    /// <summary>PL1 из MSR 0x610, Вт; null — не прочитан или выключен.</summary>
    public double? ReadPl1() =>
        _msr.TryRead(IntelMsr.MSR_PKG_POWER_LIMIT, out ulong raw) && (raw & (1UL << 15)) != 0
            ? (raw & 0x7FFF) * _units.PowerUnit
            : null;
}
