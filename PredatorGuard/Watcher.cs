using System.Diagnostics;
using PredatorGuard.Acer;
using PredatorGuard.Hardware;
using PredatorGuard.Power;

namespace PredatorGuard;

/// <summary>
/// Резидентный режим (--watch), запускается заданием планировщика при загрузке.
///
/// Работает по событиям, а не по таймеру:
///  • Windows сама сообщает о смене AC/батарея и о выходе из сна (PowerEvents);
///  • WMI сообщает о нажатии кнопки режима (ModeKeyListener, --mode-key);
///  • страховочная проверка бита LOCK — редко (раз в 5 минут), если уведомления питания доступны.
/// Если уведомления питания недоступны, остаётся старый опрос с интервалом --interval.
///
/// Бит LOCK в MSR 0x610 живёт до сброса CPU. После гибернации и «быстрого запуска» BIOS заново инициализирует
/// 0x610 — блокировка и лимиты пропадают; поэтому после выхода из сна блокировка проверяется и при необходимости
/// ставится заново.
/// </summary>
public static class Watcher
{
    private const string MutexName = @"Global\PredatorGuard.Watch";
    private static readonly TimeSpan SafetyCheckInterval = TimeSpan.FromMinutes(5);

    public static int Run(Options options)
    {
        Log.EnableFile();

        Mutex? mutex = null;
        bool created;
        try
        {
            mutex = new Mutex(initiallyOwned: true, MutexName, out created);
        }
        catch (UnauthorizedAccessException)
        {
            created = false; // мьютекс создан экземпляром под SYSTEM
        }
        if (!created)
        {
            mutex?.Dispose();
            Log.Warn("Экземпляр --watch уже запущен (задание планировщика?).");
            return 0;
        }
        using var mutexScope = mutex;

        using var cts = new CancellationTokenSource();
        void Stop() { try { cts.Cancel(); } catch (ObjectDisposedException) { } }
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; Stop(); };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Stop();

        Log.Info($"Watch: {(options.LockOnly ? "lock-only" : $"профиль {options.Profile.Name}")}" +
                 $", от батареи: {(options.BatteryPlanProfile?.Name ?? "как от сети")}" +
                 $"{(options.AcThermal is { } a ? $", Acer от сети: {a}" : "")}" +
                 $"{(options.DcThermal is { } d ? $", Acer от батареи: {d}" : "")}" +
                 $"{(options.ModeKey ? ", кнопка режима" : "")}");

