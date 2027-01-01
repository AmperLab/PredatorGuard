using System.Globalization;

namespace PredatorGuard.Animations;

/// <summary>Кадр: цвета всех зон клавиатуры. Анимация заполняет его в <see cref="KeyboardAnimation.Render"/>.</summary>
public sealed class FrameBuffer
{
    public const int Zones = 4;

    private readonly Rgb[] _zones = new Rgb[Zones];

    public int Count => Zones;

    public Rgb this[int zone]
    {
        get => _zones[zone];
        set => _zones[zone] = value;
    }

    public void Fill(Rgb color) => Array.Fill(_zones, color);

    /// <summary>Прибавить цвет к зоне (с насыщением) — удобно для наложения эффектов.</summary>
    public void Add(int zone, Rgb color) => _zones[zone] += color;
}

/// <summary>Что анимация знает о времени и своих параметрах.</summary>
public sealed class AnimationContext
{
    private readonly Dictionary<string, string> _parameters;

    internal AnimationContext(Dictionary<string, string> parameters) => _parameters = parameters;

    /// <summary>Время с момента запуска анимации.</summary>
    public TimeSpan Time { get; internal set; }

    public double Seconds => Time.TotalSeconds;

    /// <summary>Секунд с предыдущего кадра.</summary>
    public double Delta { get; internal set; }

    public int ZoneCount => FrameBuffer.Zones;

    /// <summary>
    /// Измеренное среднее время записи цвета ОДНОЙ зоны в железо, мс (скользящее среднее; 0 — ещё не измерено).
    /// Анимациям с быстрыми сменами кадров стоит подстраивать скорость под него: кадр из N изменившихся зон стоит N × WriteCostMs.
    /// </summary>
    public double WriteCostMs { get; internal set; }

    public string GetString(string name, string fallback = "") =>
        _parameters.TryGetValue(name, out var value) ? value : fallback;

    public double GetDouble(string name, double fallback = 0) =>
        _parameters.TryGetValue(name, out var value)
        && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : fallback;

    public int GetInt(string name, int fallback = 0) => (int)Math.Round(GetDouble(name, fallback));

    public bool GetBool(string name, bool fallback = false) =>
        _parameters.TryGetValue(name, out var value)
            ? value.Trim().ToLowerInvariant() is "1" or "true" or "yes" or "on" or "да"
            : fallback;

    public Rgb GetColor(string name, Rgb fallback = default) =>
        _parameters.TryGetValue(name, out var value) ? Rgb.FromHex(value, fallback) : fallback;
}

/// <summary>
/// БАЗОВЫЙ КЛАСС АНИМАЦИЙ КЛАВИАТУРЫ. Чтобы сделать свою:
///  1. создайте класс-наследник (например, в папке Animations/Custom) с публичным конструктором без параметров;
///  2. задайте <see cref="Name"/> (уникальный ключ) и реализуйте <see cref="Render"/>;
///  3. пересоберите демон — анимация появится в приложении в списке режима «Анимация (из кода)».
/// Регистрировать ничего не нужно: классы находятся автоматически.
///
/// Все методы вызываются из одного потока движка (параллельности внутри анимации нет).
/// Новый экземпляр создаётся при каждом запуске анимации, поэтому состояние можно хранить в полях.
/// </summary>
public abstract class KeyboardAnimation
{
    /// <summary>Уникальное имя (хранится в settings.json).</summary>
    public abstract string Name { get; }

    /// <summary>Название для списка в приложении.</summary>
    public virtual string Title => Name;

    public virtual string Description => "";

    /// <summary>Нужны ли события нажатий клавиш (<see cref="OnKey"/>). Если нет, слежение за клавишами не включается.</summary>
    public virtual bool NeedsKeyEvents => false;

    /// <summary>Желаемая частота кадров (5–60). Каждая запись цвета зоны — вызов WMI (~5–15 мс), так что 20–30 кадров реалистичны.</summary>
    public virtual int TargetFps => 30;

    /// <summary>
    /// true — сейчас ничего не меняется (например, все волны закончились): движок перестаёт перерисовывать кадры и
    /// спит до следующего нажатия. Для постоянных анимаций оставьте false.
    /// </summary>
    public virtual bool IsIdle => false;

    /// <summary>
    /// Через сколько мс после текущего кадра картинка изменится в следующий раз. 0 — каждый кадр (по <see cref="TargetFps"/>).
    /// Если анимация меняется ступенями, верните время до следующей ступени: движок проспит до неё, а не будет считать
    /// одинаковые кадры. Нажатие клавиши прерывает ожидание сразу.
    /// </summary>
    public virtual double NextChangeMs(AnimationContext ctx) => 0;

    /// <summary>Параметры по умолчанию (имя → строка). Их можно переопределить в настройках профиля.</summary>
    public virtual IReadOnlyDictionary<string, string> DefaultParameters { get; } = new Dictionary<string, string>();

    /// <summary>Запуск. Параметры лучше прочитать здесь один раз: в кадре это лишний разбор строк.</summary>
    public virtual void OnStart(AnimationContext ctx) { }

    /// <summary>Нажата клавиша в зоне <paramref name="zone"/> (0..3 слева направо).</summary>
    public virtual void OnKey(AnimationContext ctx, int zone) { }

    /// <summary>Заполнить кадр. Кадр приходит чёрным; цвета зон нужно задать (Fill / индексатор / Add).</summary>
    public abstract void Render(AnimationContext ctx, FrameBuffer frame);

    public virtual void OnStop(AnimationContext ctx) { }
}
