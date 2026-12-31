using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using PredatorGuard.Native;

namespace PredatorGuard.Tools;

/// <summary>Нагрузка на CPU для тестов. Потоки с пониженным приоритетом, чтобы система оставалась отзывчивой.</summary>
internal sealed class CpuBurner : IDisposable
{
    private const int CounterStride = 16;    // счётчики потоков в разных строках кэша, чтобы не мешали друг другу

    private static double _sink;             // результат куда-то сохраняем, иначе JIT вправе выбросить вычисления

    private readonly CancellationTokenSource _cts = new();
    private readonly Thread[] _threads;
    private readonly long[] _counters;

    /// <param name="threads">Сколько потоков; null — по одному на каждый логический процессор.</param>
    /// <param name="logicalCpus">К каким логическим процессорам привязать (по потоку на каждый); null — не привязывать.</param>
    public CpuBurner(int? threads = null, IReadOnlyList<int>? logicalCpus = null)
    {
        // фоновому процессу Windows может снизить частоту (EcoQoS) — это выглядело бы как ограничение мощности
        Kernel32.SetPowerThrottling(systemManaged: false);

        var token = _cts.Token;
        _threads = new Thread[logicalCpus?.Count ?? threads ?? Environment.ProcessorCount];
        _counters = new long[_threads.Length * CounterStride];
        for (int i = 0; i < _threads.Length; i++)
        {
            int slot = i * CounterStride;
            int? cpu = logicalCpus?[i];
            _threads[i] = new Thread(() =>
            {
                if (cpu is { } logical)
                    Kernel32.SetThreadAffinityMask(Kernel32.GetCurrentThread(), (nuint)1 << logical);
                Volatile.Write(ref _sink, Burn(_counters, slot, token));
            })
            {
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal,
                Name = "TestLoad",
            };
            _threads[i].Start();
        }
    }

    /// <summary>Сколько порций вычислений выполнено всеми потоками: разность за секунду — скорость процессора.</summary>
    public long Work
    {
        get
        {
            long sum = 0;
            for (int i = 0; i < _counters.Length; i += CounterStride)
                sum += Volatile.Read(ref _counters[i]);
            return sum;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static double Burn(long[] counters, int slot, CancellationToken token)
    {
        if (!Fma.IsSupported)
        {
            double x = 1.5;
            while (!token.IsCancellationRequested)
            {
                for (int i = 0; i < 1_000_000; i++)
                    x = x * 0.999999 + 1e-6;
                Volatile.Write(ref counters[slot], counters[slot] + 1);
            }
            return x;
        }

        // x → 1, значения не растут и не вырождаются
        var k = Vector256.Create(0.999999);
        var c = Vector256.Create(1e-6);
        Vector256<double> a0 = Vector256.Create(1.1), a1 = Vector256.Create(1.2), a2 = Vector256.Create(1.3), a3 = Vector256.Create(1.4),
            a4 = Vector256.Create(1.5), a5 = Vector256.Create(1.6), a6 = Vector256.Create(1.7), a7 = Vector256.Create(1.8);

        while (!token.IsCancellationRequested)
        {
            for (int i = 0; i < 200_000; i++)
            {
                a0 = Fma.MultiplyAdd(a0, k, c);
                a1 = Fma.MultiplyAdd(a1, k, c);
                a2 = Fma.MultiplyAdd(a2, k, c);
                a3 = Fma.MultiplyAdd(a3, k, c);
                a4 = Fma.MultiplyAdd(a4, k, c);
                a5 = Fma.MultiplyAdd(a5, k, c);
                a6 = Fma.MultiplyAdd(a6, k, c);
                a7 = Fma.MultiplyAdd(a7, k, c);
            }
            Volatile.Write(ref counters[slot], counters[slot] + 1);
        }
        return Vector256.Sum(a0 + a1 + a2 + a3 + a4 + a5 + a6 + a7);
    }

    public void Dispose()
    {
        _cts.Cancel();
        foreach (var thread in _threads)
            thread.Join(2000);
        _cts.Dispose();
        Kernel32.SetPowerThrottling(systemManaged: true);
    }
}
