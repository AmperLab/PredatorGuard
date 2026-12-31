# PredatorGuard

[Русский](README.ru.md)

A lightweight open-source PredatorSense alternative for the **Acer Predator Helios Neo 16 (PHN16-72, i9-14900HX)**: CPU power limits, performance modes, fans, keyboard lighting, auto-tuning to your cooling, a core heat map, a monitoring widget and an "Anti-cat" input lock. C#, .NET, WPF. The UI is currently in Russian.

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

### Core map

![Core map: one row of the die is cooled worse than the other](screens/CoreMap.png)

## The problem

It started as a port of [takaok5's PredatorGuard](https://github.com/takaok5/PHN16-72-BSOD-Fix), part of a BSOD fix toolkit for this laptop. According to its author, PredatorSense rewrites the CPU power limit register (MSR 0x610) at runtime, which conflicts with Windows power management (`intelppm.sys`). The fix is to write safe PL1/PL2 values and set the hardware LOCK bit, so nothing can change them until reboot. The original author notes that a newer BIOS fixes the `intelppm` conflict, so update your BIOS first.

## Changes from the original

The original is a console tool that applies a fixed profile and exits.

| Original | Here |
|---|---|
| WinRing0: signed, but vulnerable and on Microsoft's blocklist; may require disabling Memory Integrity; driver files obtained manually | Signed [PawnIO](https://pawnio.eu) driver with the `IntelMSR` module (plus read-only `IntelMCHBAR`), installable from the app |
| Direct HWP (0x770/0x774) and turbo cap (0x1AD) writes | Native Windows power plan: EPP and P/E-core frequencies |
| `schtasks /sc onstart`, which by default does not run on battery | `--install`: XML task, exe in Program Files |
| Lock lost after hibernation or Fast Startup | `--watch` detects this and reapplies |
| Command line only | Daemon plus a dark-themed tray app |

## Added features

- Acer firmware modes (Turbo optional), separate choice for AC and battery, on-screen notifications.
- The **Predator** key opens settings.
- **Auto-tune** for CPU power and frequency to match your cooling, a reset to factory values and a comparison with them.
- **Core map**: shows where on the die heat escapes worst, i.e. where the heatsink contact is poor.
- One-minute **self-test**: power, temperature, fans, limits, Intel DTT driver.
- Fans: Auto, max, fixed speed or a custom curve with overheat protection.
- Per-profile keyboard lighting: 4-zone static, hardware effects and software animations (key ripple, rainbow flow); write your own in C#.
- **Widget** overlay: mode, CPU, GPU, RAM, VRAM, fans, battery. Scalable, configurable, optionally click-through.
- **Anti-cat**: locks keyboard and mouse after idle time or with **Predator + L**, with a siren and flashing screen on key presses. Unlock: **LCtrl + RShift + Q + P**. Synthetic input (e.g. from an AI agent) passes through. Ctrl+Alt+Del cannot be blocked; elevated windows may not be covered.

## Why not PredatorSense

These are the author's observations on their own laptop, not an independent study: PredatorSense installed about five services talking to each other over localhost, they used roughly 5–8% CPU at idle, and the software collected telemetry. That is a lot for switching modes and colours. PredatorGuard sends no telemetry.

## Install

1. Update the BIOS. Remove ThrottleStop from autostart, as it writes the same register.
2. Build with `publish.cmd` (.NET SDK required).
3. As administrator: `PredatorGuard.exe --setup-driver`, then one of:
   - `PredatorGuard.exe --install -p performance` locks the limits until reboot, so nothing can change them;
   - `PredatorGuard.exe --install -p performance --no-lock` keeps them adjustable, which auto-tune requires.
4. Run `PredatorGuard.UI.exe`; it registers its own autostart.

Reboot when switching between the two, as the lock cannot be cleared any other way. Without the lock, other software such as PredatorSense or ThrottleStop can change the limits too; PredatorGuard checks them every 5 minutes and restores its own.

Profiles (PL1/PL2): `performance` 115/157 W, `cool` 75/90, `game` 55/157, `balanced` 35/55, `battery` 35/55.

### Limits and modes

`-p` and the Acer mode are different things. `-p` sets a ceiling in MSR 0x610 and, without `--no-lock`, locks it until reboot; the firmware mode sets its own, usually lower, limit (MMIO). The CPU obeys the lower one, so use `-p performance` and switch Acer modes at runtime.

According to other projects, PL1 per mode on the PHN16-72 is Quiet 55 W, Balanced 85, Performance 95, Turbo 115.

On AC, EPP and the frequency cap follow the mode: Turbo 0% / 5.4 GHz, Performance 33% / 5.2, Balanced 50% / 4.5, Quiet 70% / 3.5, Eco 78% / 2.5. Override with `CpuEppPercent` and `CpuMaxMhz` in `%ProgramData%\PredatorGuard\settings.json`, then restart the task.

The daemon watches for the firmware pinning the CPU at the mode's minimum (25/35/45/60 W); it shows a notification and logs it. It cannot lift that limit.

## Tuning and diagnostics

Everything here runs from the app. Plug in the charger and close other programs first. Any test can be stopped at any time.

### Factory values and auto-tune

The CPU card on the Performance mode page. Requires `--no-lock`.

- **Factory values**: 95 W, no frequency cap.
- **Auto-tune** (4–7 minutes) finds the power at which the CPU settles around 90 °C, then a single-core frequency cap, which controls temperature spikes at idle. The result is applied and saved. It is tuned for the current fan settings, so choose those first.
- **Gap to factory values**: speed and power as percentages. Speed is compared with the same CPU at factory power before it heats up.

### Core map

About five minutes. The app heats each P-core and each four-core E-cluster in turn, three times, at the same frequency, and measures how much it warms up beyond the rest of the die. A spot is flagged only if it stands out in all three passes. A second view shows temperatures under full load.

The screenshot is from the author's laptop: under full load one row reached 95 °C while the other stayed at 71–75 °C. The hot strip matched the place where liquid metal had previously dried onto the die.

Limitations:

- it has 12 points and is not an image, so a spot between sensors is invisible;
- Intel does not publish where each core number sits. The layout was inferred from mutual heating on a single laptop, and which row is on top is unknown;
- small differences between cores are normal and also come from the sensors and the silicon itself.

### Self-test

10 seconds idle and 45 seconds of full load, then a plain verdict: all good, or what to fix. It changes no settings.

### If power is lower than expected

1. Run the self-test. It tells overheating from a power limit and checks the Intel DTT driver.
2. If the driver is not working, install DPTF from Acer's site. A Windows policy may be blocking it, because some BSOD guides block this driver on purpose.
3. For details, run Cinebench together with `PredatorGuard.exe --diag` as administrator. It only reads sensors. `--diag-modes` also switches modes by itself.

Sometimes the firmware pins the CPU at the mode's minimum (25/35/45/60 W), and the app cannot lift that. The cause is unknown. On the author's laptop it went away after booting an Ubuntu live USB, but that is a single case, not a proven fix.

### Where the reports are

`%ProgramData%\PredatorGuard`:

| File | Contents |
|---|---|
| `settings.json` | settings |
| `PredatorGuard.log` | daemon log |
| `selftest.txt` | last self-test |
| `autotune.txt` | last auto-tune |
| `coremap.txt` | last core map |
| `diag.txt` | last `--diag` |

Each run overwrites its report. Keep a copy to compare core maps before and after servicing.

## Disclaimer

This software writes CPU registers and controls fans. Use at your own risk. Tested only on the PHN16-72. Not affiliated with Acer.

## Credits

takaok5 (original tool and profiles), namazso (PawnIO), LibreHardwareMonitor (IntelMSR module, LGPL-2.1), [PawnIO.Modules](https://github.com/namazso/PawnIO.Modules) (IntelMCHBAR module, LGPL-2.1), Kevin Glynn (ThrottleStop).

Built together with **Claude** (AI by Anthropic).