        // Драйвер PawnIO может появиться позже задания планировщика (при загрузке гонка за службы):
        // сначала пробуем сами запустить службу PawnIO, затем ждём — 5 с первые 2 минуты, потом по 15 с (~11 минут всего).
        IntelMsr? msr = null;
        const int maxAttempts = 60;
        bool repairTried = false;
        for (int attempt = 1; attempt <= maxAttempts && !cts.IsCancellationRequested; attempt++)
        {
            try
            {
                msr = IntelMsr.Open();
                break;
            }
            catch (PawnIoException ex)
            {
                if (attempt <= 24 || attempt % 4 == 0)
                    Log.Warn($"PawnIO недоступен (попытка {attempt}/{maxAttempts}): {ex.Message}");

                // ERROR_FILE_NOT_FOUND / ERROR_PATH_NOT_FOUND — устройство ещё не создано
                if (ex.Win32Error is 2 or 3)
                {
                    // 1) попросить PnP пересканировать устройства (запустит узел, если он есть, но не стартовал)
                    if (attempt <= 3 || attempt % 6 == 0)
                        TryStartPawnIoService();

                    // 2) узла нет совсем (напр. после переустановки Windows) — один раз переустановить драйвер
                    //    из кэшированного установщика (его кладёт --install / --setup-driver)
                    if (attempt == 4 && !repairTried)
                    {
                        repairTried = true;
                        DriverSetup.RepairFromCache();
                    }
                }

                cts.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(attempt <= 24 ? 5 : 15));
            }
        }

        if (msr is null)
        {
            Log.Error("PawnIO так и не стал доступен — выход.");
            return 1;
        }

        using (msr)
        {
            var engine = new GuardEngine(msr) { NoLock = options.NoLock };
            bool enforcePlan = !options.LockOnly && !options.NoPlan && !options.NoEnforcePlan;

            ApplyOnce(engine, options);   // лимиты и LOCK — сразу; EPP и частоту затем уточнит режим Acer

            using var acer = AcerSession.TryStart(options, msr);
            using var clamp = acer is not null ? new PowerClampWatch(msr, acer) : null;
            using var power = PowerEvents.TryStart();
            using var never = new ManualResetEvent(false);

            if (power is null)
                Log.Warn($"Событий питания нет — резервный опрос каждые {options.IntervalSeconds} с.");
            else
                Log.Ok("Уведомления питания Windows подключены (опроса нет).");

            acer?.StartupRev(cts.Token);
            acer?.ApplyForSource(PowerEvents.GetCurrentSource());

            WaitHandle[] handles =
            [
                cts.Token.WaitHandle,
                (WaitHandle?)power?.Signal ?? never,
                (WaitHandle?)acer?.KeySignal ?? never,
            ];

            int timeoutMs = power is null
                ? options.IntervalSeconds * 1000
                : (int)SafetyCheckInterval.TotalMilliseconds;

            int consecutiveFailures = 0;

            while (true)
            {
                int index = WaitHandle.WaitAny(handles, timeoutMs);
                if (index == 0)
                    break;

                bool recheck = index == WaitHandle.WaitTimeout;

                try
                {
                    if (index == 1 && power is not null)
                    {
                        var (sourceChanged, resumed) = power.Take();

                        if (resumed)
                        {
                            Log.Info("Выход из сна/гибернации.");
                            // дать системе и EC «устояться» после пробуждения
                            if (cts.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(3)))
                                break;
                            recheck = true;
                        }

                        if (sourceChanged || resumed)
                        {
                            var source = PowerEvents.GetCurrentSource();
                            if (sourceChanged)
                                Log.Info($"Источник питания: {source}");
                            acer?.ApplyForSource(source);
                            recheck = true;
                        }
                    }
                    else if (index == 2)
                    {
                        acer?.CycleProfile();
                    }

                    if (recheck)
                        CheckLockAndPlan(engine, options, acer, enforcePlan, ref consecutiveFailures, cts.Token);
                }
                catch (Exception ex)
                {
                    Log.Error($"Watch: {ex.GetType().Name}: {ex.Message}");
                }
            }

            Log.Info("Watch остановлен.");
        }

        return 0;
    }

    private static void CheckLockAndPlan(GuardEngine engine, Options options, AcerSession? acer, bool enforcePlan,
        ref int consecutiveFailures, CancellationToken token)
    {
        if (options.NoLock)
        {
            acer?.SyncLimits();
        }
        else if (!engine.IsLocked())
        {
            Log.Warn("Блокировка MSR 0x610 пропала (выход из сна/гибернации или сброс) — применяю заново.");
            int rc = ApplyOnce(engine, options, acer?.CurrentPlan());
            consecutiveFailures = rc == 0 ? 0 : consecutiveFailures + 1;

            // Не спамить лог, если блокировка не встаёт вообще (напр. гипервизор режет запись)
            if (consecutiveFailures >= 3)
            {
                Log.Error("Три неудачи подряд — следующая попытка через 5 минут.");
                token.WaitHandle.WaitOne(TimeSpan.FromMinutes(5));
                consecutiveFailures = 0;
            }
        }

        if (enforcePlan && acer is not null)
        {
            acer.SyncPlan();
        }
        else if (enforcePlan && PowerPlan.SchemeExists(PowerPlan.OwnScheme))
        {
            Guid active = PowerPlan.GetActiveScheme();
            if (active != PowerPlan.OwnScheme)
            {
                Log.Warn($"Схема питания сменена на «{PowerPlan.GetSchemeName(active)}» — возвращаю «{PowerPlan.OwnSchemeName}».");
                var plan = ModePlan.For(ModePlan.ModeFor(options.Profile), options.Profile);
                PowerPlan.Apply(plan, options.BatteryPlanProfile ?? plan);
            }
        }
    }

    /// <summary>
    /// PawnIO — PnP-драйвер: устройство \Device\PawnIO создаётся в AddDevice, когда PnP запускает корневой узел
    /// Root\PawnIO. Просто «sc start PawnIO» загружает драйвер, но узел не стартует и устройства нет.
    /// Поэтому просим PnP пересканировать устройства (pnputil /scan-devices) — это запускает узел, если он
    /// не отключён и не в ошибке.
    /// </summary>
    private static void TryStartPawnIoService()
    {
        RunTool("pnputil.exe", "/scan-devices", "pnputil /scan-devices");
    }

    private static void RunTool(string exe, string args, string label)
    {
        try
        {
            var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, exe), args)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var process = Process.Start(psi);
            if (process is null)
                return;

            if (!process.WaitForExit(15_000))
            {
                Log.Warn($"{label}: нет ответа за 15 с.");
                return;
            }

            Log.Info($"{label}: код {process.ExitCode} (0 — успех, 5 — нет прав)");
        }
        catch (Exception ex)
        {
            Log.Warn($"{label} не выполнен: {ex.Message}");
        }
    }

    private static int ApplyOnce(GuardEngine engine, Options options, PowerProfile? plan = null) =>
        options.LockOnly
            ? engine.LockOnly()
            : engine.Apply(options.Profile, !options.NoPlan, options.Force, options.BatteryPlanProfile, plan);
}
