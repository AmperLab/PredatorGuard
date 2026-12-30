using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace PredatorGuard.UI.Services;

/// <summary>
/// Кнопка Predator на этом ноутбуке приходит как обычная клавиша PS/2: скан-код 0x75 с префиксом E0 (VKey 0xFF).
/// Слушаем Raw Input окном-невидимкой (message-only, RIDEV_INPUTSINK — события приходят и без фокуса).
/// Окно не является WPF Window, поэтому не мешает остальному интерфейсу. Права администратора не нужны.
/// </summary>
public sealed class RawKeyHook : IDisposable
{
    private const int WM_INPUT = 0x00FF;
    private const uint RIDEV_INPUTSINK = 0x00000100;
    private const uint RID_INPUT = 0x10000003;
    private const ushort PredatorScanCode = 0x75;

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTDEVICE
    {
        public ushort UsagePage;
        public ushort Usage;
        public uint Flags;
        public IntPtr Target;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] devices, uint count, uint size);

    [DllImport("user32.dll")]
    private static extern uint GetRawInputData(IntPtr hRawInput, uint command, byte[]? data, ref uint size, uint headerSize);

    public event Action? PredatorKeyPressed;

    /// <summary>
    /// Нажата любая клавиша (скан-код, префикс E0). Автоповтор при удержании не повторяется.
    /// Подписчики получают только скан-код — текст не восстанавливается.
    /// </summary>
    public event Action<ushort, bool>? KeyPressed;

    private readonly HashSet<int> _pressed = new();

    private readonly HwndSource _source;

    private long _lastPredatorTick;

    public RawKeyHook()
    {
        var parameters = new HwndSourceParameters("PredatorGuardKeys")
        {
            ParentWindow = new IntPtr(-3),   // HWND_MESSAGE
            WindowStyle = 0,
            Width = 0,
            Height = 0,
        };
        _source = new HwndSource(parameters);
        _source.AddHook(WndProc);

        var devices = new[]
        {
            new RAWINPUTDEVICE { UsagePage = 0x01, Usage = 0x06, Flags = RIDEV_INPUTSINK, Target = _source.Handle },
        };
        if (!RegisterRawInputDevices(devices, 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>()))
            UiLog.Info($"RegisterRawInputDevices: ошибка {Marshal.GetLastWin32Error()}");
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_INPUT)
        {
            try { HandleInput(lParam); }
            catch (Exception ex) { UiLog.Error("RawKeyHook", ex); }
        }
        return IntPtr.Zero;
    }

    private void HandleInput(IntPtr hRawInput)
    {
        const uint headerSize = 24;   // sizeof(RAWINPUTHEADER) на x64
        uint size = 0;
        if (GetRawInputData(hRawInput, RID_INPUT, null, ref size, headerSize) != 0 || size == 0)
            return;

        var buffer = new byte[size];
        if (GetRawInputData(hRawInput, RID_INPUT, buffer, ref size, headerSize) == uint.MaxValue)
            return;

        uint type = BitConverter.ToUInt32(buffer, 0);
        if (type != 1 || buffer.Length < 40)   // RIM_TYPEKEYBOARD
            return;

        ushort makeCode = BitConverter.ToUInt16(buffer, 24);
        ushort flags = BitConverter.ToUInt16(buffer, 26);
        bool isBreak = (flags & 0x1) != 0;
        bool isE0 = (flags & 0x2) != 0;
        int key = makeCode | (isE0 ? 0x100 : 0);

        bool isPredator = makeCode == PredatorScanCode && isE0;

        // Кнопку Predator не отслеживаем в _pressed: если её «отпускание» потеряется (блокировка, сон),
        // она перестала бы срабатывать до перезапуска. От автоповтора защищает пауза.
        if (isPredator)
        {
            long now = Environment.TickCount64;
            if (!isBreak && now - _lastPredatorTick > 500)
            {
                _lastPredatorTick = now;
                UiLog.Info("Нажата кнопка Predator.");
                PredatorKeyPressed?.Invoke();
            }
        }
        else if (isBreak)
        {
            _pressed.Remove(key);
        }
        else if (_pressed.Add(key))
        {
            // первое нажатие (не автоповтор)
            KeyPressed?.Invoke(makeCode, isE0);
        }
    }

    public void Dispose()
    {
        _source.RemoveHook(WndProc);
        _source.Dispose();
    }
}
