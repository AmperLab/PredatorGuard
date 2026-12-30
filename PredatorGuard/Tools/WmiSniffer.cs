using System.Globalization;
using System.Management;
using PredatorGuard.Acer;

namespace PredatorGuard.Tools;

/// <summary>
/// Диагностика: подписывается на ВСЕ WMI-события в root\WMI (потомки WmiEvent) и печатает, какой класс сработал
/// при нажатии клавиши. Так ищется, каким путём приходит нажатие кнопки Predator.
/// </summary>
public static class WmiSniffer
{
    public static int Run()
    {
        var scope = new ManagementScope(AcerWmi.Namespace);
        var names = new List<string>();

        try
        {
            scope.Connect();
            using var baseClass = new ManagementClass(scope, new ManagementPath("WmiEvent"), null);
            foreach (ManagementBaseObject o in baseClass.GetSubclasses(new System.Management.EnumerationOptions { EnumerateDeep = true }))
            {
                using (o)
                {
                    if (o is ManagementClass c)
                        names.Add(c.ClassPath.ClassName);
                }
            }
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            Log.Error($"WMI: {ex.Message}");
            return 1;
        }

        var watchers = new List<ManagementEventWatcher>();
        int failed = 0;
        foreach (string name in names)
        {
            try
            {
                var watcher = new ManagementEventWatcher(scope, new WqlEventQuery(name));
                watcher.EventArrived += (_, e) => Print(name, e);
                watcher.Start();
                watchers.Add(watcher);
            }
            catch
            {
                failed++;
            }
        }

        Log.Ok($"Слушаю WMI-классов: {watchers.Count} (не удалось подписаться: {failed}). Нажмите кнопку Predator. Ctrl+C — выход.");

        using var done = new ManualResetEventSlim(false);
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; done.Set(); };
        done.Wait();

        foreach (var w in watchers)
        {
            try { w.Stop(); w.Dispose(); } catch { /* уже остановлен */ }
        }
        return 0;
    }

    private static void Print(string className, EventArrivedEventArgs e)
    {
        try
        {
            var parts = new List<string>();
            foreach (PropertyData p in e.NewEvent.Properties)
            {
                if (p.Name.StartsWith("__", StringComparison.Ordinal))
                    continue;

                string val = p.Value switch
                {
                    null => "null",
                    byte[] b => BitConverter.ToString(b),
                    Array a => string.Join(",", a.Cast<object>()),
                    _ => Convert.ToString(p.Value, CultureInfo.InvariantCulture) ?? "",
                };
                parts.Add($"{p.Name}={val}");
            }
            Log.Line($"  [{DateTime.Now:HH:mm:ss.fff}] {className}: {string.Join("  ", parts)}");
        }
        catch
        {
            // диагностика не должна падать
        }
    }
}
