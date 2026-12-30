# PredatorGuard

[Русский](README.ru.md)

A lightweight open-source PredatorSense alternative for the **Acer Predator Helios Neo 16 (PHN16-72, i9-14900HX)**: CPU power limits, performance modes, fans, keyboard lighting, a monitoring widget and an "Anti-cat" input lock. C#, .NET, WPF. The UI is currently in Russian.

## Screenshots

### Keyboard lighting per profile

![Keyboard lighting per profile](screens/PGuard1.png)

### Custom fan curves

![Custom fan curves](screens/PGuard3.png)

### Power source, mode key and other settings

![Power source, mode key and other settings](screens/PGuard4.png)

### Desktop widget

![Desktop widget](screens/PGuard5.png)

### Anti-cat

![Anti-cat](screens/PGuard6.png)

## The problem

It started as a port of [takaok5's PredatorGuard](https://github.com/takaok5/PHN16-72-BSOD-Fix), part of a BSOD fix toolkit for this laptop. According to its author, PredatorSense rewrites the CPU power limit register (MSR 0x610) at runtime, which conflicts with Windows power management (`intelppm.sys`). The fix is to write safe PL1/PL2 values and set the hardware LOCK bit, so nothing can change them until reboot. The original author notes that a newer BIOS fixes the `intelppm` conflict, so update your BIOS first.

## Changes from the original

The original is a console tool that applies a fixed profile and exits.

| Original | Here |
|---|---|
| WinRing0: signed, but vulnerable and on Microsoft's blocklist; may require disabling Memory Integrity; driver files obtained manually | Signed [PawnIO](https://pawnio.eu) driver with the `IntelMSR` module, installable from the app |
| Direct HWP (0x770/0x774) and turbo cap (0x1AD) writes | Native Windows power plan: EPP and P/E-core frequencies |
| `schtasks /sc onstart`, which by default does not run on battery | `--install`: XML task, exe in Program Files |
| Lock lost after hibernation or Fast Startup | `--watch` detects this and reapplies |
| Command line only | Daemon plus a dark-themed tray app |

## Added features

- Acer firmware modes (Turbo optional), separate choice for AC and battery, on-screen notifications.
- The **Predator** key opens settings.
- Fans: Auto, max, fixed speed or a custom curve with overheat protection.
- Per-profile keyboard lighting: 4-zone static, hardware effects and software animations (key ripple, rainbow flow); write your own in C#.
- **Widget** overlay: mode, CPU, GPU, RAM, VRAM, fans, battery. Scalable, configurable, optionally click-through.
- **Anti-cat**: locks keyboard and mouse after idle time or with **Predator + L**, with a siren and flashing screen on key presses. Unlock: **LCtrl + RShift + Q + P**. Synthetic input (e.g. from an AI agent) passes through. Ctrl+Alt+Del cannot be blocked; elevated windows may not be covered.

## Why not PredatorSense

These are the author's observations on their own laptop, not an independent study: PredatorSense installed about five services talking to each other over localhost, they used roughly 5–8% CPU at idle, and the software collected telemetry. That is a lot for switching modes and colours. PredatorGuard sends no telemetry.

## Install

1. Update the BIOS. Remove ThrottleStop from autostart, as it writes the same register.
2. Build with `publish.cmd` (.NET SDK required).
3. As administrator: `PredatorGuard.exe --setup-driver`, then `PredatorGuard.exe --install -p performance`.
4. Run `PredatorGuard.UI.exe`; it registers its own autostart.

Profiles (PL1/PL2): `performance` 115/157 W, `game` 55/157, `balanced` 35/55, `battery` 35/55.

## Disclaimer

This software writes CPU registers and controls fans. Use at your own risk. Tested only on the PHN16-72. Not affiliated with Acer.

## Credits

takaok5 (original tool and profiles), namazso (PawnIO), LibreHardwareMonitor (IntelMSR module, LGPL-2.1), Kevin Glynn (ThrottleStop).

Built together with **Claude** (AI by Anthropic).
