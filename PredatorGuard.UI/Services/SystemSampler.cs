using System;
using System.Runtime.InteropServices;
using FILETIME = System.Runtime.InteropServices.ComTypes.FILETIME;

namespace PredatorGuard.UI.Services;

public sealed record PowerInfo(bool OnAc, int? BatteryPercent);

public sealed record Sample(
    double CpuLoad,
    double RamUsedGb,
    double RamTotalGb,
    int? GpuLoad,
    int? GpuTemp,
    double? VramUsedGb,
    double? VramTotalGb,
    PowerInfo Power);

/// <summary>Загрузка CPU, память, батарея (без прав администратора) и GPU через NVML (если установлен драйвер NVIDIA).</summary>
public sealed class SystemSampler
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlUtilization { public uint Gpu; public uint Memory; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlMemory { public ulong Total; public ulong Free; public ulong Used; }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemTimes(out FILETIME idle, out FILETIME kernel, out FILETIME user);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX status);

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);

    [DllImport("nvml.dll", EntryPoint = "nvmlInit_v2")]
    private static extern int NvmlInit();

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetHandleByIndex_v2")]
    private static extern int NvmlDeviceGetHandleByIndex(uint index, out IntPtr device);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetUtilizationRates")]
    private static extern int NvmlDeviceGetUtilizationRates(IntPtr device, out NvmlUtilization utilization);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetTemperature")]
    private static extern int NvmlDeviceGetTemperature(IntPtr device, int sensorType, out uint temperature);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetMemoryInfo")]
    private static extern int NvmlDeviceGetMemoryInfo(IntPtr device, out NvmlMemory memory);

    private ulong _lastIdle, _lastKernel, _lastUser;
    private bool _hasLast;
    private bool _nvmlTried, _nvmlOk;
    private IntPtr _nvmlDevice;

    private static ulong ToUlong(FILETIME ft) => ((ulong)(uint)ft.dwHighDateTime << 32) | (uint)ft.dwLowDateTime;

    public static PowerInfo GetPower()
    {
        if (!GetSystemPowerStatus(out var status))
            return new PowerInfo(true, null);

        int? percent = status.BatteryLifePercent <= 100 ? status.BatteryLifePercent : null;
        return new PowerInfo(status.ACLineStatus != 0, percent);
    }

    public Sample Read(bool readGpu)
    {
        double cpu = ReadCpuLoad();

        var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        double total = 0, used = 0;
        if (GlobalMemoryStatusEx(ref mem))
        {
            total = mem.ullTotalPhys / 1073741824.0;
            used = (mem.ullTotalPhys - mem.ullAvailPhys) / 1073741824.0;
        }

        int? gpuLoad = null, gpuTemp = null;
        double? vramUsed = null, vramTotal = null;
        if (readGpu)
            ReadGpu(out gpuLoad, out gpuTemp, out vramUsed, out vramTotal);

        return new Sample(cpu, used, total, gpuLoad, gpuTemp, vramUsed, vramTotal, GetPower());
    }

    private double ReadCpuLoad()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user))
            return 0;

        ulong i = ToUlong(idle), k = ToUlong(kernel), u = ToUlong(user);
        double load = 0;
        if (_hasLast)
        {
            ulong dIdle = i - _lastIdle;
            ulong dTotal = (k - _lastKernel) + (u - _lastUser);   // kernel включает idle
            if (dTotal > 0)
                load = Math.Clamp(100.0 * (1.0 - (double)dIdle / dTotal), 0, 100);
        }
        _lastIdle = i; _lastKernel = k; _lastUser = u;
        _hasLast = true;
        return load;
    }

    private void ReadGpu(out int? load, out int? temp, out double? vramUsed, out double? vramTotal)
    {
        load = null; temp = null; vramUsed = null; vramTotal = null;

        if (!_nvmlTried)
        {
            _nvmlTried = true;
            try
            {
                _nvmlOk = NvmlInit() == 0 && NvmlDeviceGetHandleByIndex(0, out _nvmlDevice) == 0;
            }
            catch
            {
                _nvmlOk = false;   // нет драйвера NVIDIA / nvml.dll
            }
        }
        if (!_nvmlOk)
            return;

        try
        {
            if (NvmlDeviceGetUtilizationRates(_nvmlDevice, out var util) == 0)
                load = (int)util.Gpu;
            if (NvmlDeviceGetTemperature(_nvmlDevice, 0, out uint t) == 0)
                temp = (int)t;
            if (NvmlDeviceGetMemoryInfo(_nvmlDevice, out var mem) == 0)
            {
                vramUsed = mem.Used / 1073741824.0;
                vramTotal = mem.Total / 1073741824.0;
            }
        }
        catch
        {
            _nvmlOk = false;
        }
    }
}
