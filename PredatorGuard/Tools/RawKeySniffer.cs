using System.Runtime.InteropServices;
using System.Text;

namespace PredatorGuard.Tools;

/// <summary>
/// Диагностика: Raw Input (клавиатура, потребительские клавиши, системные клавиши) через окно-невидимку.
/// Показывает скан-код / VKey / HID-данные и имя устройства. Работает без прав администратора.
/// </summary>
public static class RawKeySniffer
{
    private const uint WM_DESTROY = 0x0002;
    private const uint WM_CLOSE = 0x0010;
    private const uint WM_INPUT = 0x00FF;
    private const uint RIDEV_INPUTSINK = 0x00000100;
    private const uint RIDEV_DEVNOTIFY = 0x00002000;
    private const uint RID_INPUT = 0x10000003;
    private const uint RIDI_DEVICENAME = 0x20000007;
    private static readonly IntPtr HwndMessage = new(-3);

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTDEVICE
    {
        public ushort UsagePage;
        public ushort Usage;
        public uint Flags;
        public IntPtr Target;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW cls);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(uint exStyle, string className, string windowName, uint style,
        int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int exitCode);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG msg, IntPtr hWnd, uint min, uint max);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref MSG msg);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] devices, uint count, uint size);

    [DllImport("user32.dll")]
    private static extern uint GetRawInputData(IntPtr hRawInput, uint command, byte[]? data, ref uint size, uint headerSize);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetRawInputDeviceInfoW(IntPtr device, uint command, StringBuilder? data, ref uint size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? name);

    private static WndProcDelegate? _wndProc;   // держим ссылку
    private static readonly Dictionary<IntPtr, string> DeviceNames = new();

    public static int Run()
    {
        _wndProc = WndProc;
        IntPtr hInstance = GetModuleHandleW(null);
        const string className = "PredatorGuardRawKeySniffer";

        var cls = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = hInstance,
            lpszClassName = className,
        };

        if (RegisterClassExW(ref cls) == 0)
        {
            Log.Error($"RegisterClassEx: ошибка {Marshal.GetLastWin32Error()}");
            return 1;
        }

        IntPtr hwnd = CreateWindowExW(0, className, "sniffer", 0, 0, 0, 0, 0, HwndMessage, IntPtr.Zero, hInstance, IntPtr.Zero);
        if (hwnd == IntPtr.Zero)
        {
            Log.Error($"CreateWindowEx: ошибка {Marshal.GetLastWin32Error()}");
            return 1;
        }

        var devices = new[]
        {
            new RAWINPUTDEVICE { UsagePage = 0x01, Usage = 0x06, Flags = RIDEV_INPUTSINK | RIDEV_DEVNOTIFY, Target = hwnd }, // клавиатура
            new RAWINPUTDEVICE { UsagePage = 0x0C, Usage = 0x01, Flags = RIDEV_INPUTSINK | RIDEV_DEVNOTIFY, Target = hwnd }, // consumer control
            new RAWINPUTDEVICE { UsagePage = 0x01, Usage = 0x80, Flags = RIDEV_INPUTSINK | RIDEV_DEVNOTIFY, Target = hwnd }, // system control
        };

        if (!RegisterRawInputDevices(devices, (uint)devices.Length, (uint)Marshal.SizeOf<RAWINPUTDEVICE>()))
        {
            Log.Error($"RegisterRawInputDevices: ошибка {Marshal.GetLastWin32Error()}");
            return 1;
        }

        Console.CancelKeyPress += (_, e) => { e.Cancel = true; PostMessageW(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero); };

        Log.Ok("Слушаю Raw Input (клавиатура / consumer / system). Нажмите кнопку Predator. Ctrl+C — выход.");

        while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
            DispatchMessageW(ref msg);

        return 0;
    }

    private static IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_INPUT:
                try { HandleInput(lParam); } catch { /* диагностика не должна падать */ }
                break;
            case WM_CLOSE:
                DestroyWindow(hWnd);
                return IntPtr.Zero;
            case WM_DESTROY:
                PostQuitMessage(0);
                return IntPtr.Zero;
        }
        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private static void HandleInput(IntPtr hRawInput)
    {
        const uint headerSize = 24; // sizeof(RAWINPUTHEADER) на x64
        uint size = 0;
        if (GetRawInputData(hRawInput, RID_INPUT, null, ref size, headerSize) != 0 || size == 0)
            return;

        var buf = new byte[size];
        if (GetRawInputData(hRawInput, RID_INPUT, buf, ref size, headerSize) == uint.MaxValue)
            return;

        uint type = BitConverter.ToUInt32(buf, 0);
        IntPtr device = new(BitConverter.ToInt64(buf, 8));
        string dev = DeviceName(device);

        if (type == 1 && buf.Length >= 40) // RIM_TYPEKEYBOARD
        {
            ushort make = BitConverter.ToUInt16(buf, 24);
            ushort flags = BitConverter.ToUInt16(buf, 26);
            ushort vkey = BitConverter.ToUInt16(buf, 30);
            uint message = BitConverter.ToUInt32(buf, 32);
            string state = (flags & 1) != 0 ? "UP  " : "DOWN";
            Log.Line($"  [{DateTime.Now:HH:mm:ss.fff}] KBD {state} scan=0x{make:X2} flags=0x{flags:X} vkey=0x{vkey:X2} msg=0x{message:X}  {dev}");
        }
        else if (type == 2 && buf.Length >= 32) // RIM_TYPEHID
        {
            uint sizeHid = BitConverter.ToUInt32(buf, 24);
            uint count = BitConverter.ToUInt32(buf, 28);
            int len = (int)Math.Min(Math.Min(sizeHid * count, 64u), (uint)Math.Max(0, buf.Length - 32));
            var data = buf.Skip(32).Take(len).ToArray();
            Log.Line($"  [{DateTime.Now:HH:mm:ss.fff}] HID  {BitConverter.ToString(data)}  {dev}");
        }
    }

    private static string DeviceName(IntPtr device)
    {
        if (DeviceNames.TryGetValue(device, out var cached))
            return cached;

        string name = "?";
        uint size = 0;
        GetRawInputDeviceInfoW(device, RIDI_DEVICENAME, null, ref size);
        if (size > 0)
        {
            var sb = new StringBuilder((int)size);
            if (GetRawInputDeviceInfoW(device, RIDI_DEVICENAME, sb, ref size) != uint.MaxValue)
                name = sb.ToString();
        }
        DeviceNames[device] = name;
        return name;
    }
}
