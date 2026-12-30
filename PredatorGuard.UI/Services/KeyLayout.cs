using System.Collections.Generic;

namespace PredatorGuard.UI.Services;

/// <summary>
/// Приблизительное горизонтальное положение клавиш (в «клавишах» от левого края) по скан-кодам Set 1
/// для полноразмерной клавиатуры с цифровым блоком. По нему определяется зона подсветки (0..3).
/// Границы зон задаются в настройках (<c>KeyZoneBounds</c>); подправьте таблицу, если у вас другая раскладка.
/// </summary>
public static class KeyLayout
{
    private static readonly Dictionary<int, double> Columns = Build();

    public static int? ZoneOf(ushort makeCode, bool e0, IReadOnlyList<double> bounds)
    {
        if (!Columns.TryGetValue(makeCode | (e0 ? 0x100 : 0), out double x))
            return null;

        int zone = 0;
        for (int i = 0; i < bounds.Count && i < 3; i++)
        {
            if (x >= bounds[i])
                zone = i + 1;
        }
        return zone;
    }

    private static Dictionary<int, double> Build()
    {
        var map = new Dictionary<int, double>();

        void Add(int make, double x, bool e0 = false) => map[make | (e0 ? 0x100 : 0)] = x;

        // Функциональный ряд
        Add(0x01, 0.5);
        for (int i = 0; i < 4; i++) Add(0x3B + i, 2.0 + i);     // F1–F4
        for (int i = 0; i < 4; i++) Add(0x3F + i, 6.5 + i);     // F5–F8
        Add(0x43, 11.0); Add(0x44, 12.0); Add(0x57, 13.0); Add(0x58, 14.0);   // F9–F12

        // Цифровой ряд
        Add(0x29, 0.5);
        for (int i = 0; i < 10; i++) Add(0x02 + i, 1.5 + i);    // 1–0
        Add(0x0C, 11.5); Add(0x0D, 12.5); Add(0x0E, 14.0);

        // Ряд QWERTY
        Add(0x0F, 0.75);
        for (int i = 0; i < 10; i++) Add(0x10 + i, 1.9 + i);    // Q–P
        Add(0x1A, 11.9); Add(0x1B, 12.9); Add(0x2B, 14.2);

        // Ряд ASDF
        Add(0x3A, 0.9);
        for (int i = 0; i < 9; i++) Add(0x1E + i, 2.15 + i);    // A–L
        Add(0x27, 11.15); Add(0x28, 12.15); Add(0x1C, 13.9);

        // Ряд ZXCV
        Add(0x2A, 1.0); Add(0x56, 1.8);
        for (int i = 0; i < 10; i++) Add(0x2C + i, 2.5 + i);    // Z–/
        Add(0x36, 13.5);

        // Нижний ряд
        Add(0x1D, 0.7);
        Add(0x5B, 1.9, e0: true);
        Add(0x38, 3.0);
        Add(0x39, 7.0);
        Add(0x38, 10.5, e0: true);
        Add(0x5D, 11.8, e0: true);
        Add(0x1D, 12.9, e0: true);

        // Блок навигации и стрелки (с префиксом E0)
        foreach (int make in new[] { 0x52, 0x47, 0x49, 0x53, 0x4F, 0x51 })
            Add(make, 16.3, e0: true);
        Add(0x4B, 15.8, e0: true);   // ←
        Add(0x48, 16.8, e0: true);   // ↑
        Add(0x50, 16.8, e0: true);   // ↓
        Add(0x4D, 17.8, e0: true);   // →

        // Цифровой блок (без E0, кроме / и Enter)
        Add(0x45, 19.5);
        Add(0x35, 20.5, e0: true);
        Add(0x37, 21.5);
        Add(0x4A, 22.5);
        Add(0x47, 19.5); Add(0x48, 20.5); Add(0x49, 21.5);
        Add(0x4E, 22.5);
        Add(0x4B, 19.5); Add(0x4C, 20.5); Add(0x4D, 21.5);
        Add(0x4F, 19.5); Add(0x50, 20.5); Add(0x51, 21.5);
        Add(0x1C, 22.5, e0: true);
        Add(0x52, 20.0); Add(0x53, 21.5);

        return map;
    }
}
