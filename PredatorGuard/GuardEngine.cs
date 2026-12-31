using System.Diagnostics;
using PredatorGuard.Acer;
using PredatorGuard.Hardware;
using PredatorGuard.Power;

namespace PredatorGuard;

/// <summary>
/// Логика оригинального PredatorGuard, перенесённая на PawnIO + Power Management API.
///
///   Оригинал (WinRing0)                 →  Здесь
///   0x770 IA32_PM_ENABLE (запись)       →  проверка CPUID; HWP включает сама Windows (intelppm)
///   0x774 IA32_HWP_REQUEST (все потоки) →  схема питания: EPP, мин./макс. состояние (P и E ядра)
///   0x1AD TURBO_RATIO_LIMIT (запись)    →  схема питания: PROCFREQMAX / PROCFREQMAX1
///   0x610 PKG_POWER_LIMIT + LOCK        →  0x610 + LOCK через подписанный модуль PawnIO IntelMSR
/// </summary>
public sealed class GuardEngine(IntelMsr msr)
{
    /// <summary>Для проверки: записать PL1/PL2, не взводя LOCK.</summary>
    public bool NoLock { get; init; }

    // ─────────────────────────────────────────── Apply ───

    /// <param name="plan">EPP и частота от сети; null — значения режима Acer, который соответствует профилю.</param>
    public int Apply(PowerProfile profile, bool applyPlan, bool force, PowerProfile? batteryProfile = null, PowerProfile? plan = null)
    {
        plan ??= ModePlan.For(ModePlan.ModeFor(profile), profile);

        Log.Line($"── Профиль: {profile.Name} ─────────────────────────────");
        Log.Line($"  PL1: {profile.PL1Watts:F1} W   PL2: {profile.PL2Watts:F1} W");
        Log.Line($"  Speed Shift: EPP {plan.EppPercent} %, потолок {(plan.MaxFrequencyMHz == 0 ? "сток" : $"{plan.MaxFrequencyMHz} МГц")}");
        Log.Line();

        if (!PreflightChecks(force, out var units))
            return 1;

        int errors = 0;

        // [1/5] HWP
        if (CpuInfo.HwpSupported)
            Log.Ok($"[1/5] HWP (Speed Shift): поддерживается{(CpuInfo.HwpEppSupported ? ", EPP есть" : "")} — включается Windows автоматически");
        else
            Log.Warn("[1/5] HWP не поддерживается CPU — EPP работать не будет, остальные шаги выполняются");

        // [2/5] + [3/5] Speed Shift и потолок частоты через схему питания
        if (applyPlan)
        {
            try
            {
                var dcProfile = batteryProfile ?? plan;
                var result = PowerPlan.Apply(plan, dcProfile);
                string where = result.Target == PowerPlan.Target.OwnScheme
                    ? $"схема «{PowerPlan.OwnSchemeName}» активирована"
                    : $"изменена активная схема «{PowerPlan.GetSchemeName(result.Scheme)}» (свою создать не удалось)";
                Log.Ok($"[2/5] Speed Shift: от сети EPP {plan.EppPercent} %, от батареи EPP {dcProfile.EppPercent} % ({dcProfile.Name}); мин. {plan.MinStatePercent} %, P- и E-ядра — {where}");
                Log.Ok($"[3/5] Потолок частоты: от сети {plan.MaxFrequencyMHz} МГц, от батареи {dcProfile.MaxFrequencyMHz} МГц (PROCFREQMAX/PROCFREQMAX1){StockTurboNote()}");
            }
            catch (Exception ex)
            {
                Log.Error($"[2/5] Схема электропитания: {ex.Message}");
                Log.Error("[3/5] Потолок частоты не применён");
                errors++;
            }
        }
        else
        {
            Log.Line("[2/5] Speed Shift: пропущено (--no-plan)");
            Log.Line("[3/5] Потолок частоты: пропущено (--no-plan)");
        }

        // [4/5] PL1/PL2 + LOCK — последним, как в оригинале
        if (!WritePowerLimitLocked(profile, units))
            errors++;

        // [5/5] Финальная проверка
        if (!msr.TryRead(IntelMsr.MSR_PKG_POWER_LIMIT, out ulong final, out int err))
        {
            Log.Error($"[5/5] Не удалось прочитать MSR 0x610: {PawnIoModule.Win32Message(err)}");
            return 1;
        }

        if (NoLock)
        {
            Log.Line("Записано без LOCK: лимиты можно менять на ходу.");
            return errors == 0 ? 0 : 1;
        }

        bool locked = PowerLimit.IsLocked(final);
        bool matches = PowerLimit.Matches(final, profile.BuildLockedPowerLimit());
        Log.Line();
        if (locked && matches && errors == 0)
        {
            Log.Ok($"[5/5] Профиль «{profile.Name}» применён, MSR 0x610 ЗАБЛОКИРОВАН до перезагрузки.");
            Log.Line("      PredatorSense больше не может менять PL1/PL2 через MSR.");
            return 0;
        }
        if (locked)
        {
            Log.Warn($"[5/5] Частично: ошибок {errors}{(matches ? "" : ", значения в 0x610 отличаются от профиля")}. Блокировка активна.");
            return 1;
        }
        Log.Error("[5/5] Бит LOCK не установлен — защита НЕ активна.");
        return 1;
    }

