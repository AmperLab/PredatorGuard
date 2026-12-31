using System.Runtime.Intrinsics.X86;
using PredatorGuard.Native;

namespace PredatorGuard.Hardware;

/// <summary>P-ядро либо кластер из четырёх E-ядер: у них общий L2 и одно место на кристалле.</summary>
internal sealed record CoreGroup(string Name, bool IsPCore, int Index, IReadOnlyList<int> LogicalCpus);

/// <summary>
/// Какие логические процессоры относятся к какому ядру — из CPUID, а не по порядковому номеру.
/// </summary>
internal static class CpuTopology
{
    /// <summary>Выполняется на вызывающем потоке: он по очереди привязывается к каждому логическому процессору.</summary>
    public static List<CoreGroup> Read()
    {
        var cpus = new List<(int Logical, bool IsPCore, int Group)>();
        for (int i = 0; i < Math.Min(Environment.ProcessorCount, 64); i++)
        {
            int logical = i;
            RunOn(logical, () =>
            {
                int coreType = X86Base.CpuId(0x1A, 0).Eax >>> 24;        // 0x40 — P (Core), 0x20 — E (Atom)
                int apicId = X86Base.CpuId(0x0B, 0).Edx;                 // x2APIC: P-ядро и кластер E занимают по 8 номеров
                cpus.Add((logical, coreType != 0x20, apicId >> 3));
                return 0;
            });
        }

        var result = new List<CoreGroup>();
        foreach (bool isP in new[] { true, false })
        {
            int index = 0;
            foreach (var group in cpus.Where(c => c.IsPCore == isP).GroupBy(c => c.Group).OrderBy(g => g.Key))
            {
                result.Add(new CoreGroup(isP ? $"P{index}" : $"E{index * 4}–{index * 4 + 3}", isP, index,
                    group.Select(c => c.Logical).ToList()));
                index++;
            }
        }
        return result;
    }

    /// <summary>Выполнить действие на заданном логическом процессоре и вернуть потоку прежнюю привязку.</summary>
    public static T RunOn<T>(int logicalCpu, Func<T> action)
    {
        nuint previous = Kernel32.SetThreadAffinityMask(Kernel32.GetCurrentThread(), (nuint)1 << logicalCpu);
        if (previous == 0)
            throw new InvalidOperationException($"Не удалось привязать поток к процессору {logicalCpu}.");
        try
        {
            return action();
        }
        finally
        {
            Kernel32.SetThreadAffinityMask(Kernel32.GetCurrentThread(), previous);
        }
    }

    /// <summary>Температура группы, °C (для кластера E — самое горячее ядро); null — датчик не читается.</summary>
    public static int? ReadTemp(IntelMsr msr, CoreGroup group, int tjMax)
    {
        int? hottest = null;
        foreach (int cpu in group.LogicalCpus)
        {
            // MSR 0x19C у каждого ядра свой: читать нужно, находясь на этом ядре
            ulong? raw = RunOn<ulong?>(cpu, () => msr.TryRead(IntelMsr.IA32_THERM_STATUS, out ulong v) ? v : null);
            if (raw is { } value && (value & (1UL << 31)) != 0)          // бит 31 — показание действительно
            {
                int temp = tjMax - (int)((value >> 16) & 0x7F);
                hottest = hottest is { } h ? Math.Max(h, temp) : temp;
            }
        }
        return hottest;
    }
}
