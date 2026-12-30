using System.Globalization;
using System.Management;

namespace PredatorGuard.Acer;

/// <summary>
/// Подписка на WMI-событие Acer (GUID 676AA15E-6A47-4D9F-A2CC-1E6D18D14026), которое прошивка шлёт при нажатии
/// на спец-кнопки. Имя WMI-класса события заранее неизвестно, поэтому оно ищется среди потомков WmiEvent по
/// квалификатору guid. Событие — буфер из 8 байт: байт 0 = function, байт 1 = key
/// (по драйверу Linux: function 0x07 и key 0x04/0x05 — кнопка режима).
/// </summary>
public sealed class ModeKeyListener : IDisposable
{
    public const string EventGuid = "676AA15E-6A47-4D9F-A2CC-1E6D18D14026";

    private readonly ManagementEventWatcher _watcher;

    public string EventClass { get; }

    /// <summary>function, key, сырые байты. Вызывается из потока WMI — внутри делать только быстрые вещи.</summary>
    public event Action<byte, byte, byte[]>? KeyEvent;

    private ModeKeyListener(string eventClass, ManagementEventWatcher watcher)
    {
        EventClass = eventClass;
        _watcher = watcher;
    }

    public static IReadOnlyList<string> FindEventClasses()
    {
        var result = new List<string>();
        try
        {
            var scope = new ManagementScope(AcerWmi.Namespace);
            scope.Connect();

            using var baseClass = new ManagementClass(scope, new ManagementPath("WmiEvent"), null);
            foreach (ManagementBaseObject o in baseClass.GetSubclasses(new System.Management.EnumerationOptions { EnumerateDeep = true }))
            {
                using (o)
                {
                    if (o is not ManagementClass cls)
                        continue;
                    try
                    {
                        foreach (QualifierData q in cls.Qualifiers)
                        {
                            if (string.Equals(q.Name, "guid", StringComparison.OrdinalIgnoreCase)
                                && q.Value is string s
                                && string.Equals(s.Trim('{', '}'), EventGuid, StringComparison.OrdinalIgnoreCase))
                            {
                                result.Add(cls.ClassPath.ClassName);
                                break;
                            }
                        }
                    }
                    catch
                    {
                        // отдельный класс может не читаться — пропускаем
                    }
                }
            }
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            throw new AcerWmiException($"Поиск класса события Acer: {ex.Message}", ex);
        }
        return result;
    }

    public static ModeKeyListener Start(string? eventClass = null)
    {
        eventClass ??= FindEventClasses().FirstOrDefault()
            ?? throw new AcerWmiException(
                $"WMI-класс события с GUID {EventGuid} не найден. Укажите имя вручную: --event-class <имя> (список: --acer-probe).");

        try
        {
            var scope = new ManagementScope(AcerWmi.Namespace);
            scope.Connect();
            var watcher = new ManagementEventWatcher(scope, new WqlEventQuery(eventClass));
            var listener = new ModeKeyListener(eventClass, watcher);
            watcher.EventArrived += listener.OnEvent;
            watcher.Start();
            return listener;
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            throw new AcerWmiException($"Подписка на {eventClass}: {ex.Message}", ex);
        }
    }

    private void OnEvent(object sender, EventArrivedEventArgs e)
    {
        try
        {
            var raw = new List<byte>();
            foreach (PropertyData p in e.NewEvent.Properties)
            {
                if (p.Name.StartsWith("__", StringComparison.Ordinal) || p.Name is "InstanceName" or "Active")
                    continue;

                switch (p.Value)
                {
                    case byte[] bytes:
                        raw.AddRange(bytes);
                        break;
                    case null:
                        break;
                    default:
                        try { raw.AddRange(BitConverter.GetBytes(Convert.ToUInt64(p.Value, CultureInfo.InvariantCulture))); }
                        catch { /* не число — пропускаем */ }
                        break;
                }

                if (raw.Count > 0)
                    break;
            }

            var data = raw.ToArray();
            if (data.Length >= 2)
                KeyEvent?.Invoke(data[0], data[1], data);
        }
        catch
        {
            // обработчик события не должен ронять процесс
        }
    }

    public void Dispose()
    {
        try { _watcher.Stop(); } catch { /* уже остановлен */ }
        _watcher.Dispose();
    }
}
