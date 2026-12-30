namespace PredatorGuard.Animations.Builtin;

/// <summary>Пример простой анимации без клавиш: плавно текущая радуга по четырём зонам.</summary>
public sealed class RainbowFlowAnimation : KeyboardAnimation
{
    public override string Name => "RainbowFlow";
    public override string Title => "Текущая радуга";
    public override string Description => "Радуга плавно течёт по зонам. Параметры: speed — скорость (циклов/мин), spread — сдвиг оттенка между зонами (0..1).";
    public override int TargetFps => 20;

    public override IReadOnlyDictionary<string, string> DefaultParameters => new Dictionary<string, string>
    {
        ["speed"] = "10",
        ["spread"] = "0.15",
    };

    public override void Render(AnimationContext ctx, FrameBuffer frame)
    {
        double cyclesPerSecond = ctx.GetDouble("speed", 10) / 60.0;
        double spread = ctx.GetDouble("spread", 0.15);

        for (int zone = 0; zone < frame.Count; zone++)
            frame[zone] = Rgb.FromHsv(ctx.Seconds * cyclesPerSecond + zone * spread, 1, 1);
    }
}
