using System.Globalization;
using System.Management;

namespace PredatorGuard.Acer;

public sealed class AcerWmiException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Низкоуровневый доступ к динамическому WMI-классу AcerGamingFunction (root\WMI) —
/// тому же интерфейсу ACPI-WMI (GUID 7A4DDFE7-5B5D-40B4-8595-4408E0CC7F56), через который работает PredatorSense.
///
/// Имена методов в MOF прошивки нам заранее неизвестны, поэтому методы ищутся по квалификатору WmiMethodId
/// (те же номера, что в драйвере acer-wmi для Linux: 5, 14–17, 22, 23), а тип входного/выходного параметра
/// берётся из схемы класса. Нужны права администратора/SYSTEM.
/// </summary>
public sealed class AcerWmi : IDisposable
{
    public const string Namespace = @"root\WMI";
    public const string ClassName = "AcerGamingFunction";

    public sealed record MethodSpec(
        int Id, string Name,
        string? InName, CimType InType, bool InIsArray,
        string? OutName, CimType OutType, bool OutIsArray,
        string InQuals = "", string OutQuals = "");

    private readonly ManagementObject _instance;
    private readonly Dictionary<int, MethodSpec> _methods;
    private readonly Lock _sync = new();
    private readonly Dictionary<int, ManagementBaseObject> _inParamsCache = new();

    public string InstanceName { get; }
    public IReadOnlyCollection<MethodSpec> Methods => _methods.Values;

    private AcerWmi(ManagementObject instance, Dictionary<int, MethodSpec> methods, string instanceName)
    {
        _instance = instance;
        _methods = methods;
        InstanceName = instanceName;
    }

