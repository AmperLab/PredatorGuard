using PredatorGuard.Shared;

namespace PredatorGuard.Acer;

/// <summary>
/// Кривая вентиляторов: пока включён режим «Кривая», раз в 2 секунды читает температуры и выставляет скорость.
/// Вне этого режима ничего не опрашивает.
///
/// Защита:
///  • скорость не ниже 25 %;
///  • при ≥ 92 °C два чтения подряд (или сразу при ≥ 97 °C) — вентиляторы на 100 %, к кривой возврат при ≤ 85 °C;
///  • при 3 подряд неудачных чтениях датчиков — Auto и остановка;
///  • скорость меняется плавно: вверх не более 6 % за шаг, вниз не более 3 %;
///  • при остановке/выходе — Auto.
/// </summary>
internal sealed class FanCurveController : IDisposable
{
    private const int IntervalMs = 2000;
    private const int EmergencyOnC = 92;
    private const int EmergencyOffC = 85;
    private const int EmergencyNowC = 97;
    private const int MaxStepUp = 6;
    private const int MaxStepDown = 3;

    private readonly AcerGaming _gaming;
    private readonly object _sync = new();
    private Thread? _thread;
    private CancellationTokenSource? _cts;

    public FanCurveController(AcerGaming gaming) => _gaming = gaming;

    public bool IsRunning
    {
        get { lock (_sync) return _thread is { IsAlive: true }; }
    }

    public void Start(FanConfig config)
    {
        lock (_sync)
        {
            StopInternal();
            var cpu = config.CpuCurve.Select(p => new CurvePoint(p.Temp, p.Percent)).ToList();
            var gpu = config.GpuCurve.Select(p => new CurvePoint(p.Temp, p.Percent)).ToList();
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
        _thread?.Join(4000);
        _cts.Dispose();
        _cts = null;
        _thread = null;
    }

    private void Loop(List<CurvePoint> cpuCurve, List<CurvePoint> gpuCurve, CancellationToken token)
    {
        int lastCpu = -1, lastGpu = -1, failures = 0, hotReads = 0;
        bool manual = false, emergency = false;

        try
        {
            while (!token.IsCancellationRequested)
            {
                int? cpuTemp = _gaming.ReadSensor(AcerGaming.SensorCpuTemp);
                int? gpuTemp = _gaming.ReadSensor(AcerGaming.SensorGpuTemp);

                // 0 и заведомо невозможные значения — сбой чтения (или GPU спит), а не температура
                if (cpuTemp is <= 0 or > 120) cpuTemp = null;
                if (gpuTemp is <= 0 or > 120) gpuTemp = null;

                if (cpuTemp is null && gpuTemp is null)
                {
                    if (++failures >= 3)
                    {
                        Log.Warn("Кривая вентиляторов: датчики не читаются — возвращаю Auto.");
                        RestoreAuto();
                        return;
                    }
                    if (token.WaitHandle.WaitOne(IntervalMs))
                        return;
                    continue;          // скорость не трогаем, пока нет показаний
                }
                else
                {
                    failures = 0;
                }

                int hottest = Math.Max(cpuTemp ?? 0, gpuTemp ?? 0);
                hotReads = hottest >= EmergencyOnC ? hotReads + 1 : 0;
                if (!emergency && (hotReads >= 2 || hottest >= EmergencyNowC))
                {
                    emergency = true;
                    Log.Warn($"Кривая вентиляторов: {hottest} °C — вентиляторы на 100 %.");
                }
                else if (emergency && hottest <= EmergencyOffC)
                {
                    emergency = false;
                    Log.Info($"Кривая вентиляторов: {hottest} °C — возвращаюсь к кривой.");
                }

                // в аварии не переключаемся в Auto: на переходе вентиляторы проседают и затем резко разгоняются
                {
                    int cpuTarget = emergency ? 100 : Smooth(lastCpu, Interpolate(cpuCurve, cpuTemp ?? hottest));
                    int gpuTarget = emergency ? 100 : Smooth(lastGpu, Interpolate(gpuCurve, gpuTemp ?? hottest));

                    if (!manual || cpuTarget != lastCpu || gpuTarget != lastGpu)
                    {
                        _gaming.SetFanSpeedPercent(FanId.Cpu, cpuTarget);
                        _gaming.SetFanSpeedPercent(FanId.Gpu, gpuTarget);
                        if (!manual)
                        {
                            _gaming.SetFanMode(FanMode.Custom);
                            manual = true;
                        }
                        lastCpu = cpuTarget;
                        lastGpu = gpuTarget;
                    }
                }

                if (token.WaitHandle.WaitOne(IntervalMs))
                    return;
            }
        }
        catch (AcerWmiException ex)
        {
            Log.Warn($"Кривая вентиляторов: {ex.Message} — возвращаю Auto.");
            RestoreAuto();
        }
    }

    private static int Smooth(int last, int target)
    {
        target = Math.Clamp(target, AcerGaming.MinSafeFanPercent, 100);
        if (last < 0)
            return target;
        return Math.Clamp(target, last - MaxStepDown, last + MaxStepUp);
    }

    internal static int Interpolate(List<CurvePoint> points, int temp)
    {
        if (points.Count == 0) return 100;
        if (temp <= points[0].Temp) return points[0].Percent;
        if (temp >= points[^1].Temp) return points[^1].Percent;

        for (int i = 1; i < points.Count; i++)
        {
            var a = points[i - 1];
            var b = points[i];
            if (temp <= b.Temp)
            {
                double t = (temp - a.Temp) / (double)Math.Max(1, b.Temp - a.Temp);
                return (int)Math.Round(a.Percent + t * (b.Percent - a.Percent));
            }
        }
        return points[^1].Percent;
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

    public void Dispose() => Stop(restoreAuto: true);
}