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

Profiles (PL1/PL2): `performance` 115/157 W, `cool` 75/90, `game` 55/157, `balanced` 35/55, `battery` 35/55.

### Limits and modes

`-p` and the Acer mode are different things. `-p` sets and locks a ceiling in MSR 0x610 until reboot; the firmware mode sets its own, usually lower, limit (MMIO). The CPU obeys the lower one, so use `-p performance` and switch Acer modes at runtime.

According to other projects, PL1 per mode on the PHN16-72 is Quiet 55 W, Balanced 85, Performance 95, Turbo 115.

On AC, EPP and the frequency cap follow the mode: Turbo 0% / 5.4 GHz, Performance 33% / 5.2, Balanced 50% / 4.5, Quiet 70% / 3.5, Eco 78% / 2.5. Override with `CpuEppPercent` and `CpuMaxMhz` in `%ProgramData%\PredatorGuard\settings.json`, then restart the task.

The daemon watches for the firmware pinning the CPU at the mode's minimum (25/35/45/60 W); it shows a notification and logs it. It cannot lift that limit.

**Auto-tune** (the CPU card on a profile page) finds the power and frequency the current cooling can sustain and shows the gap to factory values. It needs `--install -p performance --no-lock` and a reboot, because LOCK prevents runtime changes.

**Core map** heats each P-core and E-core cluster in turn and shows where heat escapes worst. It has 12 points; the core-to-location mapping is inferred, as Intel does not publish it.

**Self-test** in the app: 10 seconds idle and 45 seconds of load, then a verdict on power, temperature, fans, limits and the Intel DTT driver. Measurements go to `PredatorGuard.log` and `selftest.txt`.

If power is lower than expected, run Cinebench together with `PredatorGuard.exe --diag`.

## Disclaimer

This software writes CPU registers and controls fans. Use at your own risk. Tested only on the PHN16-72. Not affiliated with Acer.

## Credits

takaok5 (original tool and profiles), namazso (PawnIO), LibreHardwareMonitor (IntelMSR module, LGPL-2.1), Kevin Glynn (ThrottleStop).

Built together with **Claude** (AI by Anthropic).
