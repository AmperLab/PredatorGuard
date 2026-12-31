using System.Collections.Concurrent;
using System.Text;
using PredatorGuard.Hardware;
using PredatorGuard.Power;
using PredatorGuard.Shared;
using PredatorGuard.Tools;

namespace PredatorGuard.Acer;

/// <summary>
/// Тесты с нагрузкой на CPU по команде из приложения: самотест, автоподстройка мощности, карта ядер.
/// Одновременно идёт только один. Каждый замер пишется в журнал и в отдельный файл последнего запуска
/// (%ProgramData%\PredatorGuard\selftest.txt, autotune.txt, coremap.txt).
/// От перегрева процессор защищает себя сам: на TjMax он снижает частоту.
/// </summary>
internal sealed partial class TestRunner : IDisposable
{
    private readonly IntelMsr _msr;
    private readonly AcerGaming _gaming;
    private readonly ProfileManager _profiles;
    private readonly SettingsStore _store;
    private readonly Options _options;
    private readonly object _sync = new();
    private readonly ConcurrentDictionary<string, TestDto> _states = new();

    private Thread? _thread;
    private CancellationTokenSource? _cts;
    private StreamWriter? _report;
    private string _kind = "";

    private sealed record Row(CpuSample Cpu, int? CpuFan, int? GpuFan, double? BatteryWatts);

    public TestRunner(IntelMsr msr, AcerGaming gaming, ProfileManager profiles, SettingsStore store, Options options)
    {
        _msr = msr;
        _gaming = gaming;
        _profiles = profiles;
        _store = store;
        _options = options;
    }

    /// <summary>Готовый снимок: объект после публикации не меняется, его можно отдавать другому потоку.</summary>
    public TestDto GetState(string kind) => _states.TryGetValue(kind, out var state) ? state : new TestDto { Kind = kind };

    public void Start(string kind)
    {
        if (kind is not (TestKind.SelfTest or TestKind.Tune or TestKind.CoreMap))
            throw new InvalidOperationException($"Неизвестный тест: {kind}");

        lock (_sync)
        {
            if (_thread is { IsAlive: true })
                throw new InvalidOperationException("Уже идёт другой тест, дождитесь его окончания.");

            _kind = kind;
            if (PowerEvents.GetCurrentSource() != PowerSource.Ac)
            {
                SetState(TestStatus.Failed, "Подключите зарядку: от батареи мощность ограничена, и вывод будет неверным.");
                return;
            }

            _cts?.Dispose();
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _states[kind] = new TestDto { Kind = kind, Status = TestStatus.Running, Stage = "Подготовка…" };
            _thread = new Thread(() => Run(kind, token)) { IsBackground = true, Name = "CpuTest" };
            _thread.Start();
        }
    }

    public bool IsRunning
    {
        get
        {
            lock (_sync)
                return _thread is { IsAlive: true };
        }
    }

    public void Cancel()
    {
        lock (_sync)
            _cts?.Cancel();
    }

    private void Run(string kind, CancellationToken token)
    {
        try
        {
            _report = OpenReport(ReportPath(kind));
            if (kind != TestKind.SelfTest)
                _profiles.HoldCpu();
            switch (kind)
            {
                case TestKind.Tune: RunTune(token); break;
                case TestKind.CoreMap: RunCoreMap(token); break;
                default: RunSelfTest(token); break;
            }
        }
        catch (OperationCanceledException)
        {
            Write("Остановлено.");
            SetState(TestStatus.Cancelled, "Тест остановлен.");
        }
        catch (Exception ex)   // поток теста: необработанное исключение уронило бы демон
        {
            Write(ex.Message);
            SetState(TestStatus.Failed, ex.Message);
        }
        finally
        {
            // подстройка и карта меняют лимиты и частоту на время теста — вернуть то, что задано в настройках
            _profiles.ReleaseCpu();
            _report?.Dispose();
            _report = null;
        }
    }

    // ── Общее для тестов ─────────────────────────────────────────────────────

