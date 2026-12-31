using PredatorGuard.Hardware;
using PredatorGuard.Power;

namespace PredatorGuard.Acer;

/// <summary>
/// Ловит состояние, в котором прошивка PHN16-72 держит CPU на минимальной мощности режима (25/35/45/60 Вт вместо 55/85/95/115).
///
/// Этот лимит задаёт не MSR 0x610 и не MMIO, снять его отсюда нечем, а причина пока неизвестна. Поэтому сторож только
/// сообщает и пишет в журнал, когда мощность ещё была нормальной и когда впервые стала заниженной: по соседним записям
/// (сон, питание, смена режима, загрузка) видно, что произошло между ними.
///
/// Раз в 10 секунд читает три MSR; к WMI обращается только под полной нагрузкой от сети.
/// </summary>
internal sealed class PowerClampWatch : IDisposable
{
    private const int PeriodMs = 10_000;
    private const int ConfirmTicks = 3;      // 30 секунд подряд — короткие провалы не считаем
    private const double MinLoad = 90;
    private const int HotC = 90;             // горячее — мощность может снижать обычный троттлинг

    private readonly CpuMeter _meter;
    private readonly AcerSession _acer;
    private readonly Timer _timer;
    private readonly object _sync = new();

    private int _clampedTicks;
    private bool _reported, _normalLogged;
    private DateTime? _lastNormal;

    public PowerClampWatch(IntelMsr msr, AcerSession acer)
    {
        _meter = new CpuMeter(msr);
        _acer = acer;
        _timer = new Timer(_ => OnTimer(), null, PeriodMs, PeriodMs);
    }

    private void OnTimer()
    {
        if (!Monitor.TryEnter(_sync))
            return;   // предыдущий замер ещё идёт
        try
        {
            Check();
        }
        catch (Exception ex)   // поток таймера: необработанное исключение уронило бы демон
        {
            Log.Warn($"Сторож мощности: {ex.Message}");
        }
        finally
        {
            Monitor.Exit(_sync);
        }
    }

    private void Check()
    {
        if (!_meter.TryRead(out var cpu))
            return;
        double watts = cpu.Watts;

        // после сна интервал длинный, и среднее по нему ничего не значит
        if (cpu.Seconds > PeriodMs / 1000 * 2 || cpu.Load < MinLoad || PowerEvents.GetCurrentSource() != PowerSource.Ac)
        {
            _clampedTicks = 0;
            return;
        }

        if (_acer.CurrentMode() is not { } mode || ModePlan.FirmwareMinWatts(mode) is not { } minimum)
            return;

        // свой лимит почти на минимуме режима — отличить его от лимита прошивки нельзя
        if (_meter.ReadPl1() is { } own && own < minimum * 1.25)
            return;

        if (watts > minimum * 1.25)
        {
            _clampedTicks = 0;
            _lastNormal = DateTime.Now;
            if (_reported)
                Log.Ok($"Мощность снова в норме: {watts:F0} Вт ({mode}).");
            else if (!_normalLogged)
                Log.Ok($"Мощность под нагрузкой в норме: {watts:F0} Вт ({mode}).");
            _reported = false;
            _normalLogged = true;
            return;
        }

        if (!cpu.PowerLimited || cpu.PackageTemp >= HotC || watts > minimum * 1.12)
        {
            _clampedTicks = 0;
            return;
        }

        if (++_clampedTicks < ConfirmTicks || _reported)
            return;

        _reported = true;
        string since = _lastNormal is { } normal ? $"последний раз в норме в {normal:HH:mm:ss}" : "с запуска программы нормальной не была";
        Log.Warn($"ПРОШИВКА ДЕРЖИТ МИНИМУМ: {watts:F0} Вт в режиме {mode} при {cpu.PackageTemp} °C, {since}. " +
                 $"Windows работает {TimeSpan.FromMilliseconds(Environment.TickCount64):d\\.hh\\:mm}.");
        _acer.NotifyClamp(mode, $"Прошивка ограничила CPU: {watts:F0} Вт", since);
    }

    public void Dispose()
    {
        using var stopped = new ManualResetEvent(false);
        if (_timer.Dispose(stopped))
            stopped.WaitOne(3000);   // дождаться идущего замера до освобождения MSR и WMI
    }
}
