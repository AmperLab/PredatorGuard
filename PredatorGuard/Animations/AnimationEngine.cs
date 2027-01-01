using System.Collections.Concurrent;
using System.Diagnostics;
using PredatorGuard.Acer;
using PredatorGuard.Shared;

namespace PredatorGuard.Animations;

/// <summary>
/// Запускает анимацию в отдельном потоке: считает кадры и пишет в клавиатуру только изменившиеся зоны.
/// Если анимация сообщает IsIdle, поток спит до нажатия клавиши (нулевая нагрузка).
///
/// Запись цвета зоны — медленный вызов в железо (WMI → BIOS), поэтому:
///  • время записи измеряется и сообщается анимации (<see cref="AnimationContext.WriteCostMs"/>);
///  • если во время записи кадра пришла новая клавиша, остаток устаревшего кадра ОТМЕНЯЕТСЯ и кадр считается заново;
///  • между ступенями анимации поток спит (<see cref="KeyboardAnimation.NextChangeMs"/>), нажатие будит его сразу;
///  • непрерывная анимация занимает запись не больше половины времени.
///
/// Прошивка может погасить зоны сама (смена питания), и запись цвета об этом не сообщает: для этого есть
/// <see cref="RequestRelight"/>. Сбой записи анимацию не останавливает: она повторит подготовку позже.
/// </summary>
internal sealed class AnimationEngine : IDisposable
{
    private readonly AcerLighting _lighting;
    private readonly Func<bool> _isDebug;
    private readonly object _sync = new();
    private readonly ConcurrentQueue<(int Zone, long Tick)> _keys = new();
    private readonly AutoResetEvent _wake = new(false);

    private Thread? _thread;
    private CancellationTokenSource? _cts;
    private LightingConfig? _config;
    private volatile bool _needsKeys;
    private volatile Prepare _prepare;

    private enum Prepare { No, Enter, Relight }

    /// <summary>Изменилась потребность в событиях клавиш (запуск/остановка анимации).</summary>
    public event Action<bool>? NeedsKeysChanged;

    public AnimationEngine(AcerLighting lighting, Func<bool> isDebug)
    {
        _lighting = lighting;
        _isDebug = isDebug;
    }

    public bool NeedsKeys => _needsKeys;

    /// <summary>Идёт ли анимация именно с этими настройками.</summary>
    public bool IsRunningWith(LightingConfig config)
    {
        lock (_sync)
            return ReferenceEquals(_config, config) && _thread is { IsAlive: true };
    }

    /// <summary>Зажечь погасшую клавиатуру, не прерывая анимацию (полсекунды она будет тёмной).</summary>
    public void RequestRelight()
    {
        _prepare = Prepare.Relight;
        _wake.Set();
    }

    /// <summary>Запустить анимацию вместо текущей.</summary>
    public void Start(KeyboardAnimation animation, LightingConfig config)
    {
        var parameters = new Dictionary<string, string>(animation.DefaultParameters, StringComparer.OrdinalIgnoreCase);
        foreach (var pair in config.AnimationParams)
            parameters[pair.Key] = pair.Value;

        bool needsKeys = animation.NeedsKeyEvents;
        bool changed;
        lock (_sync)
        {
            StopInternal();
            while (_keys.TryDequeue(out _)) { }

            _config = config;
            _prepare = Prepare.Enter;
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            var context = new AnimationContext(parameters);
            double brightness = Math.Clamp(config.Brightness, 0, 100) / 100.0;

            _thread = new Thread(() => Loop(animation, context, brightness, token))
            {
                IsBackground = true,
                Name = "KbAnimation",
                Priority = ThreadPriority.AboveNormal,   // почти всё время спит, но под полной нагрузкой должен проснуться сразу
            };
            _thread.Start();

            changed = _needsKeys != needsKeys;
            _needsKeys = needsKeys;
        }

        Log.Info($"Анимация клавиатуры: {animation.Name} запущена.");
        if (changed)
            NeedsKeysChanged?.Invoke(needsKeys);
    }

    public void Stop()
    {
        bool changed;
        lock (_sync)
        {
            bool running = _thread is { IsAlive: true };
            StopInternal();
            changed = _needsKeys;
            _needsKeys = false;
            if (running)
                Log.Info("Анимация клавиатуры остановлена.");
        }
        if (changed)
            NeedsKeysChanged?.Invoke(false);
    }

    private void StopInternal()
    {
        if (_cts is null)
            return;

        _cts.Cancel();
        if (_thread?.Join(3000) != false)
            _cts.Dispose();   // иначе поток застрял в вызове прошивки и ещё обратится к токену
        _cts = null;
        _thread = null;
        _config = null;
    }

    /// <summary>Нажатие клавиши в зоне 0..3 (присылает агент пользователя).</summary>
    public void PostKey(int zone)
    {
        // без _sync: смена анимации держит его, пока ждёт поток, а нажатия приходят в потоке чтения канала
        if (!_needsKeys || zone is < 0 or >= FrameBuffer.Zones)
            return;

        _keys.Enqueue((zone, Stopwatch.GetTimestamp()));
        _wake.Set();
    }

    private static int Luma(Rgb c) => c.R + c.G + c.B;

    private void Loop(KeyboardAnimation animation, AnimationContext context, double brightness, CancellationToken token)
    {
        try
        {
            animation.OnStart(context);
            Run(animation, context, brightness, token);
        }
        catch (Exception ex)
        {
            Log.Error($"Анимация {animation.Name}: {ex}");
        }
        finally
        {
            try { animation.OnStop(context); }
            catch (Exception ex) { Log.Warn($"Анимация {animation.Name} (OnStop): {ex.Message}"); }
        }
    }