    private bool WritePowerLimitLocked(PowerProfile profile, RaplUnits units)
    {
        ulong expected = profile.BuildLockedPowerLimit();
        if (NoLock) expected &= ~PowerLimit.LockBit;

        if (!msr.TryRead(IntelMsr.MSR_PKG_POWER_LIMIT, out ulong current, out int err))
        {
            Log.Error($"[4/5] Чтение MSR 0x610: {PawnIoModule.Win32Message(err)}");
            return false;
        }

        if (PowerLimit.IsLocked(current))
        {
            if (PowerLimit.Matches(current, expected))
            {
                Log.Ok("[4/5] MSR 0x610 уже заблокирован со значениями профиля");
                return true;
            }
            Log.Error("[4/5] MSR 0x610 уже заблокирован с ДРУГИМИ значениями (BIOS или предыдущий запуск).");
            Log.Error($"      Сейчас: PL1 {PowerLimit.Describe((uint)current, units)}");
            Log.Error($"              PL2 {PowerLimit.Describe((uint)(current >> 32), units)}");
            Log.Error("      Бит LOCK снимается только перезагрузкой.");
            return false;
        }

        if (!msr.TryWrite(IntelMsr.MSR_PKG_POWER_LIMIT, expected, out err))
        {
            Log.Error($"[4/5] Запись MSR 0x610: {PawnIoModule.Win32Message(err)}");
            return false;
        }

        if (!msr.TryRead(IntelMsr.MSR_PKG_POWER_LIMIT, out ulong verify, out err))
        {
            Log.Warn($"[4/5] Записано, но проверка не удалась: {PawnIoModule.Win32Message(err)}");
            return false;
        }

        if (!NoLock && !PowerLimit.IsLocked(verify))
        {
            Log.Error("[4/5] Бит LOCK не применился (возможно, регистр контролирует BIOS / гипервизор).");
            return false;
        }

        if (!PowerLimit.Matches(verify, expected))
        {
            Log.Warn($"[4/5] Заблокировано, но CPU скорректировал значения: 0x{verify:X16} (ожидалось 0x{expected:X16})");
            return false;
        }

        Log.Ok($"[4/5] MSR 0x610 = 0x{verify:X16} — PL1 {profile.PL1Watts:F0} W / PL2 {profile.PL2Watts:F0} W, {(NoLock ? "без LOCK" : "LOCKED")}");
        return true;
    }

