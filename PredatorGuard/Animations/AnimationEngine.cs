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
///  • если во время записи кадра пришла новая клавиша, остаток устаревшего кадра ОТМЕНЯЕТСЯ и кадр считается заново.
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
    private bool _needsKeys;

    /// <summary>Изменилась потребность в событиях клавиш (запуск/остановка анимации).</summary>
    public event Action<bool>? NeedsKeysChanged;

    public AnimationEngine(AcerLighting lighting, Func<bool> isDebug)
    {
        _lighting = lighting;
        _isDebug = isDebug;
    }

    public bool NeedsKeys
    {
        get { lock (_sync) return _needsKeys; }
    }

    public bool IsRunning
    {
        get { lock (_sync) return _thread is { IsAlive: true }; }
    }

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

            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            var context = new AnimationContext(parameters);
            double brightness = Math.Clamp(config.Brightness, 0, 100) / 100.0;

            _thread = new Thread(() => Loop(animation, context, brightness, token)) { IsBackground = true, Name = "KbAnimation" };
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
        _thread?.Join(3000);
        _cts.Dispose();
        _cts = null;
        _thread = null;
    }

    /// <summary>Нажатие клавиши в зоне 0..3 (присылает агент пользователя).</summary>
    public void PostKey(int zone)
    {
        lock (_sync)
        {
            if (!_needsKeys)
                return;
        }

        if (zone is < 0 or >= FrameBuffer.Zones)
            return;

        _keys.Enqueue((zone, Stopwatch.GetTimestamp()));
        _wake.Set();
    }

    private static int Luma(Rgb c) => c.R + c.G + c.B;

    private void Loop(KeyboardAnimation animation, AnimationContext context, double brightness, CancellationToken token)
    {
        var frame = new FrameBuffer();
        var last = new Rgb[FrameBuffer.Zones];
        var changed = new List<(int Zone, Rgb Color, int Weight)>(FrameBuffer.Zones);
        bool first = true;
        var clock = Stopwatch.StartNew();
        TimeSpan previous = TimeSpan.Zero;
        int frameMs = 1000 / Math.Clamp(animation.TargetFps, 5, 60);
        double writeCost = 0;

        try
        {
            _lighting.PrepareForAnimation();
            animation.OnStart(context);

            while (!token.IsCancellationRequested)
            {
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
                    if (first || color != last[z])
                        changed.Add((z, color, first ? 0 : Math.Abs(Luma(color) - Luma(last[z]))));
                }
                changed.Sort((a, b) => b.Weight.CompareTo(a.Weight));

                int written = 0;
                long writeStart = Stopwatch.GetTimestamp();
                foreach (var item in changed)
                {
                    long t0 = Stopwatch.GetTimestamp();
                    _lighting.WriteZone(item.Zone, item.Color.R, item.Color.G, item.Color.B);
                    last[item.Zone] = item.Color;
                    written++;

                    double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                    writeCost = writeCost == 0 ? ms : writeCost * 0.8 + ms * 0.2;

                    // ОТМЕНА: пришла новая клавиша — остаток устаревшего кадра не пишем, сразу считаем новый
                    if (!_keys.IsEmpty || token.IsCancellationRequested)
                        break;
                }
                first = first && written < changed.Count;   // первый полный кадр не дописан — повторим

                if (debug && written > 0)
                {
                    double total = (Stopwatch.GetTimestamp() - writeStart) * 1000.0 / Stopwatch.Frequency;
                    Log.Info($"[anim] кадр: записано зон {written}/{changed.Count} за {total:0} мс (среднее на зону {writeCost:0.0} мс)");
                }

                if (animation.IsIdle && _keys.IsEmpty && !first)
                {
                    // ничего не меняется — спим до нажатия клавиши или остановки
                    int woke = WaitHandle.WaitAny([token.WaitHandle, _wake]);
                    if (woke == 0)
                        break;
                    previous = clock.Elapsed;
                    continue;
                }

                if (!_keys.IsEmpty)
                    continue;   // есть необработанные клавиши — без паузы

                int spent = (int)(clock.Elapsed - frameStart).TotalMilliseconds;
                if (token.WaitHandle.WaitOne(Math.Max(1, frameMs - spent)))
                    break;
            }
        }
        catch (AcerWmiException ex)
        {
            Log.Warn($"Анимация {animation.Name}: {ex.Message}");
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

    public void Dispose()
    {
        Stop();
        _wake.Dispose();
    }
}