    private void Run(KeyboardAnimation animation, AnimationContext context, double brightness, CancellationToken token)
    {
        var frame = new FrameBuffer();
        var shown = new Rgb[FrameBuffer.Zones];
        var dirty = new bool[FrameBuffer.Zones];      // зону нужно записать, даже если цвет не изменился
        var changed = new List<(int Zone, Rgb Color, int Weight)>(FrameBuffer.Zones);
        WaitHandle[] signals = [token.WaitHandle, _wake];
        var clock = Stopwatch.StartNew();
        TimeSpan previous = TimeSpan.Zero;
        int frameMs = 1000 / Math.Clamp(animation.TargetFps, 5, 60);
        double writeCost = 0;
        int failures = 0;

        while (!token.IsCancellationRequested)
        {
            try
            {
                Prepare prepare = Interlocked.Exchange(ref _prepare, Prepare.No);   // запрос, пришедший в этот момент, не потеряется
                if (prepare != Prepare.No)
                {
                    if (prepare == Prepare.Relight)   // яркость анимации регулируется программно, поэтому здесь 100
                    {
                        _lighting.Relight(100);
                        _keys.Clear();                // нажатия за это время уже устарели
                        Log.Info("Подсветка: яркость переключена 0 → 100, цвета пишутся заново.");
                    }
                    else
                    {
                        _lighting.EnterZoneMode(100);
                    }
                    Array.Fill(dirty, true);
                }

                TimeSpan frameStart = clock.Elapsed;
                context.Delta = (frameStart - previous).TotalSeconds;
                context.Time = frameStart;
                context.WriteCostMs = writeCost;
                previous = frameStart;

                bool debug = _isDebug();
                while (_keys.TryDequeue(out var key))
                {
                    if (debug)
                    {
                        double lagMs = (Stopwatch.GetTimestamp() - key.Tick) * 1000.0 / Stopwatch.Frequency;
                        Log.Info($"[anim] клавиша: зона {key.Zone + 1}, задержка до обработки {lagMs:0} мс");
                    }
                    animation.OnKey(context, key.Zone);
                }

                frame.Fill(Rgb.Black);
                animation.Render(context, frame);

                // Что изменилось: пишем сначала зону с самой заметной переменой (в «волне» это зона, которая только что вспыхнула)
                changed.Clear();
                for (int z = 0; z < FrameBuffer.Zones; z++)
                {
                    Rgb color = frame[z].Scale(brightness);
                    if (dirty[z] || color != shown[z])
                        changed.Add((z, color, Math.Abs(Luma(color) - Luma(shown[z]))));
                }
                changed.Sort(static (a, b) => b.Weight.CompareTo(a.Weight));

                int written = 0;
                long writeStart = Stopwatch.GetTimestamp();
                foreach (var item in changed)
                {
                    long t0 = Stopwatch.GetTimestamp();
                    _lighting.WriteZone(item.Zone, item.Color.R, item.Color.G, item.Color.B);
                    shown[item.Zone] = item.Color;
                    dirty[item.Zone] = false;
                    written++;

                    double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                    writeCost = writeCost == 0 ? ms : writeCost * 0.8 + ms * 0.2;

                    // ОТМЕНА: пришла новая клавиша — остаток устаревшего кадра не пишем, сразу считаем новый
                    if (!_keys.IsEmpty || token.IsCancellationRequested)
                        break;
                }
                double writeMs = (Stopwatch.GetTimestamp() - writeStart) * 1000.0 / Stopwatch.Frequency;

                if (debug && written > 0)
                    Log.Info($"[anim] кадр: записано зон {written}/{changed.Count} за {writeMs:0} мс (среднее на зону {writeCost:0.0} мс)");

                if (failures > 0)
                {
                    Log.Ok($"Анимация {animation.Name}: запись в клавиатуру восстановилась.");
                    failures = 0;
                }

                if (!_keys.IsEmpty || _prepare != Prepare.No)
                    continue;   // есть необработанные клавиши — без паузы

                int wait;
                if (animation.IsIdle && written == changed.Count)
                {
                    wait = Timeout.Infinite;   // ничего не меняется — спим до нажатия, обновления или остановки
                }
                else
                {
                    double next = animation.NextChangeMs(context);
                    double spent = (clock.Elapsed - frameStart).TotalMilliseconds;
                    double pause = (next > 0 ? next : frameMs) - spent;
                    if (!animation.NeedsKeyEvents)
                        pause = Math.Max(pause, writeMs);   // непрерывная анимация: запись — не больше половины времени
                    wait = Math.Max(1, (int)Math.Ceiling(pause));
                }

                if (WaitHandle.WaitAny(signals, wait) == 0)
                    return;
                if (wait == Timeout.Infinite)
                    previous = clock.Elapsed;
            }
            catch (AcerWmiException ex)
            {
                if (++failures == 1)
                    Log.Warn($"Анимация {animation.Name}: {ex.Message} Повторяю.");
                _prepare = Prepare.Relight;
                if (token.WaitHandle.WaitOne(TimeSpan.FromSeconds(Math.Min(30, failures))))
                    return;
            }
        }
    }

    public void Dispose()
    {
        Stop();
        _wake.Dispose();
    }
}