    private bool PreflightChecks(bool force, out RaplUnits units)
    {
        units = RaplUnits.Default;

        if (!CpuInfo.IsIntel)
        {
            Log.Error($"Нужен процессор Intel, обнаружен: {CpuInfo.Vendor} {CpuInfo.Brand}");
            return false;
        }

        if (!CpuInfo.IsRaptorLakeHx)
        {
            if (!force)
            {
                Log.Error($"Профили откалиброваны под Raptor Lake HX (i9-14900HX), обнаружен: {CpuInfo.Brand}");
                Log.Error("Если уверены — добавьте --force.");
                return false;
            }
            Log.Warn($"--force: применяю профиль на {CpuInfo.Brand}");
        }
        else if (!CpuInfo.Is14900Hx)
        {
            Log.Warn($"Профили сняты с i9-14900HX, у вас {CpuInfo.Brand} — лимиты мощности подходят, частоты выше вашего максимума просто не достигаются.");
        }

        if (!msr.TryRead(IntelMsr.MSR_RAPL_POWER_UNIT, out ulong unitRaw, out int err))
        {
            Log.Error($"Чтение MSR 0x606 (RAPL_POWER_UNIT): {PawnIoModule.Win32Message(err)}");
            return false;
        }

        units = RaplUnits.FromMsr(unitRaw);
        if (units.PowerExponent != PowerProfile.ExpectedPowerUnitExponent)
        {
            Log.Error($"Единица мощности RAPL = 1/{1 << units.PowerExponent} Вт, а профили закодированы в 1/8 Вт. Запись отменена.");
            return false;
        }

        return true;
    }

    private string StockTurboNote()
    {
        if (!msr.TryRead(IntelMsr.MSR_TURBO_RATIO_LIMIT, out ulong turbo))
            return "";
        byte max = 0;
        for (int i = 0; i < 8; i++)
            max = Math.Max(max, (byte)(turbo >> (i * 8)));
        return max > 0 ? $"; стоковый турбо в 0x1AD: до {max}x" : "";
    }

    // ─────────────────────────────────────────── Lock only ───

    public int LockOnly()
    {
        Log.Line("── Только блокировка ──────────────────────────────");

        if (!msr.TryRead(IntelMsr.MSR_PKG_POWER_LIMIT, out ulong current, out int err))
        {
            Log.Error($"Чтение MSR 0x610: {PawnIoModule.Win32Message(err)}");
            return 1;
        }

        var units = msr.TryRead(IntelMsr.MSR_RAPL_POWER_UNIT, out ulong u) ? RaplUnits.FromMsr(u) : RaplUnits.Default;

        if (PowerLimit.IsLocked(current))
        {
            Log.Ok("MSR 0x610 уже заблокирован (бит 63). Лимиты защищены до перезагрузки.");
            return 0;
        }

        if (!msr.TryWrite(IntelMsr.MSR_PKG_POWER_LIMIT, current | PowerLimit.LockBit, out err))
        {
            Log.Error($"Запись MSR 0x610 с битом LOCK: {PawnIoModule.Win32Message(err)}");
            return 1;
        }

        if (!msr.TryRead(IntelMsr.MSR_PKG_POWER_LIMIT, out ulong verify, out err))
        {
            Log.Warn("LOCK записан, но проверочное чтение не удалось.");
            return 1;
        }

        if (!PowerLimit.IsLocked(verify))
        {
            Log.Error("Бит LOCK не применился. Возможно, MSR контролирует BIOS.");
            return 1;
        }

        Log.Ok($"MSR 0x610 ЗАБЛОКИРОВАН на текущих значениях:");
        Log.Line($"  PL1 {PowerLimit.Describe((uint)verify, units)}");
        Log.Line($"  PL2 {PowerLimit.Describe((uint)(verify >> 32), units)}");
        return 0;
    }

    public bool IsLocked() =>
        msr.TryRead(IntelMsr.MSR_PKG_POWER_LIMIT, out ulong v) && PowerLimit.IsLocked(v);

    // ─────────────────────────────────────────── Monitor ───

