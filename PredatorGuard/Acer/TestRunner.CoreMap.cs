using PredatorGuard.Hardware;
using PredatorGuard.Shared;
using PredatorGuard.Tools;

namespace PredatorGuard.Acer;

/// <summary>
/// Карта ядер: по очереди нагружает каждое P-ядро и каждый кластер E-ядер на одинаковой частоте и смотрит, на сколько
/// он нагрелся сверх остального кристалла. Где тепло уходит хуже соседей — там, вероятно, хуже контакт с радиатором.
///
/// Сравниваются градусы, а не градусы на ватт. Напряжение у ядер общее, частота в тесте одна, поэтому и мощность у ядер
/// одного типа близкая; а датчик мощности один на весь процессор, и фоновые программы меняют его показания сильнее, чем ядро.
/// От случайных всплесков защищают три прохода: место отмечается, только если выделилось в каждом.
///
/// Это 12 точек, а не снимок: у кластера E одно место, и пятно между датчиками не видно.
/// Расположение: Uncore | P-ядра 2×4 | E-кластеры 2×2 | iGPU — порядок блоков на кольцевой шине Raptor Lake.
/// Номера ядер по местам Intel не публикует. По взаимному нагреву на PHN16-72 подтвердились цепочка P6 — E0–3 — E8–11
/// и пара E4–7 — E12–15; остальные P-ядра расставлены по наблюдениям, что ядра 0 и 1 стоят с краю.
/// </summary>
internal sealed partial class TestRunner
{
    private const int MapMhz = 4600;         // достаточно тепла для уверенного замера; E-ядра упрутся в свой максимум, он у всех один
    private const int MapRounds = 3;
    private const double WarnRatio = 1.15;
    private const double BadRatio = 1.3;

    private void RunCoreMap(CancellationToken token)
    {
        ThermalProfile mode = _gaming.GetProfile();
        var groups = CpuTopology.Read();
        int tjMax = ReadTjMax();
        var meter = new CpuMeter(_msr);
        Write($"Карта ядер. Режим {mode}, группы: {string.Join(", ", groups.Select(g => $"{g.Name} [{string.Join(",", g.LogicalCpus)}]"))}");

        _profiles.ApplyTestFrequency(mode, MapMhz);
        bool busy = Measure(meter, mode, "Простой", 8, 0, 3, token).Average(r => r.Cpu.Load) > 5;

        int count = groups.Count, step = 0;
        bool saturated = false;
        var rises = new double[count, MapRounds];     // свой нагрев сверх остального кристалла
        var mutual = new double[count, count];        // [кого грели, кто нагрелся] — среднее по проходам

        for (int round = 0; round < MapRounds; round++)
        {
            for (int n = 0; n < count; n++)
            {
                int i = round % 2 == 0 ? n : count - 1 - n;   // обратный порядок гасит медленный прогрев радиатора
                var group = groups[i];
                string name = $"{group.Name}, проход {round + 1} из {MapRounds}";
                int from = 3 + 87 * step / (MapRounds * count), to = 3 + 87 * (step + 1) / (MapRounds * count);
                step++;

                Measure(meter, mode, $"{name}: остывание", 3, from, from, token);
                double[] before = ReadAll(groups, tjMax), after;
                using (new CpuBurner(logicalCpus: group.LogicalCpus))
                {
                    Measure(meter, mode, $"{name}: нагрев", 3, from, to, token);
                    after = ReadAll(groups, tjMax);
                }

                double[] change = after.Zip(before, (hot, cold) => hot - cold).ToArray();
                rises[i, round] = change[i] - Median(change.Where((_, k) => k != i));
                saturated |= after[i] >= tjMax - 2;
                for (int k = 0; k < count; k++)
                    mutual[i, k] += change[k] / MapRounds;
                Write($"{name}: {before[i]:F1} → {after[i]:F1} °C, сверх остальных {rises[i, round]:+0.0;-0.0;0.0}");
            }
        }

        Write("Взаимный нагрев, °C (строка — кого грели):");
        for (int i = 0; i < count; i++)
        {
            int row = i;
            Write($"  {groups[i].Name}: {string.Join(" ", groups.Select((g, k) => $"{g.Name}:{mutual[row, k]:+0.0;-0.0;0.0}"))}");
        }

        // Полная нагрузка — обычная картина температур, без ограничения частоты для теста
        var full = new double[count];
        _profiles.ReapplyCpu();
        using (new CpuBurner())
        {
            Measure(meter, mode, "Все ядра", 15, 90, 97, token);
            const int samples = 5;
            for (int n = 0; n < samples; n++)
            {
                Measure(meter, mode, "Все ядра, замер", 1, 98, 98, token);
                double[] now = ReadAll(groups, tjMax);
                for (int i = 0; i < count; i++)
                    full[i] += now[i] / samples;
            }
        }
        Write($"Под полной нагрузкой: {string.Join(" ", groups.Select((g, k) => $"{g.Name}:{full[k]:F0}"))}");

        var cores = groups.Select((g, i) => new CoreDto
        {
            Name = g.Name,
            IsPCore = g.IsPCore,
            Column = g.Index / 2,
            Row = g.Index % 2,
            Rise = Math.Round(Median(Rounds(rises, i)), 1),
            LoadTemp = (int)Math.Round(full[i]),
        }).ToList();

        var findings = EvaluateMap(cores, rises);
        if (saturated)
            findings.Add(Info("Одно из ядер дошло до предельной температуры: его нагрев на самом деле ещё больше."));
        if (busy)
            findings.Add(Info("Во время теста работали другие программы, точность ниже. Закройте их и повторите."));
        Publish(findings, "Контакт ровный", "Одно из мест греется сильнее соседей", "Есть место, где тепло уходит заметно хуже", cores);
    }

