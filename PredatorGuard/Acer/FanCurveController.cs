using PredatorGuard.Shared;

namespace PredatorGuard.Acer;

/// <summary>
/// Кривая вентиляторов: пока включён режим «Кривая», дважды в секунду смотрит температуру CPU и выставляет скорость.
/// Вне этого режима ничего не опрашивает.
///
/// Температура CPU скачет на 10–20 °C за доли секунды, вентилятору за ней гоняться незачем, поэтому:
///  • показания сглаживаются: вверх быстро (2 с), вниз медленно (6 с);
///  • вниз скорость идёт только после остывания на 3 °C — вентиляторы не «дышат» на границе;
///  • разгон до 30 % в секунду, замедление 2 % в секунду;
///  • в прошивку пишутся только заметные изменения (от 3 %).
///
/// Защита:
///  • скорость не ниже 25 %;
///  • ≥ 92 °C три секунды подряд или ≥ 97 °C секунду — вентиляторы на 100 %, к кривой возврат при ≤ 85 °C;
///  • датчики или запись не работают — Auto, затем попытки вернуться к кривой;
///  • раз в 30 секунд скорость и режим записываются заново: прошивка могла сама вернуть Auto;
///  • при остановке/выходе — Auto.
/// </summary>
internal sealed class FanCurveController : IDisposable
{
    private const int IntervalMs = 500;
    private const int RewriteMs = 30_000;
    private const int FailureLimit = 6;        // 3 секунды подряд
    private const int RetryMs = 5000;

    private const int EmergencyOnC = 92;
    private const int EmergencyOffC = 85;
    private const int EmergencyNowC = 97;
    private const double EmergencySeconds = 3;
    private const double EmergencyNowSeconds = 1;

    private readonly AcerGaming _gaming;
    private readonly SensorReader _sensors;
    private readonly object _sync = new();
    private readonly AutoResetEvent _wake = new(false);
    private volatile bool _rewrite;
    private Channel? _cpu, _gpu;
    private Thread? _thread;
    private CancellationTokenSource? _cts;

    public FanCurveController(AcerGaming gaming, SensorReader sensors)
    {
        _gaming = gaming;
        _sensors = sensors;
    }

    public void Start(FanConfig config)
    {
        lock (_sync)
        {
            // Настройки применяются заново и без изменений (смена питания, сохранение подсветки): не сбиваем сглаживание
            if (_thread is { IsAlive: true } && _cpu!.HasCurve(config.CpuCurve) && _gpu!.HasCurve(config.GpuCurve))
            {
                _rewrite = true;
                _wake.Set();
                return;
            }

            StopInternal();
            var cpu = _cpu = new Channel(FanId.Cpu, config.CpuCurve);
            var gpu = _gpu = new Channel(FanId.Gpu, config.GpuCurve);
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _thread = new Thread(() => Loop(cpu, gpu, token)) { IsBackground = true, Name = "FanCurve" };
            _thread.Start();
            Log.Info("Кривая вентиляторов: запущена.");
        }
    }

    /// <param name="restoreAuto">Вернуть вентиляторы прошивке после остановки.</param>
    public void Stop(bool restoreAuto)
    {
        bool wasRunning;
        lock (_sync)
        {
            wasRunning = _thread is { IsAlive: true };
            StopInternal();
        }
        if (restoreAuto && wasRunning)
            RestoreAuto();
    }

    private void StopInternal()
    {
        if (_cts is null)
            return;

        _cts.Cancel();
        if (_thread?.Join(4000) != false)
            _cts.Dispose();   // иначе поток застрял в вызове прошивки и ещё обратится к токену
        _cts = null;
        _thread = null;
    }

    private void Loop(Channel cpu, Channel gpu, CancellationToken token)
    {
        try
        {
            Run(cpu, gpu, token);
        }
        catch (Exception ex)   // необработанное исключение уронило бы демон и оставило вентиляторы в ручном режиме
        {
            Log.Error($"Кривая вентиляторов: {ex}");
            RestoreAuto();
        }
    }

