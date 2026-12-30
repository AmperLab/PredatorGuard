using System.Globalization;

namespace PredatorGuard.Animations;

/// <summary>Цвет зоны клавиатуры (8 бит на канал).</summary>
public readonly record struct Rgb(byte R, byte G, byte B)
{
    public static readonly Rgb Black = new(0, 0, 0);
    public static readonly Rgb White = new(255, 255, 255);

    /// <summary>"#RRGGBB" (или "RRGGBB"); при ошибке — <paramref name="fallback"/>.</summary>
    public static Rgb FromHex(string? hex, Rgb fallback = default)
    {
        if (string.IsNullOrWhiteSpace(hex))
            return fallback;

        string h = hex.Trim().TrimStart('#');
        if (h.Length != 6)
            return fallback;

        try
        {
            return new Rgb(
                byte.Parse(h.AsSpan(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                byte.Parse(h.AsSpan(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                byte.Parse(h.AsSpan(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
        }
        catch
        {
            return fallback;
        }
    }

    /// <summary>h, s, v — в диапазоне 0..1 (h циклический).</summary>
    public static Rgb FromHsv(double h, double s, double v)
    {
        h -= Math.Floor(h);
        s = Math.Clamp(s, 0, 1);
        v = Math.Clamp(v, 0, 1);

        double sector = h * 6;
        int i = (int)Math.Floor(sector);
        double f = sector - i;
        double p = v * (1 - s), q = v * (1 - s * f), t = v * (1 - s * (1 - f));

        (double r, double g, double b) = (i % 6) switch
        {
            0 => (v, t, p),
            1 => (q, v, p),
            2 => (p, v, t),
            3 => (p, q, v),
            4 => (t, p, v),
            _ => (v, p, q),
        };
        return new Rgb(ToByte(r), ToByte(g), ToByte(b));
    }

    private static byte ToByte(double v) => (byte)Math.Clamp((int)Math.Round(v * 255), 0, 255);

    /// <summary>Умножить яркость (factor 0..1 затемняет; &gt;1 осветляет с насыщением).</summary>
    public Rgb Scale(double factor)
    {
        factor = Math.Max(0, factor);
        return new Rgb(Clamp(R * factor), Clamp(G * factor), Clamp(B * factor));
    }

    public static Rgb Lerp(Rgb a, Rgb b, double t)
    {
        t = Math.Clamp(t, 0, 1);
        return new Rgb(Clamp(a.R + (b.R - a.R) * t), Clamp(a.G + (b.G - a.G) * t), Clamp(a.B + (b.B - a.B) * t));
    }

    /// <summary>Сложение с насыщением (для наложения волн друг на друга).</summary>
    public static Rgb operator +(Rgb a, Rgb b) =>
        new((byte)Math.Min(255, a.R + b.R), (byte)Math.Min(255, a.G + b.G), (byte)Math.Min(255, a.B + b.B));

    private static byte Clamp(double v) => (byte)Math.Clamp((int)Math.Round(v), 0, 255);

    public override string ToString() => $"#{R:X2}{G:X2}{B:X2}";
}