    public static AcerWmi Open()
    {
        try
        {
            var scope = new ManagementScope(Namespace);
            scope.Connect();

            var methods = DiscoverMethods(scope);

            ManagementObject? instance = null;
            var searcher = new ManagementObjectSearcher(scope, new ObjectQuery($"SELECT * FROM {ClassName}"));
            foreach (ManagementObject o in searcher.Get())
            {
                instance = o;
                break;
            }

            if (instance is null)
                throw new AcerWmiException($"Класс {ClassName} найден, но экземпляров нет (BIOS не отдаёт интерфейс?).");

            string name = "?";
            try { name = instance["InstanceName"] as string ?? "?"; } catch { /* не критично */ }

            return new AcerWmi(instance, methods, name);
        }
        catch (AcerWmiException)
        {
            throw;
        }
        catch (ManagementException ex)
        {
            throw new AcerWmiException(
                $"WMI: {ex.Message}. Нужны права администратора; на других моделях класса {ClassName} может не быть.", ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new AcerWmiException("WMI: нет доступа. Запустите от имени администратора.", ex);
        }
        catch (System.Runtime.InteropServices.COMException ex)
        {
            throw new AcerWmiException($"WMI (COM): {ex.Message}", ex);
        }
    }

    private static Dictionary<int, MethodSpec> DiscoverMethods(ManagementScope scope)
    {
        var dict = new Dictionary<int, MethodSpec>();
        using var cls = new ManagementClass(scope, new ManagementPath(ClassName), null);

        foreach (MethodData m in cls.Methods)
        {
            int? id = null;
            foreach (QualifierData q in m.Qualifiers)
            {
                if (string.Equals(q.Name, "WmiMethodId", StringComparison.OrdinalIgnoreCase))
                {
                    id = Convert.ToInt32(q.Value, CultureInfo.InvariantCulture);
                    break;
                }
            }
            if (id is null)
                continue;

            var (inName, inType, inArr, inQ) = FirstParam(m.InParameters, skipReturn: false);
            var (outName, outType, outArr, outQ) = FirstParam(m.OutParameters, skipReturn: true);
            dict[id.Value] = new MethodSpec(id.Value, m.Name, inName, inType, inArr, outName, outType, outArr, inQ, outQ);
        }

        if (dict.Count == 0)
            throw new AcerWmiException($"У класса {ClassName} нет методов с WmiMethodId — интерфейс отличается от ожидаемого.");

        return dict;
    }

    private static readonly HashSet<string> BoringQualifiers = new(StringComparer.OrdinalIgnoreCase)
        { "in", "out", "ID", "WmiDataId", "CIMTYPE", "read", "write" };

    private static (string? Name, CimType Type, bool IsArray, string Quals) FirstParam(ManagementBaseObject? obj, bool skipReturn)
    {
        if (obj is null)
            return (null, default, false, "");

        foreach (PropertyData p in obj.Properties)
        {
            if (p.Name.StartsWith("__", StringComparison.Ordinal))
                continue;
            if (skipReturn && string.Equals(p.Name, "ReturnValue", StringComparison.OrdinalIgnoreCase))
                continue;
            return (p.Name, p.Type, p.IsArray, DescribeQualifiers(p));
        }
        return (null, default, false, "");
    }

    private static string DescribeQualifiers(PropertyData p)
    {
        var parts = new List<string>();
        try
        {
            foreach (QualifierData q in p.Qualifiers)
            {
                if (BoringQualifiers.Contains(q.Name))
                    continue;
                string val = q.Value is Array arr
                    ? string.Join(",", arr.Cast<object>())
                    : Convert.ToString(q.Value, CultureInfo.InvariantCulture) ?? "";
                parts.Add($"{q.Name}={val}");
            }
        }
        catch
        {
            // квалификаторы — только для диагностики
        }
        return string.Join(" ", parts);
    }

    public IEnumerable<string> DescribeMethods() =>
        _methods.Values.OrderBy(m => m.Id).Select(m =>
            $"  id={m.Id,-3} {m.Name,-28} in: {Fmt(m.InName, m.InType, m.InIsArray)}{Q(m.InQuals)}   out: {Fmt(m.OutName, m.OutType, m.OutIsArray)}{Q(m.OutQuals)}");

    private static string Q(string quals) => quals.Length == 0 ? "" : $" [{quals}]";

    private static string Fmt(string? name, CimType type, bool arr) =>
        name is null ? "—" : $"{name}:{type}{(arr ? "[]" : "")}";

    public bool HasMethod(int id) => _methods.ContainsKey(id);

    public MethodSpec? GetSpec(int id) => _methods.TryGetValue(id, out var spec) ? spec : null;

    /// <summary>
    /// Вызвать метод по WmiMethodId. <paramref name="input"/> упаковывается в тип, объявленный в схеме;
    /// для массива байт берётся <paramref name="inputWidth"/> младших байт (в драйвере Linux: 4 для «get», 8 для «set»).
    /// Возвращает выход как little-endian число.
    /// </summary>
    public ulong Call(int methodId, ulong input, int inputWidth)
    {
        if (!_methods.TryGetValue(methodId, out var spec))
            throw new AcerWmiException($"В классе {ClassName} нет метода с WmiMethodId={methodId}.");

        lock (_sync)
        {
            try
            {
                ManagementBaseObject? inParams = null;
                if (spec.InName is not null)
                {
                    inParams = GetInParams(methodId, spec);
                    inParams[spec.InName] = Encode(input, spec.InType, spec.InIsArray, inputWidth);
                }

                using var result = _instance.InvokeMethod(spec.Name, inParams!, null!);
                if (spec.OutName is null || result is null)
                    return 0;

                return Decode(result[spec.OutName]);
            }
            catch (ManagementException ex)
            {
                _inParamsCache.Remove(methodId);
                throw new AcerWmiException($"{spec.Name} (id {methodId}): {ex.Message}", ex);
            }
            catch (System.Runtime.InteropServices.COMException ex)
            {
                throw new AcerWmiException($"{spec.Name} (id {methodId}): {ex.Message}", ex);
            }
        }
    }

    /// <summary>
    /// Универсальный вызов для исследования: вход — либо число (<paramref name="input"/>), либо готовый массив байт
    /// (<paramref name="inputBytes"/>, только если параметр объявлен как UInt8[]). Выход — сырые байты
    /// (для скалярного ответа — little-endian соответствующей ширины).
    /// </summary>
    public byte[] CallBytes(int methodId, ulong input, int inputWidth, byte[]? inputBytes = null)
    {
        if (!_methods.TryGetValue(methodId, out var spec))
            throw new AcerWmiException($"В классе {ClassName} нет метода с WmiMethodId={methodId}.");

        lock (_sync)
        {
            try
            {
                ManagementBaseObject? inParams = null;
                if (spec.InName is not null)
                {
                    inParams = GetInParams(methodId, spec);
                    if (inputBytes is not null)
                    {
                        if (!spec.InIsArray || spec.InType != CimType.UInt8)
                            throw new AcerWmiException($"Метод {spec.Name} принимает не массив байт ({Fmt(spec.InName, spec.InType, spec.InIsArray)}).");
                        inParams[spec.InName] = inputBytes;
                    }
                    else
                    {
                        inParams[spec.InName] = Encode(input, spec.InType, spec.InIsArray, inputWidth);
                    }
                }

                using var result = _instance.InvokeMethod(spec.Name, inParams!, null!);
                if (spec.OutName is null || result is null)
                    return [];

                object? value = result[spec.OutName];
                return value switch
                {
                    null => [],
                    byte[] b => b,
                    ulong u => BitConverter.GetBytes(u),
                    uint u => BitConverter.GetBytes(u),
                    ushort u => BitConverter.GetBytes(u),
                    byte b => [b],
                    _ => throw new AcerWmiException($"Неожиданный тип результата: {value.GetType().Name}"),
                };
            }
            catch (ManagementException ex)
            {
                _inParamsCache.Remove(methodId);
                throw new AcerWmiException($"{spec.Name} (id {methodId}): {ex.Message}", ex);
            }
            catch (System.Runtime.InteropServices.COMException ex)
            {
                throw new AcerWmiException($"{spec.Name} (id {methodId}): {ex.Message}", ex);
            }
        }
    }

    /// <summary>Объект входных параметров метода кэшируется: GetMethodParameters — отдельное обращение к WMI на каждый вызов.</summary>
    private ManagementBaseObject GetInParams(int methodId, MethodSpec spec)
    {
        if (!_inParamsCache.TryGetValue(methodId, out var cached))
        {
            cached = _instance.GetMethodParameters(spec.Name);
            _inParamsCache[methodId] = cached;
        }
        return cached;
    }

    private static object Encode(ulong v, CimType type, bool isArray, int width)
    {
        if (isArray)
        {
            if (type != CimType.UInt8)
                throw new AcerWmiException($"Неподдерживаемый тип входного массива: {type}[]");

            var all = BitConverter.GetBytes(v);
            var bytes = new byte[Math.Clamp(width, 1, 8)];
            Array.Copy(all, bytes, bytes.Length);
            return bytes;
        }

        return type switch
        {
            CimType.UInt64 => v,
            CimType.UInt32 => (uint)v,
            CimType.UInt16 => (ushort)v,
            CimType.UInt8 => (byte)v,
            CimType.SInt64 => (long)v,
            CimType.SInt32 => (int)v,
            _ => throw new AcerWmiException($"Неподдерживаемый тип входного параметра: {type}"),
        };
    }

    private static ulong Decode(object? value)
    {
        switch (value)
        {
            case null:
                throw new AcerWmiException("Метод вернул пустое значение.");
            case ulong u: return u;
            case uint u: return u;
            case ushort u: return u;
            case byte b: return b;
            case long l: return (ulong)l;
            case int i: return (uint)i;
            case byte[] bytes:
            {
                ulong r = 0;
                for (int i = 0; i < Math.Min(8, bytes.Length); i++)
                    r |= (ulong)bytes[i] << (8 * i);
                return r;
            }
            default:
                throw new AcerWmiException($"Неожиданный тип результата: {value.GetType().Name}");
        }
    }

    public void Dispose() => _instance.Dispose();
}
