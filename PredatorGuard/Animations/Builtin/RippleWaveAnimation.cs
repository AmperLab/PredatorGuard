namespace PredatorGuard.Animations.Builtin;

/// <summary>
/// Волна от нажатия по шагам: вспыхивает зона нажатия; на следующем шаге она тускнеет, а ОДНОВРЕМЕННО загораются соседние;
/// затем первая гаснет, соседние тускнеют, вспыхивают следующие — и так до края клавиатуры.
/// Каждое нажатие запускает анимацию заново от своей зоны (если stack=false).
///
/// Яркость зоны меняется только на границах шагов (вспышка → тусклая → выкл.), поэтому в железо идёт минимум записей.
/// Запись цвета в клавиатуру медленная, и шаг автоматически не делается короче, чем она успевает (adaptive=true).
/// </summary>
public sealed class RippleWaveAnimation : KeyboardAnimation
{
    private sealed record Wave(int Origin, double StartSeconds, double StepMs, Rgb Color);

    private readonly List<Wave> _waves = new();
    private double _hue;

    private Rgb _color, _base;
    private double _stepMs, _dim, _fadeMs;
    private bool _rainbow, _stack, _adaptive, _smooth;

    public override string Name => "RippleWave";
    public override string Title => "Волна от нажатия";
    public override string Description =>
        "Вспыхивает зона нажатия, на следующем шаге она тускнеет, а соседние загораются, и так до края. Параметры: " +
        "step — мс на шаг, dim — яркость «тусклой» фазы (0..1), color — цвет, base — фон, rainbow — другой цвет на каждое нажатие, " +
        "stack — накладывать волны друг на друга (false: каждое нажатие начинает заново), adaptive — не быстрее, чем успевает железо, " +
        "smooth — плавное затухание вместо ступенек (больше записей, нужен быстрый WMI), fade — мс затухания при smooth.";

    public override bool NeedsKeyEvents => true;
    public override int TargetFps => 60;
    public override bool IsIdle => _waves.Count == 0;

    public override IReadOnlyDictionary<string, string> DefaultParameters => new Dictionary<string, string>
    {
        ["step"] = "70",
        ["dim"] = "0.28",
        ["color"] = "#00E5FF",
        ["base"] = "#08080F",
        ["rainbow"] = "false",
        ["stack"] = "false",
        ["adaptive"] = "true",
        ["smooth"] = "false",
        ["fade"] = "150",
    };

    public override void OnStart(AnimationContext ctx)
    {
        _color = ctx.GetColor("color", new Rgb(0, 229, 255));
        _base = ctx.GetColor("base", Rgb.Black);
        _stepMs = Math.Max(10, ctx.GetDouble("step", 70));
        _dim = Math.Clamp(ctx.GetDouble("dim", 0.28), 0, 1);
        _fadeMs = Math.Max(20, ctx.GetDouble("fade", 150));
        _rainbow = ctx.GetBool("rainbow");
        _stack = ctx.GetBool("stack");
        _adaptive = ctx.GetBool("adaptive", true);
        _smooth = ctx.GetBool("smooth");
    }

    /// <summary>Без плавного затухания картинка меняется только на границах шагов.</summary>
    public override double NextChangeMs(AnimationContext ctx)
    {
        if (_smooth || _waves.Count == 0)
            return 0;

        double next = double.MaxValue;
        foreach (Wave wave in _waves)
        {
            double ageMs = (ctx.Seconds - wave.StartSeconds) * 1000.0;
            next = Math.Min(next, wave.StepMs - ageMs % wave.StepMs);
        }
        return next;
    }

    public override void OnKey(AnimationContext ctx, int zone)
    {
        Rgb color = _rainbow ? Rgb.FromHsv(_hue, 1, 1) : _color;
        _hue = (_hue + 0.17) % 1.0;

        double stepMs = _stepMs;
        if (_adaptive && ctx.WriteCostMs > 0)
            stepMs = Math.Max(stepMs, ctx.WriteCostMs * 3.2);   // на границе шага меняется до 3–4 зон подряд

        if (!_stack)
            _waves.Clear();                                     // «запустить заново»

        _waves.Add(new Wave(zone, ctx.Seconds, stepMs, color));
        if (_waves.Count > 12)
            _waves.RemoveAt(0);
    }

    public override void Render(AnimationContext ctx, FrameBuffer frame)
    {
        frame.Fill(_base);

        for (int i = _waves.Count - 1; i >= 0; i--)
        {
            Wave wave = _waves[i];
            double ageMs = (ctx.Seconds - wave.StartSeconds) * 1000.0;

            // до самой дальней зоны (frame.Count - 1 шагов) + «вспышка» и «тусклая» фазы (ещё 2 шага)
            double lifetimeMs = (frame.Count - 1 + 2) * wave.StepMs;
            if (ageMs > lifetimeMs)
            {
                _waves.RemoveAt(i);
                continue;
            }

            for (int zone = 0; zone < frame.Count; zone++)
            {
                double sinceLit = ageMs - Math.Abs(zone - wave.Origin) * wave.StepMs;   // мс с момента вспышки зоны
                if (sinceLit < 0)
                    continue;                                                           // волна сюда ещё не дошла

                double intensity = _smooth
                    ? Math.Max(0, 1.0 - sinceLit / _fadeMs)
                    : sinceLit < wave.StepMs ? 1.0
                    : sinceLit < 2 * wave.StepMs ? _dim
                    : 0.0;

                if (intensity > 0)
                    frame.Add(zone, wave.Color.Scale(intensity));
            }
        }
    }
}