    private void Run(Channel cpu, Channel gpu, CancellationToken token)
    {
        WaitHandle[] signals = [token.WaitHandle, _wake];
        long previous = Environment.TickCount64, writtenAt = 0;
        double hotSeconds = 0, veryHotSeconds = 0;
        int failures = 0;
        bool emergency = false;
        _rewrite = true;

        while (!token.IsCancellationRequested)
        {
            long now = Environment.TickCount64;
            double seconds = Math.Min(5, (now - previous) / 1000.0);
            previous = now;

            int? cpuTemp = _sensors.CpuTemp();
            int? gpuTemp = _sensors.GpuTemp();
            int hottest = Math.Max(cpuTemp ?? 0, gpuTemp ?? 0);
            bool ok = hottest > 0;

            if (ok)
            {
                hotSeconds = hottest >= EmergencyOnC ? hotSeconds + seconds : 0;
                veryHotSeconds = hottest >= EmergencyNowC ? veryHotSeconds + seconds : 0;
                if (!emergency && (hotSeconds >= EmergencySeconds || veryHotSeconds >= EmergencyNowSeconds))
                {
                    emergency = true;
                    Log.Warn($"Кривая вентиляторов: {hottest} °C — вентиляторы на 100 %.");
                }
                else if (emergency && hottest <= EmergencyOffC)
                {
                    emergency = false;
                    Log.Info($"Кривая вентиляторов: {hottest} °C — возвращаюсь к кривой.");
                }

                cpu.Update(cpuTemp ?? hottest, seconds, emergency);
                gpu.Update(gpuTemp ?? hottest, seconds, emergency);

                try
                {
                    bool all = _rewrite || now - writtenAt >= RewriteMs;
                    _rewrite = false;
                    if (all || cpu.NeedsWrite) cpu.Write(_gaming);
                    if (all || gpu.NeedsWrite) gpu.Write(_gaming);
                    if (all)
                    {
                        _gaming.SetFanMode(FanMode.Custom);
                        writtenAt = now;
                    }
                }
                catch (AcerWmiException ex)
                {
                    if (failures == 0)
                        Log.Warn($"Кривая вентиляторов: {ex.Message}");
                    ok = false;
                }
            }

            if (ok)
            {
                if (failures >= FailureLimit)
                    Log.Ok("Кривая вентиляторов: снова работает.");
                failures = 0;
            }
            else
            {
                _rewrite = true;
                if (++failures == FailureLimit)
                {
                    Log.Warn("Кривая вентиляторов: нет связи с датчиками или вентиляторами — включаю Auto и продолжаю попытки.");
                    RestoreAuto();
                }
            }

            if (WaitHandle.WaitAny(signals, failures >= FailureLimit ? RetryMs : IntervalMs) == 0)
                return;
        }
    }

    /// <summary>Один вентилятор: кривая, сглаженная температура и текущая скорость.</summary>
    private sealed class Channel
    {
        private const double RiseSeconds = 2, FallSeconds = 6;
        private const double HysteresisC = 3;
        private const double UpPerSecond = 30, DownPerSecond = 2;
        private const int MinChange = 3;

        private readonly FanId _fan;
        private readonly CurvePoint[] _curve;
        private double _smooth = double.NaN;   // сглаженная температура
        private double _held;                  // она же с запасом на остывание: по ней берётся точка кривой
        private double _speed = double.NaN;
        private int _written = -1;

        public Channel(FanId fan, List<CurvePoint> curve)
        {
            _fan = fan;
            _curve = curve.Select(p => new CurvePoint(p.Temp, p.Percent)).ToArray();
        }

        public bool HasCurve(List<CurvePoint> other)
        {
            if (other.Count != _curve.Length)
                return false;
            for (int i = 0; i < _curve.Length; i++)
            {
                if (_curve[i].Temp != other[i].Temp || _curve[i].Percent != other[i].Percent)
                    return false;
            }
            return true;
        }

        public void Update(int temp, double seconds, bool emergency)
        {
            if (double.IsNaN(_smooth))
                _smooth = _held = temp;
            _smooth += (temp - _smooth) * (1 - Math.Exp(-seconds / (temp > _smooth ? RiseSeconds : FallSeconds)));
            _held = Math.Clamp(_held, _smooth, _smooth + HysteresisC);

            double goal = emergency ? 100 : Math.Clamp(Interpolate(_curve, _held), AcerGaming.MinSafeFanPercent, 100);
            _speed = emergency || double.IsNaN(_speed)
                ? goal
                : Math.Clamp(goal, _speed - DownPerSecond * seconds, _speed + UpPerSecond * seconds);
        }

        private int Rounded => (int)Math.Round(_speed);

        public bool NeedsWrite => Math.Abs(Rounded - _written) >= MinChange || Rounded == 100 && _written != 100;

        public void Write(AcerGaming gaming)
        {
            int speed = Rounded;
            gaming.SetFanSpeedPercent(_fan, speed);
            _written = speed;
        }

        private static double Interpolate(CurvePoint[] points, double temp)
        {
            if (points.Length == 0) return 100;
            if (temp <= points[0].Temp) return points[0].Percent;

            for (int i = 1; i < points.Length; i++)
            {
                CurvePoint a = points[i - 1], b = points[i];
                if (temp <= b.Temp)
                    return a.Percent + (temp - a.Temp) / Math.Max(1, b.Temp - a.Temp) * (b.Percent - a.Percent);
            }
            return points[^1].Percent;
        }
    }

    private void RestoreAuto()
    {
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                _gaming.SetFanMode(FanMode.Auto);
                return;
            }
            catch (AcerWmiException ex)
            {
                Log.Warn($"Возврат вентиляторов в Auto (попытка {attempt}/3): {ex.Message}");
                Thread.Sleep(200);
            }
        }
        Log.Error("Вентиляторы могли остаться в ручном режиме! Выполните: PredatorGuard.exe --fan auto");
    }

    public void Dispose()
    {
        Stop(restoreAuto: true);
        _wake.Dispose();
    }
}