    /// <summary>Раз в секунду читает 0x610 и потребление: видно, переписывает ли кто-то лимиты. Выход — Ctrl+C.</summary>
    public int Monitor()
    {
        var units = msr.TryRead(IntelMsr.MSR_RAPL_POWER_UNIT, out ulong u) ? RaplUnits.FromMsr(u) : RaplUnits.Default;
        ulong last = 0, energy = 0;
        var sw = Stopwatch.StartNew();
        double peak = 0;

        for (int tick = 0; ; tick++)
        {
            if (!msr.TryRead(IntelMsr.MSR_PKG_POWER_LIMIT, out ulong pl) ||
                !msr.TryRead(IntelMsr.MSR_PKG_ENERGY_STATUS, out ulong e))
                return 1;

            double watts = tick == 0 ? 0 : ((e - energy) & 0xFFFF_FFFF) * units.EnergyUnit / sw.Elapsed.TotalSeconds;
            energy = e;
            sw.Restart();
            peak = Math.Max(peak, watts);

            if (pl != last)
            {
                Log.Warn($"{DateTime.Now:HH:mm:ss} 0x610 = 0x{pl:X16}  PL1 {PowerLimit.Describe((uint)pl, units)}  PL2 {PowerLimit.Describe((uint)(pl >> 32), units)}");
                last = pl;
            }
            if (tick % 10 == 9)
            {
                Log.Line($"{DateTime.Now:HH:mm:ss} пик за 10 с: {peak:F0} Вт");
                peak = 0;
            }
            Thread.Sleep(1000);
        }
    }

    // ─────────────────────────────────────────── Unlock ───

    public int Unlock()
    {
        Log.Line("── Разблокировка ──────────────────────────────────");
        if (!msr.TryRead(IntelMsr.MSR_PKG_POWER_LIMIT, out ulong current, out int err))
        {
            Log.Error($"Чтение MSR 0x610: {PawnIoModule.Win32Message(err)}");
            return 1;
        }
        if (!PowerLimit.IsLocked(current))
        {
            Log.Ok("MSR 0x610 не заблокирован.");
            return 0;
        }
        Log.Line("Бит LOCK в MSR 0x610 — аппаратный write-once: снимается только перезагрузкой.");
        Log.Line("Чтобы разблокировать: PredatorGuard.exe --uninstall, затем перезагрузка.");
        return 0;
    }

    // ─────────────────────────────────────────── Status ───

