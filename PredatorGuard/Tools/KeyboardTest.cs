using PredatorGuard.Acer;

namespace PredatorGuard.Tools;

/// <summary>
/// --kb-test: какая последовательность команд зажигает погасшую клавиатуру. Глаз у программы нет, поэтому после каждого
/// шага она спрашивает. Шаги идут от самого лёгкого к самому тяжёлому; первый сработавший и нужен.
/// Запускать, когда клавиатура уже погасла. Демон на это время останавливается, иначе он вмешивался бы в тест.
/// </summary>
internal static class KeyboardTest
{
    private static string ReportPath => Path.Combine(Log.LogDirectory, "kbtest.txt");

    public static int Run()
    {
        var report = new List<string>();
        void Say(string text)
        {
            Log.Line(text);
            report.Add($"{DateTime.Now:HH:mm:ss.fff} {text}");
        }

        TaskInstaller.StopTask();
        Thread.Sleep(1000);
        try
        {
            using var gaming = AcerGaming.Open();
            gaming.SetFanMode(FanMode.Auto);   // демон мог держать вентиляторы в ручном режиме
            var light = new AcerLighting(gaming);

            void White()
            {
                for (int zone = 0; zone < 4; zone++)
                {
                    light.WriteZone(zone, 255, 255, 255);
                    Thread.Sleep(15);
                }
            }

            (string Name, Action Act)[] steps =
            [
                ("только цвета", White),
                ("включение зон, цвета", () => { light.ArmZones(); White(); }),
                ("статика, цвета", () => { light.SetBrightness(100); Thread.Sleep(60); White(); }),
                ("включение зон, статика, цвета", () => { light.ArmZones(); light.SetBrightness(100); Thread.Sleep(60); White(); }),
                ("статика, включение зон, цвета", () => { light.SetBrightness(100); Thread.Sleep(60); light.ArmZones(); White(); }),
                ("яркость 0, затем 100, цвета", () => { light.SetBrightness(0); Thread.Sleep(500); light.SetBrightness(100); Thread.Sleep(60); White(); }),
                ("эффект 0,3 с, статика, цвета", () => { Effect(300); light.SetBrightness(100); Thread.Sleep(60); White(); }),
                ("эффект 1,5 с, статика, цвета", () => { Effect(1500); light.SetBrightness(100); Thread.Sleep(60); White(); }),
                ("эффект 4 с, статика, цвета", () => { Effect(4000); light.SetBrightness(100); Thread.Sleep(60); White(); }),
                ("эффект 4 с, включение зон, статика, цвета", () => { Effect(4000); light.ArmZones(); light.SetBrightness(100); Thread.Sleep(60); White(); }),
            ];
            void Effect(int ms)
            {
                light.SetEffect(1, 4, 100, 1, 255, 255, 255);
                Thread.Sleep(ms);
            }

            Say($"Питание: {Power.PowerEvents.GetCurrentSource()}, режим {gaming.GetProfile()}.");
            Say($"До теста: {light.Describe()}");
            Log.Line("После каждого шага ответьте: Y — вся клавиатура белая, P — светится часть, N — тёмная.");

            bool lit = false;
            for (int i = 0; i < steps.Length && !lit; i++)
            {
                steps[i].Act();
                char answer = Ask($"Шаг {i + 1} из {steps.Length} ({steps[i].Name}). Светится?");
                Say($"Шаг {i + 1}, {steps[i].Name}: {answer}; {light.Describe()}");
                lit = answer == 'Y';
            }

            if (lit)
            {
                // не гасит ли зоны повтор команды режима поверх неё же (на PHN16-72 — нет)
                light.SetBrightness(100);
                Thread.Sleep(60);
                White();
                Say($"Повтор статики: {Ask("Повторил команду режима. Всё ещё светится?")}; {light.Describe()}");
            }
            else
            {
                Say("Ни один шаг не помог.");
            }
        }
        catch (AcerWmiException ex)
        {
            Say($"Ошибка: {ex.Message}");
        }
        finally
        {
            try
            {
                Directory.CreateDirectory(Log.LogDirectory);
                File.WriteAllLines(ReportPath, report);
                Log.Ok($"Отчёт: {ReportPath}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn($"Отчёт не записан: {ex.Message}");
            }
            TaskInstaller.StartTask();
        }
        return 0;
    }

    private static char Ask(string question)
    {
        Console.Write($"  {question} [Y/P/N] ");
        while (true)
        {
            char key = Console.ReadKey(intercept: true).Key switch
            {
                ConsoleKey.Y => 'Y',
                ConsoleKey.P => 'P',
                ConsoleKey.N => 'N',
                _ => '\0',
            };
            if (key == '\0')
                continue;
            Console.WriteLine(key);
            return key;
        }
    }
}