    private static IEnumerable<double> Rounds(double[,] rises, int core) =>
        Enumerable.Range(0, MapRounds).Select(round => rises[core, round]);

    private static double Median(IEnumerable<double> values)
    {
        double[] sorted = values.Order().ToArray();
        return (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;
    }

    /// <summary>Среднее из пяти чтений: датчик показывает целые градусы.</summary>
    private double[] ReadAll(List<CoreGroup> groups, int tjMax)
    {
        const int samples = 5;
        var result = new double[groups.Count];
        for (int n = 0; n < samples; n++)
        {
            if (n > 0)
                Thread.Sleep(100);
            for (int i = 0; i < groups.Count; i++)
            {
                int temp = CpuTopology.ReadTemp(_msr, groups[i], tjMax)
                           ?? throw new InvalidOperationException($"Датчик ядра {groups[i].Name} не читается.");
                result[i] += (double)temp / samples;
            }
        }
        return result;
    }

    /// <summary>P- и E-ядра сравниваются только между собой: у них разная площадь и мощность.</summary>
    private static List<TestFinding> EvaluateMap(List<CoreDto> cores, double[,] rises)
    {
        foreach (bool isP in new[] { true, false })
        {
            double typical = Median(cores.Where(c => c.IsPCore == isP).Select(c => c.Rise));
            for (int i = 0; i < cores.Count; i++)
            {
                if (cores[i].IsPCore != isP || typical <= 0)
                    continue;
                double lowest = Rounds(rises, i).Min() / typical;   // самый слабый проход: случайный всплеск его не поднимет
                cores[i].Ratio = Math.Round(cores[i].Rise / typical, 2);
                cores[i].Level = lowest >= BadRatio ? TestLevel.Bad : lowest >= WarnRatio ? TestLevel.Warn : TestLevel.Ok;
            }
        }

        var findings = new List<TestFinding>();
        foreach (var core in cores.Where(c => c.Level != TestLevel.Ok).OrderByDescending(c => c.Ratio))
        {
            string text = $"{core.Name} греется на {(core.Ratio - 1) * 100:F0} % сильнее соседей того же типа (+{core.Rise:F1} °C), и так во всех проходах.";
            findings.Add(core.Level == TestLevel.Bad ? Bad(text) : Warn(text));
        }
        if (findings.Count == 0)
            findings.Add(Ok("Ни одно место не выделяется стабильно. Если при этом процессор горячий, слой плох весь целиком или забит радиатор."));

        string[] unsure = cores.Where(c => c.Level == TestLevel.Ok && c.Ratio >= WarnRatio).Select(c => c.Name).ToArray();
        if (unsure.Length > 0)
            findings.Add(Info($"Выделялись не в каждом проходе, это может быть случайность: {string.Join(", ", unsure)}."));

        var hottest = cores.MaxBy(c => c.LoadTemp)!;
        var coldest = cores.Where(c => c.IsPCore == hottest.IsPCore).MinBy(c => c.LoadTemp)!;
        findings.Add(Info($"Под полной нагрузкой: от {coldest.LoadTemp} °C ({coldest.Name}) до {hottest.LoadTemp} °C ({hottest.Name})."));
        return findings;
    }
}