    /// <summary>Подождать секунду, снять показания, записать их и обновить ход теста.</summary>
    private Row Next(CpuMeter meter, ThermalProfile mode, string stage, int progress, CancellationToken token)
    {
        if (token.WaitHandle.WaitOne(1000))
            throw new OperationCanceledException();
        if (!meter.TryRead(out var cpu))
            throw new InvalidOperationException("Датчики процессора не читаются.");
        if (cpu.Seconds > 5)
            throw new InvalidOperationException("Тест прерван: компьютер засыпал или завис. Запустите ещё раз.");
        if (PowerEvents.GetCurrentSource() != PowerSource.Ac)
            throw new InvalidOperationException("Тест прерван: отключилась зарядка.");
        if (_gaming.GetProfile() != mode)
            throw new InvalidOperationException("Тест прерван: во время него сменился режим.");

        var row = new Row(cpu, _gaming.ReadSensor(AcerGaming.SensorCpuFan), _gaming.ReadSensor(AcerGaming.SensorGpuFan),
            PowerDiag.BatteryWatts());

        string flags = $"{(cpu.Thermal ? " ТРОТТЛИНГ" : "")}{(cpu.PowerLimited ? " ЛИМИТ_МОЩНОСТИ" : "")}";
        Write($"{stage}: {cpu.Load,3:F0} %, {cpu.Watts,5:F1} Вт, {cpu.PackageTemp,3} °C, " +
              $"вентиляторы {row.CpuFan?.ToString() ?? "—"}/{row.GpuFan?.ToString() ?? "—"}{flags}");

        _states[_kind] = new TestDto
        {
            Kind = _kind,
            Status = TestStatus.Running,
            Stage = stage,
            Progress = Math.Clamp(progress, 1, 99),
            Watts = cpu.Watts,
            Temp = cpu.PackageTemp,
            FanRpm = row.CpuFan,
        };
        return row;
    }

    private List<Row> Measure(CpuMeter meter, ThermalProfile mode, string stage, int seconds, int fromPercent, int toPercent, CancellationToken token)
    {
        var rows = new List<Row>();
        meter.TryRead(out _);   // начать новый интервал
        for (int i = 1; i <= seconds; i++)
            rows.Add(Next(meter, mode, $"{stage} {i}/{seconds}", fromPercent + (toPercent - fromPercent) * i / seconds, token));
        return rows;
    }

    private int ReadTjMax() =>
        _msr.TryRead(IntelMsr.IA32_TEMPERATURE_TARGET, out ulong raw) ? (int)((raw >> 16) & 0xFF) : 100;

    private void Publish(List<TestFinding> findings, string okTitle, string warnTitle, string badTitle, List<CoreDto>? cores = null)
    {
        bool bad = findings.Exists(f => f.Level == TestLevel.Bad);
        bool warn = findings.Exists(f => f.Level == TestLevel.Warn);
        string title = bad ? badTitle : warn ? warnTitle : okTitle;

        Write($"Итог: {title}");
        foreach (var finding in findings)
            Write($"  [{finding.Level}] {finding.Text}");

        _states[_kind] = new TestDto
        {
            Kind = _kind,
            Status = TestStatus.Done,
            Progress = 100,
            Level = bad ? TestLevel.Bad : warn ? TestLevel.Warn : TestLevel.Ok,
            Title = title,
            Findings = findings,
            Cores = cores ?? [],
            ReportPath = ReportPath(_kind),
        };
    }

    private void SetState(string status, string title) =>
        _states[_kind] = new TestDto { Kind = _kind, Status = status, Title = title };

    private static TestFinding Ok(string text) => new() { Level = TestLevel.Ok, Text = text };
    private static TestFinding Info(string text) => new() { Level = TestLevel.Info, Text = text };
    private static TestFinding Warn(string text) => new() { Level = TestLevel.Warn, Text = text };
    private static TestFinding Bad(string text) => new() { Level = TestLevel.Bad, Text = text };

    private void Write(string text)
    {
        Log.Info($"[{_kind}] {text}");
        try { _report?.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {text}"); }
        catch (IOException) { /* отдельный отчёт не критичен, всё есть в журнале */ }
    }

    private static string ReportPath(string kind) => Path.Combine(Log.LogDirectory, kind switch
    {
        TestKind.Tune => "autotune.txt",
        TestKind.CoreMap => "coremap.txt",
        _ => "selftest.txt",
    });

    private static StreamWriter? OpenReport(string path)
    {
        try
        {
            return new StreamWriter(path, append: false, Encoding.UTF8) { AutoFlush = true };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"{Path.GetFileName(path)} не создан: {ex.Message}");
            return null;
        }
    }

    public void Dispose()
    {
        Cancel();
        _thread?.Join(8000);   // тест должен успеть вернуть лимиты
        _cts?.Dispose();
    }
}
