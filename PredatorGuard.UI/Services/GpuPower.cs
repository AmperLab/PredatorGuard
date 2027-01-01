using System;
using System.Runtime.InteropServices;

namespace PredatorGuard.UI.Services;

/// <summary>Спит ли видеокарта NVIDIA. Спрашиваем диспетчер устройств Windows, саму карту это не будит.</summary>
internal static class GpuPower
{
    private const string DisplayClass = "{4d36e968-e325-11ce-bfc1-08002be10318}";
    private const uint FilterPresentOfClass = 0x100 | 0x200;   // CM_GETIDLIST_FILTER_PRESENT | CM_GETIDLIST_FILTER_CLASS
    private const int PowerDeviceD0 = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DevPropKey { public Guid Category; public uint Id; }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_ID_List_SizeW(out uint length, string filter, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_ID_ListW(string filter, [Out] char[] buffer, uint length, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Locate_DevNodeW(out uint device, string id, uint flags);

    [DllImport("cfgmgr32.dll")]
    private static extern int CM_Get_DevNode_PropertyW(
        uint device, in DevPropKey key, out uint type, [Out] byte[] buffer, ref uint size, uint flags);

    // DEVPKEY_Device_PowerData → CM_POWER_DATA: первые четыре байта — размер, следующие — последнее состояние питания
    private static readonly DevPropKey PowerData = new() { Category = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), Id = 32 };
    private static readonly byte[] Buffer = new byte[128];
    private static uint _device;
    private static bool _searched;

    /// <summary>true — карта работает или её состояние узнать не удалось.</summary>
    public static bool IsAwake()
    {
        if (!_searched)
        {
            _searched = true;
            _device = Find();
        }
        if (_device == 0)
            return true;

        uint size = (uint)Buffer.Length;
        if (CM_Get_DevNode_PropertyW(_device, in PowerData, out _, Buffer, ref size, 0) != 0 || size < 8)
        {
            _searched = false;   // драйвер переустановили — поищем заново
            return true;
        }
        return BitConverter.ToInt32(Buffer, 4) <= PowerDeviceD0;   // 0 — неизвестно, 2…4 — D1…D3
    }

    private static uint Find()
    {
        if (CM_Get_Device_ID_List_SizeW(out uint length, DisplayClass, FilterPresentOfClass) != 0 || length == 0)
            return 0;
        var list = new char[length];
        if (CM_Get_Device_ID_ListW(DisplayClass, list, length, FilterPresentOfClass) != 0)
            return 0;

        foreach (string id in new string(list).Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (id.Contains("VEN_10DE", StringComparison.OrdinalIgnoreCase) && CM_Locate_DevNodeW(out uint device, id, 0) == 0)
                return device;
        }
        return 0;
    }
}