    public int Status()
    {
        Log.Line("── Система ────────────────────────────────────────");
        Log.Line($"  CPU:    {CpuInfo.Brand}");
        Log.Line($"  HWP:    {(CpuInfo.HwpSupported ? "поддерживается" : "нет")}, EPP: {(CpuInfo.HwpEppSupported ? "да" : "нет")}, гибрид P+E: {(CpuInfo.IsHybrid ? "да" : "нет")}");
        Log.Line($"  PawnIO: {PawnIoModule.InstalledVersion?.ToString() ?? "версия неизвестна"}, модуль IntelMSR: {msr.ModuleSource}");

        var units = msr.TryRead(IntelMsr.MSR_RAPL_POWER_UNIT, out ulong u) ? RaplUnits.FromMsr(u) : RaplUnits.Default;
        Log.Line($"  RAPL:   мощность 1/{1 << units.PowerExponent} Вт, энергия 1/{1 << units.EnergyExponent} Дж, время 1/{1 << units.TimeExponent} с");

        Log.Line();
        Log.Line("── MSR 0x610 PKG_POWER_LIMIT ──────────────────────");
        if (msr.TryRead(IntelMsr.MSR_PKG_POWER_LIMIT, out ulong pl, out int err))
        {
            Log.Line($"  Raw:  0x{pl:X16}");
            Log.Line($"  PL1: {PowerLimit.Describe((uint)pl, units)}");
            Log.Line($"  PL2: {PowerLimit.Describe((uint)(pl >> 32), units)}");
            if (PowerLimit.IsLocked(pl)) Log.Ok("  LOCK (бит 63): ЗАБЛОКИРОВАН");
            else Log.Warn("  LOCK (бит 63): не заблокирован — PredatorSense может менять лимиты");

            var matches = PowerProfile.All.Values
                .Where(p => PowerLimit.Matches(pl, p.BuildLockedPowerLimit()))
                .Select(p => p.Name)
                .ToArray();
            if (matches.Length > 0) Log.Line($"  PL1/PL2 совпадают с профилем: {string.Join(" / ", matches)}");
        }
        else
        {
            Log.Error($"  Ошибка чтения: {PawnIoModule.Win32Message(err)}");
        }

        if (msr.TryRead(IntelMsr.MSR_PKG_POWER_INFO, out ulong info))
            Log.Line($"  TDP (0x614): {(info & 0x7FFF) * units.PowerUnit:F1} W");

        Log.Line();
        Log.Line("── Частоты ────────────────────────────────────────");
        if (msr.TryRead(IntelMsr.MSR_PLATFORM_INFO, out ulong plat))
        {
            byte baseRatio = (byte)(plat >> 8);
            Log.Line($"  Базовый множитель (0xCE): {baseRatio}x ({baseRatio / 10.0:F1} ГГц)");
        }
        if (msr.TryRead(IntelMsr.MSR_TURBO_RATIO_LIMIT, out ulong turbo))
        {
            Log.Line($"  TURBO_RATIO_LIMIT (0x1AD): 0x{turbo:X16}");
            var groups = Enumerable.Range(0, 8)
                .Select(i => (byte)(turbo >> (i * 8)))
                .TakeWhile(r => r != 0)
                .Select(r => $"{r}x");
            Log.Line($"    по группам ядер: {string.Join(" / ", groups)}");
        }
        if (msr.TryRead(IntelMsr.IA32_PERF_STATUS, out ulong perf))
        {
            byte ratio = (byte)(perf >> 8);
            double vid = ((perf >> 32) & 0xFFFF) / 8192.0;
            Log.Line($"  Текущий множитель (0x198): {ratio}x ({ratio / 10.0:F1} ГГц){(vid > 0 ? $", VID {vid:F3} В" : "")}");
        }

        Log.Line();
        Log.Line("── Температура и мощность ─────────────────────────");
        if (msr.TryRead(IntelMsr.IA32_TEMPERATURE_TARGET, out ulong tt) &&
            msr.TryRead(IntelMsr.IA32_PACKAGE_THERM_STATUS, out ulong pts))
        {
            int tjMax = (int)((tt >> 16) & 0xFF);
            int pkg = tjMax - (int)((pts >> 16) & 0x7F);
            Log.Line($"  Package: {pkg} °C (TjMax {tjMax} °C)");
        }
        if (msr.TryRead(IntelMsr.MSR_PKG_ENERGY_STATUS, out ulong e1))
        {
            var sw = Stopwatch.StartNew();
            Thread.Sleep(1000);
            if (msr.TryRead(IntelMsr.MSR_PKG_ENERGY_STATUS, out ulong e2))
            {
                double seconds = sw.Elapsed.TotalSeconds;
                ulong delta = (e2 - e1) & 0xFFFF_FFFF;
                Log.Line($"  Потребление package: {delta * units.EnergyUnit / seconds:F1} W (за 1 с)");
            }
        }

        Log.Line();
        Log.Line("── Схема электропитания (Speed Shift) ─────────────");
        try
        {
            Guid active = PowerPlan.GetActiveScheme();
            Log.Line($"  Активна: «{PowerPlan.GetSchemeName(active)}» {active}{(active == PowerPlan.OwnScheme ? "  ← PredatorGuard" : "")}");
            PrintSetting(active, "EPP P-ядра  ", PowerPlan.PerfEpp1, "%");
            PrintSetting(active, "EPP E-ядра  ", PowerPlan.PerfEpp, "%");
            PrintSetting(active, "Макс. P-ядра", PowerPlan.ProcFreqMax1, "МГц");
            PrintSetting(active, "Макс. E-ядра", PowerPlan.ProcFreqMax, "МГц");
            PrintSetting(active, "Мин. сост.  ", PowerPlan.ProcThrottleMin1, "%");
        }
        catch (Exception ex)
        {
            Log.Error($"  {ex.Message}");
        }

        Log.Line("───────────────────────────────────────────────────");
        return 0;
    }

    private static void PrintSetting(Guid scheme, string label, Guid setting, string unit)
    {
        var (ac, dc) = PowerPlan.Read(scheme, setting);
        static string Fmt(uint? v, string unit) => v switch
        {
            null => "—",
            0 when unit == "МГц" => "без ограничения",
            _ => $"{v} {unit}",
        };
        Log.Line($"  {label}: от сети {Fmt(ac, unit)}, от батареи {Fmt(dc, unit)}");
    }
}
