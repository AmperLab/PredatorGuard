namespace PredatorGuard.Acer;

/// <summary>
/// Подсветка клавиатуры через AcerGamingFunction. Раскладки буферов взяты из Linux-модуля
/// acer-predator-turbo-and-rgb-keyboard-linux-module (facer_rgb.py / facer.c); на PHN16-72 не проверены.
///  • статика: метод 6 (SetGamingRgbKb), вход — 4 байта {маска зон, R, G, B};
///  • эффекты: метод 20 (SetGamingKBBacklight), вход — 16 байт.
/// </summary>
public sealed class AcerLighting(AcerGaming gaming)
{
    private const int MethodSetStatic = 6;
    private const int MethodSetBacklight = 20;
    private const int MethodGetBacklight = 21;

    public static string ModeNames => "1=breath, 2=neon, 3=wave, 4=shifting, 5=zoom";

    /// <summary>
    /// Статический цвет. <paramref name="zoneMask"/>: бит 0 = зона 1 … бит 3 = зона 4.
    /// Проверено на PHN16-72:
    ///  • прошивка принимает ОДНУ зону за вызов (маска 0x0F целиком игнорируется) — зоны шлются по очереди;
    ///  • запись статики сама НЕ выводит подсветку из эффекта — сначала нужно переключить режим в 0 (static)
    ///    через метод 20 (так же работает и «только яркость»).
    /// </summary>
    public void SetStatic(byte zoneMask, byte r, byte g, byte b)
    {
        EnsureStaticMode();

        for (int bit = 0; bit < 8; bit++)
        {
            if ((zoneMask & (1 << bit)) == 0)
                continue;

            ulong input = (ulong)(1 << bit) | ((ulong)r << 8) | ((ulong)g << 16) | ((ulong)b << 24);
            gaming.Wmi.Call(MethodSetStatic, input, inputWidth: 8);
            Thread.Sleep(15);
        }
    }

    /// <summary>
    /// Если сейчас активен эффект (байт 0 состояния ≠ 0) — переключить на статику, сохранив яркость
    /// (байт 1 состояния, если он выглядит как процент; иначе 100).
    /// </summary>
    private void EnsureStaticMode()
    {
        byte[] state;
        try { state = ReadState(); }
        catch (AcerWmiException) { return; }

        if (state.Length == 0 || state[0] == 0)
            return;

        byte brightness = state.Length > 1 && state[1] <= 100 ? state[1] : (byte)100;
        SetBrightness(brightness);   // payload с mode=0 и яркостью = переключение на статический режим
        Thread.Sleep(80);
    }

    /// <summary>
    /// Быстрая запись цвета одной зоны (0..3) без проверки режима — для анимаций, где зоны пишутся десятки раз в секунду.
    /// Перед первой записью вызовите <see cref="PrepareForAnimation"/>.
    /// </summary>
    public void WriteZone(int zone, byte r, byte g, byte b)
    {
        ulong input = (ulong)(1 << zone) | ((ulong)r << 8) | ((ulong)g << 16) | ((ulong)b << 24);
        gaming.Wmi.Call(MethodSetStatic, input, inputWidth: 8);
    }

    /// <summary>Перевести подсветку в статический режим с яркостью 100 % (яркость анимации регулируется программно).</summary>
    public void PrepareForAnimation()
    {
        SetBrightness(100);
        Thread.Sleep(60);
    }

    /// <summary>Эффект: mode 1–5, speed 0–9, brightness 0–100, direction 1–2.</summary>
    public void SetEffect(byte mode, byte speed, byte brightness, byte direction, byte r, byte g, byte b)
    {
        if (mode is < 1 or > 5) throw new AcerWmiException($"Режим эффекта: {ModeNames}");
        if (speed > 9) throw new AcerWmiException("Скорость: 0–9.");
        if (brightness > 100) throw new AcerWmiException("Яркость: 0–100.");
        if (direction is < 1 or > 2) throw new AcerWmiException("Направление: 1 или 2.");

        var payload = new byte[16];
        payload[0] = mode;
        payload[1] = speed;
        payload[2] = brightness;
        payload[3] = (byte)(mode == 3 ? 8 : 0);
        payload[4] = direction;
        payload[5] = r;
        payload[6] = g;
        payload[7] = b;
        payload[9] = 1;
        gaming.Wmi.CallBytes(MethodSetBacklight, 0, 0, payload);
    }

    /// <summary>Только яркость (так делает и Linux-утилита; может сбросить режим на статический).</summary>
    public void SetBrightness(byte brightness)
    {
        if (brightness > 100) throw new AcerWmiException("Яркость: 0–100.");
        var payload = new byte[16];
        payload[2] = brightness;
        payload[9] = 1;
        gaming.Wmi.CallBytes(MethodSetBacklight, 0, 0, payload);
    }

    /// <summary>
    /// «Разбудить» подсветку после смены питания: то же, что вручную переключить эффект и вернуть обратно.
    /// Яркость в ноль не уводим — если следующая запись потеряется, клавиатура осталась бы тёмной.
    /// </summary>
    public void Wake(byte brightness)
    {
        SetEffect(1, 4, 50, 1, 255, 255, 255);   // аппаратное «дыхание»: заведомо другой режим
        Thread.Sleep(300);
        SetBrightness(brightness);               // обратно в статический режим с нужной яркостью
        Thread.Sleep(300);
    }

    public byte[] ReadState() => gaming.Wmi.CallBytes(MethodGetBacklight, 0, 4);
}
