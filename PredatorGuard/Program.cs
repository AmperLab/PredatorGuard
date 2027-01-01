using System.Text;
using PredatorGuard;
using PredatorGuard.Acer;
using PredatorGuard.Hardware;
using PredatorGuard.Power;
using PredatorGuard.Tools;

const string AppVersion = "2.7.0";

try { Console.OutputEncoding = Encoding.UTF8; } catch { /* нет консоли */ }

var (options, parseError) = Options.Parse(args);
if (parseError is not null)
{
    Log.Error(parseError);
    Log.Line();
    PrintHelp();
    return 1;
}

Log.Line($"PredatorGuard v{AppVersion} — блокировка лимитов мощности для Acer Predator (PawnIO, без WinRing0)");
Log.Line();

switch (options.Command)
{
    case Command.Help:
        PrintHelp();
        return 0;
    case Command.Install:
        // Сначала убедиться, что драйвер PawnIO на месте (после переустановки Windows его нет) — не фатально
        DriverSetup.EnsureInstalled(cacheForDaemon: true);
        return TaskInstaller.Install(options.ToWatchArguments());
    case Command.Rev:
        return AcerCli.Rev();
    case Command.KbTest:
        return KeyboardTest.Run();
    case Command.KbBench:
        return AcerCli.KbBench();
    case Command.SetupDriver:
        return DriverSetup.EnsureInstalled(cacheForDaemon: true) ? 0 : 1;
    case Command.Uninstall:
        return TaskInstaller.Uninstall();
    case Command.RestorePlan:
        try
        {
            PowerPlan.Restore();
            Log.Ok("Активирована «Сбалансированная» схема, схема PredatorGuard удалена.");
            return 0;
        }
        catch (Exception ex)
        {
            Log.Error(ex.Message);
            return 1;
        }
    case Command.Watch:
        return Watcher.Run(options);
    case Command.AcerProbe:
        return AcerCli.Probe();
    case Command.AcerProfile:
        return AcerCli.Profile(options.AcerProfileName, options.AllowTurbo);
    case Command.Fan:
        return AcerCli.Fan(options.FanMode ?? "auto", options.FanCpu, options.FanGpu, options.AllowLowFan);
    case Command.AcerEvents:
        return AcerCli.Events(options.EventClass);
    case Command.AcerGet:
        return AcerCli.Get(options.GetMethodId, options.GetInput, options.GetBytes);
    case Command.AcerOc:
        return AcerCli.Oc();
    case Command.WmiSniff:
        return WmiSniffer.Run();
    case Command.KeySniff:
        return RawKeySniffer.Run();
    case Command.KbStatic:
        return AcerCli.KbStatic(options.KbArgs);
    case Command.KbEffect:
        return AcerCli.KbEffect(options.KbArgs);
    case Command.KbBrightness:
        return AcerCli.KbBrightness(options.KbArgs);
}

IntelMsr msr;
try
{
    msr = IntelMsr.Open();
}
catch (PawnIoException ex)
{
    Log.Error(ex.Message);
    return 1;
}

using (msr)
{
    Log.Ok("PawnIO: модуль IntelMSR загружен");
    Log.Line();
    var engine = new GuardEngine(msr) { NoLock = options.NoLock };

    return options.Command switch
    {
        Command.Status => engine.Status(),
        Command.Unlock => engine.Unlock(),
        Command.Monitor => engine.Monitor(),
        Command.Diag => PowerDiag.Run(msr, options.DiagSeconds, testModes: false),
        Command.DiagModes => PowerDiag.Run(msr, options.DiagSeconds, testModes: true),
        _ when options.LockOnly => engine.LockOnly(),
        _ => engine.Apply(options.Profile, !options.NoPlan, options.Force, options.BatteryPlanProfile),
    };
}

static void PrintHelp()
{
    Log.Line("""
    Использование: PredatorGuard.exe [команда] [опции]

    Команды:
      (без команды)        Применить профиль и заблокировать MSR 0x610
      --status,  -s        Показать состояние MSR, частот, температуры и схемы питания
      --diag [сек]         Найти, что ограничивает мощность: режим, Вт, лимиты, температуры, обороты
                           (по умолчанию 90 с, только чтение; запускать вместе с Cinebench)
      --diag-modes         То же за 90 с, но сам переключает режимы Quiet → Balanced → Performance и возвращает исходный
      --lock-only, -l      Заблокировать 0x610 на текущих значениях (ничего не меняя)
      --unlock,  -u        Как снять блокировку (только перезагрузкой)
      --watch,   -w        Резидентный режим: применить и следить (после сна/гибернации
                           блокировка может сброситься — она будет восстановлена)
      --install            Скопировать в Program Files и создать задание автозапуска (SYSTEM)
      --uninstall          Удалить задание автозапуска
      --restore-plan       Вернуть «Сбалансированную» схему и удалить схему PredatorGuard
      --kb-test            Подсветка погасла: найти команды, которые её зажигают (спрашивает после каждого шага)
      --kb-bench           Измерить скорость записи цвета в клавиатуру (предел для анимаций)
      --rev                «Врум-врум» вентиляторами прямо сейчас (проверка, вентиляторы вернутся в авто)
      --setup-driver       Проверить драйвер PawnIO; если нет — скачать официальный установщик, проверить подпись и поставить
      --acer-probe         Acer WMI: только ЧТЕНИЕ — методы, профиль, вентиляторы, датчики, класс кнопки
      --acer-profile [имя] Показать/установить профиль Acer (eco, quiet, balanced, performance)
      --fan <режим>        Вентиляторы: auto | turbo | custom <cpu%> <gpu%>
      --acer-oc            Прочитать GetCPUOverclockingProfile (только чтение)
      --acer-get <id> [вход] [--bytes hex]  Вызвать любой метод Get* и показать сырой ответ (только чтение)
      --wmi-sniff          Диагностика: слушать ВСЕ WMI-события root\WMI (поиск кнопки Predator)
      --key-sniff          Диагностика: Raw Input клавиатуры (скан-коды, consumer/HID), без прав админа
      --kb-static <зона 1-4|all> <R> <G> <B>   Статический цвет подсветки клавиатуры
      --kb-effect <1-5> [скорость 0-9] [яркость 0-100] [R G B] [направление 1-2]   Эффект подсветки
      --kb-brightness <0-100>   Яркость подсветки
      --acer-events        Показывать сырые WMI-события кнопок (проверка кнопки режима), Ctrl+C — выход
      --help,    -h        Справка

    Опции:
      --profile, -p <имя>  Профиль (по умолчанию performance)
      --no-plan            Не трогать схему питания (только PL1/PL2 + LOCK)
      --no-lock            Не взводить LOCK: лимиты можно менять на ходу (нужно для автоподстройки),
                           но их может изменить и другая программа — демон проверяет их раз в 5 минут
      --no-enforce-plan    В --watch не возвращать схему PredatorGuard, если её сменили
      --interval <сек>     Период проверки в --watch (по умолчанию 5)
      --force              Разрешить запуск на CPU, отличном от Raptor Lake HX

    Опции питания и Acer (для --watch / --install):
      --battery-profile <имя|same>  Профиль схемы питания Windows ОТ БАТАРЕИ (по умолчанию battery);
                                    same — как от сети. Windows переключает сама, без опроса.
      --ac-profile <профиль>        Профиль Acer (eco/quiet/balanced/performance) при питании от сети
      --dc-profile <профиль>        Профиль Acer при питании от батареи
      --mode-key                    Кнопка режима: профили Acer по кругу Eco→Quiet→Balanced→Performance
      --startup-rev                 «Врум-врум» вентиляторами при запуске демона (50→100→50→100 %→авто)
      --allow-turbo                 Разрешить профиль Turbo (в PredatorSense он включает разгон)
      --allow-low-fan               Разрешить ручную скорость вентилятора ниже 25 %
      --event-class <имя>           WMI-класс события кнопки, если автопоиск не нашёл

    Профили:
    """);

    foreach (var (name, p) in PowerProfile.All)
    {
        Log.Line($"  {name,-12} PL1={p.PL1Watts,3:F0}W  PL2={p.PL2Watts,3:F0}W  " +
                 $"потолок {p.MaxRatio}x ({p.MaxRatio / 10.0:F1} ГГц)  EPP≥{p.EPP,3}  " +
                 $"Turbo={(p.TurboMaxRatio > 0 ? $"{p.TurboMaxRatio}x" : "сток")}");
    }

    Log.Line("""

    Примеры:
      PredatorGuard.exe --status
      PredatorGuard.exe -p game
      PredatorGuard.exe --install -p performance     автозапуск вместо ThrottleStop
      PredatorGuard.exe --install --lock-only        автозапуск: только LOCK текущих значений
      PredatorGuard.exe --acer-probe                 проверить, что отвечает Acer WMI (ничего не пишет)
      PredatorGuard.exe --install -p performance --dc-profile eco --mode-key

    Требуется драйвер PawnIO: https://pawnio.eu  (winget install namazso.PawnIO)
    """);
}

namespace PredatorGuard
{
    public enum Command { Apply, Status, Unlock, Watch, Install, Uninstall, RestorePlan, AcerProbe, AcerProfile, Fan, AcerEvents, AcerGet, AcerOc, Rev, KbBench, KbTest, SetupDriver, WmiSniff, KeySniff, KbStatic, KbEffect, KbBrightness, Help, Monitor, Diag, DiagModes }

    public sealed class Options
    {
        public Command Command { get; private set; } = Command.Apply;
        public PowerProfile Profile { get; private set; } = PowerProfile.Performance;
        public bool LockOnly { get; private set; }
        public bool NoPlan { get; private set; }
        public bool NoLock { get; private set; }
        public bool NoEnforcePlan { get; private set; }
        public bool Force { get; private set; }
        public int IntervalSeconds { get; private set; } = 5;

        /// <summary>Профиль схемы питания Windows для работы от батареи; null = как от сети.</summary>
        public PowerProfile? BatteryPlanProfile { get; private set; } = PowerProfile.Battery;
        public PowerProfile? BatteryPlanExplicit { get; private set; }
        public bool BatteryPlanSame { get; private set; }

        public ThermalProfile? AcThermal { get; private set; }
        public ThermalProfile? DcThermal { get; private set; }
        public bool ModeKey { get; private set; }
        public bool StartupRev { get; private set; }
        public bool AllowTurbo { get; private set; }
        public bool AllowLowFan { get; private set; }
        public string? EventClass { get; private set; }

        public List<string> KbArgs { get; } = [];

        public int DiagSeconds { get; private set; } = 90;

        public int GetMethodId { get; private set; }
        public ulong GetInput { get; private set; }
        public byte[]? GetBytes { get; private set; }

        public string? AcerProfileName { get; private set; }
        public string? FanMode { get; private set; }
        public int? FanCpu { get; private set; }
        public int? FanGpu { get; private set; }

        public bool NeedsAcer => AcThermal is not null || DcThermal is not null || ModeKey || StartupRev;

        /// <summary>Аргументы для задания планировщика.</summary>
        public string ToWatchArguments()
        {
            var sb = new StringBuilder("--watch");
            if (LockOnly) sb.Append(" --lock-only");
            else sb.Append(" --profile ").Append(Profile.Name.ToLowerInvariant());
            if (NoPlan) sb.Append(" --no-plan");
            if (NoLock) sb.Append(" --no-lock");
            if (NoEnforcePlan) sb.Append(" --no-enforce-plan");
            if (Force) sb.Append(" --force");
            if (IntervalSeconds != 5) sb.Append(" --interval ").Append(IntervalSeconds);
            if (BatteryPlanSame) sb.Append(" --battery-profile same");
            else if (BatteryPlanExplicit is not null) sb.Append(" --battery-profile ").Append(BatteryPlanExplicit.Name.ToLowerInvariant());
            if (AcThermal is { } ac) sb.Append(" --ac-profile ").Append(ac.ToString().ToLowerInvariant());
            if (DcThermal is { } dc) sb.Append(" --dc-profile ").Append(dc.ToString().ToLowerInvariant());
            if (ModeKey) sb.Append(" --mode-key");
            if (StartupRev) sb.Append(" --startup-rev");
            if (AllowTurbo) sb.Append(" --allow-turbo");
            if (EventClass is not null) sb.Append(" --event-class ").Append(EventClass);
            return sb.ToString();
        }

        public static (Options Options, string? Error) Parse(string[] args)
        {
            var o = new Options();
            Command? cmd = null;
            string available = string.Join(", ", PowerProfile.All.Keys);

            string? SetCommand(Command c)
            {
                if (cmd is not null && cmd != c)
                    return $"Конфликт команд: {cmd} и {c}";
                cmd = c;
                return null;
            }

            for (int i = 0; i < args.Length; i++)
            {
                string? error = null;
                switch (args[i].ToLowerInvariant())
                {
                    case "--status" or "-s": error = SetCommand(Command.Status); break;
                    case "--unlock" or "-u": error = SetCommand(Command.Unlock); break;
                    case "--watch" or "-w": error = SetCommand(Command.Watch); break;
                    case "--install": error = SetCommand(Command.Install); break;
                    case "--uninstall": error = SetCommand(Command.Uninstall); break;
                    case "--restore-plan": error = SetCommand(Command.RestorePlan); break;
                    case "--acer-probe": error = SetCommand(Command.AcerProbe); break;
                    case "--acer-events": error = SetCommand(Command.AcerEvents); break;
                    case "--acer-oc": error = SetCommand(Command.AcerOc); break;
                    case "--setup-driver": error = SetCommand(Command.SetupDriver); break;
                    case "--rev": error = SetCommand(Command.Rev); break;
                    case "--kb-test": error = SetCommand(Command.KbTest); break;
                    case "--kb-bench": error = SetCommand(Command.KbBench); break;
                    case "--startup-rev": o.StartupRev = true; break;
                    case "--wmi-sniff": error = SetCommand(Command.WmiSniff); break;
                    case "--key-sniff": error = SetCommand(Command.KeySniff); break;
                    case "--kb-static" or "--kb-effect" or "--kb-brightness":
                        error = SetCommand(args[i] switch
                        {
                            "--kb-static" => Command.KbStatic,
                            "--kb-effect" => Command.KbEffect,
                            _ => Command.KbBrightness,
                        });
                        // все следующие аргументы без «-» — параметры команды
                        while (error is null && i + 1 < args.Length && !args[i + 1].StartsWith('-'))
                            o.KbArgs.Add(args[++i]);
                        break;
                    case "--acer-get":
                        error = SetCommand(Command.AcerGet);
                        if (error is not null) break;
                        if (i + 1 >= args.Length || !int.TryParse(args[i + 1], out int gid))
                            return (o, "--acer-get требует номер метода (WmiMethodId), например: --acer-get 9 [вход]");
                        o.GetMethodId = gid;
                        i++;
                        if (i + 1 < args.Length && !args[i + 1].StartsWith('-'))
                        {
                            if (!AcerCli.TryParseNumber(args[i + 1], out ulong gin))
                                return (o, $"Не число: {args[i + 1]} (десятичное или 0x…)");
                            o.GetInput = gin;
                            i++;
                        }
                        break;
                    case "--bytes":
                        if (i + 1 >= args.Length || !AcerCli.TryParseHexBytes(args[i + 1], out var hb))
                            return (o, "--bytes требует hex-строку, например: --bytes 00,00,01");
                        o.GetBytes = hb;
                        i++;
                        break;
                    case "--acer-profile":
                        error = SetCommand(Command.AcerProfile);
                        if (error is null && i + 1 < args.Length && !args[i + 1].StartsWith('-'))
                            o.AcerProfileName = args[++i];
                        break;
                    case "--fan":
                        error = SetCommand(Command.Fan);
                        if (error is not null) break;
                        if (i + 1 >= args.Length || args[i + 1].StartsWith('-'))
                            return (o, "--fan требует режим: auto | turbo | custom <cpu%> <gpu%>");
                        o.FanMode = args[++i];
                        if (o.FanMode.Equals("custom", StringComparison.OrdinalIgnoreCase))
                        {
                            if (i + 2 >= args.Length
                                || !int.TryParse(args[i + 1], out int fc)
                                || !int.TryParse(args[i + 2], out int fg))
                                return (o, "--fan custom требует два числа: проценты CPU и GPU, например: --fan custom 60 60");
                            o.FanCpu = fc;
                            o.FanGpu = fg;
                            i += 2;
                        }
                        break;
                    case "--battery-profile":
                        if (i + 1 >= args.Length)
                            return (o, $"--battery-profile требует имя профиля или same. Доступны: {available}");
                        string bname = args[++i];
                        if (bname.Equals("same", StringComparison.OrdinalIgnoreCase))
                        {
                            o.BatteryPlanSame = true;
                            o.BatteryPlanProfile = null;
                        }
                        else
                        {
                            var bp = PowerProfile.GetByName(bname);
                            if (bp is null)
                                return (o, $"Неизвестный профиль '{bname}'. Доступны: {available}, same");
                            o.BatteryPlanProfile = bp;
                            o.BatteryPlanExplicit = bp == PowerProfile.Battery ? null : bp;
                        }
                        break;
                    case "--ac-profile" or "--dc-profile":
                        string flag = args[i];
                        bool isAc = flag.Equals("--ac-profile", StringComparison.OrdinalIgnoreCase);
                        if (i + 1 >= args.Length || !AcerCli.TryParseProfile(args[++i], out var tp))
                            return (o, $"{flag} требует профиль Acer: {AcerCli.ProfileNames}");
                        if (isAc) o.AcThermal = tp; else o.DcThermal = tp;
                        break;
                    case "--mode-key": o.ModeKey = true; break;
                    case "--allow-turbo": o.AllowTurbo = true; break;
                    case "--allow-low-fan": o.AllowLowFan = true; break;
                    case "--event-class":
                        if (i + 1 >= args.Length)
                            return (o, "--event-class требует имя WMI-класса");
                        o.EventClass = args[++i];
                        break;
                    case "--help" or "-h" or "-?" or "/?": return (new Options { Command = Command.Help }, null);
                    case "--lock-only" or "-l": o.LockOnly = true; break;
                    case "--no-plan": o.NoPlan = true; break;
                    case "--no-lock": o.NoLock = true; break;
                    case "--monitor": error = SetCommand(Command.Monitor); break;
                    case "--diag-modes": error = SetCommand(Command.DiagModes); break;
                    case "--diag":
                        error = SetCommand(Command.Diag);
                        if (error is null && i + 1 < args.Length && !args[i + 1].StartsWith('-'))
                        {
                            if (!int.TryParse(args[++i], out int diag) || diag is < 10 or > 3600)
                                return (o, "--diag: число секунд от 10 до 3600");
                            o.DiagSeconds = diag;
                        }
                        break;
                    case "--no-enforce-plan": o.NoEnforcePlan = true; break;
                    case "--force": o.Force = true; break;
                    case "--interval":
                        if (i + 1 >= args.Length || !int.TryParse(args[++i], out int sec) || sec is < 1 or > 3600)
                            return (o, "--interval требует число секунд от 1 до 3600");
                        o.IntervalSeconds = sec;
                        break;
                    case "--profile" or "-p":
                        if (i + 1 >= args.Length)
                            return (o, $"--profile требует имя профиля. Доступны: {available}");
                        var p = PowerProfile.GetByName(args[++i]);
                        if (p is null)
                            return (o, $"Неизвестный профиль '{args[i]}'. Доступны: {available}");
                        o.Profile = p;
                        break;
                    default:
                        if (args[i].StartsWith('-'))
                            return (o, $"Неизвестная опция '{args[i]}'");
                        var bare = PowerProfile.GetByName(args[i]);
                        if (bare is null)
                            return (o, $"Неизвестный аргумент '{args[i]}'. Доступные профили: {available}");
                        o.Profile = bare;
                        break;
                }
                if (error is not null)
                    return (o, error);
            }

            o.Command = cmd ?? Command.Apply;
            return (o, null);
        }
    }
}
