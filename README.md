<div align="center">

<img src="docs/images/logo.png" alt="Mechrevo Console Logo" width="84" height="84" />

# Mechrevo Console · 机械革命控制台

**A fast, lightweight, open-source Windows 11 control center for Mechrevo (TongFang) gaming laptops — built with WinUI 3, .NET 8, and C++20.**

Zero UAC prompts on launch, hardware-truth state initialization, custom fan curves, automatic game profile switching, MUX switch, battery health limits, display color calibration, and a unified Wireless Peripherals (Bluetooth + 2.4GHz USB) taskbar battery widget — **without uninstalling the stock OEM Control Center.**

<p>
  <a href="https://github.com/XinLinYu/mechrevo-console/releases/latest">
    <img src="https://img.shields.io/github/v/release/XinLinYu/mechrevo-console?style=flat-square&color=14B8A6&label=Release" alt="Latest Release" />
  </a>
  <a href="https://github.com/XinLinYu/mechrevo-console/releases">
    <img src="https://img.shields.io/github/downloads/XinLinYu/mechrevo-console/total?style=flat-square&color=0D9488&label=Downloads" alt="Total Downloads" />
  </a>
  <a href="https://github.com/XinLinYu/mechrevo-console/actions/workflows/release.yml">
    <img src="https://img.shields.io/github/actions/workflow/status/XinLinYu/mechrevo-console/release.yml?style=flat-square&label=Build" alt="Release Build Status" />
  </a>
  <img src="https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011%20x64-0078D6?style=flat-square" alt="Platform Windows 10/11 x64" />
  <img src="https://img.shields.io/badge/Stack-WinUI%203%20%C2%B7%20.NET%208%20%C2%B7%20C%2B%2B20-512BD4?style=flat-square" alt="WinUI 3 .NET 8 C++20" />
  <a href="LICENSE">
    <img src="https://img.shields.io/github/license/XinLinYu/mechrevo-console?style=flat-square&color=22C55E" alt="MIT License" />
  </a>
</p>

<p>
  <strong>English</strong> &nbsp;·&nbsp; <a href="README.zh-CN.md">简体中文</a>
  &nbsp;&nbsp;|&nbsp;&nbsp;
  <a href="https://github.com/XinLinYu/mechrevo-console/releases/latest"><strong>Download Latest Release</strong></a>
  &nbsp;·&nbsp;
  <a href="#key-features">Features</a>
  &nbsp;·&nbsp;
  <a href="#supported-hardware">Supported Devices</a>
  &nbsp;·&nbsp;
  <a href="#build-from-source">Build from Source</a>
</p>

<br />

<img src="docs/images/overview-dark.png" alt="Mechrevo Console Dark Mode Overview" width="100%" />

</div>

---

## Why Mechrevo Console?

Stock OEM laptop utilities are often heavy, slow to open, trigger UAC prompts on every launch, and leave multiple background processes running. **Mechrevo Console** is a clean-room open-source replacement engineered specifically for speed, hardware safety, and modern Windows 11 ergonomics.

| Capability | Mechrevo Console (Open Source) | Stock OEM Control Center |
| :--- | :--- | :--- |
| **Launch & Background Footprint** | Opens instantly with **no UAC prompt**; closing frees UI memory and keeps only a tiny tray helper | Heavy background daemons and frequent UAC / duplicate popups |
| **Performance & Fan Curves** | 4 performance modes with per-model EC watt ceilings, live SmartAPC GPU power guardrails, CPU/GPU power & offset tuning, draggable dual fan curves with **`ApExist` handshake, full 16-point read-back verification, hardware rollback & 85°C safety floor** | Basic presets, rigid UI |
| **Game Auto-Switching** | One-click import from **Steam, Epic, Ubisoft & EA** with real `.exe` icons; respects manual switches in-game and always restores pre-game mode on exit | Manual setup or missing |
| **Wireless Peripherals & Taskbar** | Unified **Wireless Peripherals** view (Bluetooth Classic/BLE + 2.4GHz USB L1/L2 receivers, 10 vector SVGs + liquid wave orb) + **Windows taskbar battery widget** (6 styles, auto-avoidance, animated flyout) | Not available |
| **Design & Experience** | Native WinUI 3 flat design, aluminum light-mode keyboard, reactive display canvas, theme-adaptive DPI-aware Lucide OSD, 240Hz Bezier motion with idle auto-pause, `Ctrl + K` search | Legacy UI |
| **Safety & Reversibility** | **Hardware-truth initialization** (preserves live machine state on boot), honest three-state status (`Unavailable` / `Unsupported` / `View-Only`), unified privilege confirmation modal, **3-tier compatibility gate** with isolated authoritative consent & **zero-UAC bidirectional OEM handoff** | Requires manual uninstall / repair |

---

## Screenshots

| Daytime Light Mode | Performance & Custom Fan Curves |
| :---: | :---: |
| ![Light Mode Overview](docs/images/overview-light.png) | ![Performance and Fan Curves](docs/images/performance-dark.png) |
| **Keyboard RGB Preview & Dual-Scene Brightness** | **Display Presets & Factory Color Calibration** |
| ![Keyboard Backlight](docs/images/lighting-dark.png) | ![Display Color Control](docs/images/display-dark.png) |
| **Bluetooth Devices & Taskbar Battery Settings** | **Windows Taskbar Bluetooth Battery (6 Selectable Styles)** |
| ![Bluetooth Taskbar Settings](docs/images/bluetooth-taskbar-dark.png) | ![Taskbar Bluetooth 6 Styles](docs/images/taskbar-styles-dark.png) |

---

## Key Features

- **Unified Overview Dashboard**: Real-time monitoring of performance mode, CPU/GPU temperatures, clocks & wattage, dual fan RPMs, battery health, keyboard backlight, and quick hardware toggles on a single glanceable screen.
- **Performance & Thermal Control**: Switch between Office, Balanced, Turbo, and Custom modes plus One-Click Fan Boost, displaying real per-model EC watt targets and dynamic PL1/PL2/PL4/GPU TGP ceilings. Fine-tune CPU power limits, Intel/AMD TCC offset, AMD VRM current release (on confirmed AC), voltage offset (auto-gated on unsupported/AMD platforms), GPU clock/memory offsets, Dynamic Boost (guarded by **live pre-write SmartAPC validation** that rejects OEM/driver bound conflicts and stale caches), WhisperMode 2.0 with driver rollback, and independent or linked dual fan curves — with **`EC[1857]` `ApExist` handshake, auto-switch to Custom mode on curve edits, full 16-point read-back verification, and automatic EC rollback on write failure**.
- **App & Game Profile Binding**:
  - One-click **Import Platform Games** scans locally installed **Steam, Epic Games, Ubisoft Connect, and EA App** titles with real `.exe` icons, platform filters, and multi-executable selection.
  - Also supports drag-and-drop `.exe`/`.lnk` files and running app selection.
  - Automatically switches to your chosen performance profile when a game launches, respects manual mode changes while playing, and **reliably restores your pre-game baseline mode** once all bound games exit — with native Windows toast notifications.
- **Wireless Peripherals & Windows Taskbar Battery Widget**:
  - Unified **Wireless Peripherals** dashboard supporting **Bluetooth Classic / BLE** and **2.4GHz USB wireless receivers** (L1 presence + L2 cross-process HID protocol battery probing with named mutex isolation), strictly aligned with authoritative Windows link channels to eliminate ghost BLE connections, plus event-driven discovery and short-sleep grace tracking.
  - Displays category, manufacturer, model, firmware, signal, and TWS multi-cell Left/Right/Case battery with tailored minimalist SVGs across **10 device categories** and a GPU **dual-layer interleaved liquid wave** charging orb.
  - **Windows Taskbar Battery Strip**: Pins cleanly to the left of the Windows taskbar overflow chevron (`^`), automatically cascading left past existing third-party icons with zero overlap. Offers **6 selectable styles**, an animated flat quick flyout with vector arrow centered above the clicked icon, fullscreen auto-hide, and theme-adaptive DPI-aware Lucide OSD overlays.
- **Keyboard Backlight**: Interactive full-size keyboard preview (with machined aluminum aesthetic in Light mode) supporting Static, Breathing, Rainbow, and Timed Cycle effects, **separate AC & Battery brightness memory**, plus lid-close and idle auto-off power saving.
- **Battery Health Protection**: Choose `100% Full`, `80% Balanced`, `60% Longevity`, or custom charge start/stop thresholds to preserve battery lifespan during long plugged-in sessions.
- **Display & Color Management**: Reactive display calibration canvas with 7 real-time visual presets (Standard, Vibrant, Reading, Video, Low Blue Light, Cinema, Photo), live color temperature/vibrance/contrast/gamma/RGB tuning, and one-click factory ICC color calibration loading synchronized with live Windows WCS/GDI32 state.
- **General & MUX Switch**: Supports both **Intel and AMD MUX** codecs with Session-1 internal-panel `QueryDisplayConfig` topology caching and 3-dimension MUX state separation (current active internal output / pending reboot target / software switch capability, showing `View-Only` with BIOS guidance when firmware does not expose software switching). Actions that genuinely require elevated hardware service privileges trigger a **unified secondary-confirmation modal** (Enable Takeover / Relaunch as Administrator / Cancel) instead of forcing manual restarts. Also manages Win-key lock, Precision TouchPad, verified read-back USB sleep charging, Fn-lock, AC recovery, webcam, hardware OSD overlay, and instant display off via atomic field-level patches.
- **Hardware-Truth Initialization, Zero-UAC Bidirectional Handoff, Safety & Deep Diagnostics**:
  - **True Hardware State Initialization**: Cold launch synchronizes live EC, UEFI, WCS ICC, GDI32 Gamma, and OS settings directly; the elevated service defaults to **Keep Current Machine State** on boot rather than overwriting EC modes, and every hardware card honestly distinguishes `Unavailable (Retryable)`, `Unsupported`, and `View-Only`.
  - **Zero-UAC Bidirectional OEM Handoff**: Once lossless takeover is configured, **Complete Exit** or turning off **AutoStart** safely write-locks EC channels, releases `ApExist`, and hands control back to OEM services (`GCUBridge`) with verified port/PID readiness; reopening Mechrevo Console silently re-acquires control with zero UAC prompts and strict single-writer EC exclusivity.
  - **Three-Tier Hardware Compatibility Gate & Authoritative Consent Store**: Dynamically reads the real PC model & panel; verified models unlock immediately, other Mechrevo / TongFang laptops store **Experimental Compatibility Mode** authorization in an isolated, cross-process locked authoritative consent record (`console-state.json.consent.json`) that never grants hardware writes from legacy mirrors or rollback backups, and unrelated PCs remain strictly locked.
  - **One-Click Privacy-Sanitized Deep Diagnostics & Runtime Log**: Read-only, zero-write diagnostics capture OEM capability matrices, validated UEFI `Win32Error` + candidate variables, pure-managed PE export lists of OEM native modules (no DLL execution), `root\WMI` OEM ACPI classes, EC baselines, GPU TGP bounds, active GPU/display topology, and HID VID/PIDs with zero personal identifiers; complemented by a cross-session 2 MB rolling `runtime.log` for tracing handoff, MUX, fan, and guardrail transitions.
  - **Thermal Floor & Live Battery Guardrail**: Enforces a minimum fan curve floor above 85°C, validates live Win32 `GetSystemPowerStatus` (fail-closed on battery or unknown power state) across power limits, temperature limits, and fan curves, and rolls back automatically after unexpected power loss or crash.

---

## Supported Hardware

> [!IMPORTANT]
> **Currently, only the Mechrevo Kuangshi 16 Pro (`GM6PQ7X`) has been fully adapted and verified end-to-end on physical hardware.** Other Mechrevo models can be tested via Experimental Compatibility Mode — please review the details below before use.

### 1. Fully Verified Hardware Configuration

| Component | Verified Hardware (Mechrevo Kuangshi 16 Pro) |
| :--- | :--- |
| **Model / Chassis** | Mechrevo Kuangshi 16 Pro (`GM6PQ7X` / TongFang chassis · EC `ProjectId = 16`) |
| **Processor** | Intel Core i9-13900HX (PL1/PL2/PL4 power limits, TCC offset & core voltage offset verified) |
| **Discrete GPU** | NVIDIA GeForce RTX 4070 Laptop GPU (115W cTGP + 25W Dynamic Boost, MUX switch, clock offsets, thermal limit & WhisperMode 2.0 verified) |
| **Built-in Display** | 16" 2560 × 1600 · 240Hz (`BOE0A3B`, factory ICC calibration & real-time color presets verified) |
| **Cooling & Fans** | Dual-fan RAM Fan 1.5 (16-point curves + 85°C safety floor + One-Click Fan Boost) |
| **Keyboard & Battery** | Single-zone EC RGB keyboard (dual AC/DC brightness) · 3-tier & custom charge limits (62.32 Wh) |
| **Hardware Channels** | Stock `UWACPIDriver` kernel driver + BIOS WMI + UEFI `UniWillVariable` + NVAPI |

### 2. Other Mechrevo Models: Experimental Compatibility Mode

- **Eligible Models**: Other **TongFang / Uniwill** Mechrevo laptops (e.g., Aurora X / 极光 X, JiaoLong / 蛟龙, YaoShi / 耀世, YiLong / 翼龙, WuJie / 无界) with the stock OEM ACPI driver or Control Center environment intact.
- **How to Try**: On first launch, the app detects the real model name and offers **Enable Experimental Compatibility Mode**. All safety guardrails (85°C thermal floor, battery power lock, crash rollback) stay active, and you can revoke or restore the stock OEM console in one click inside **My Device**.
- **Expectations**: Intel dual-fan models sharing the same TongFang EC protocol (such as Aurora X) typically work well out of the box. As of `v1.4.0`, AMD platforms (such as JiaoLong / 蛟龙) also benefit from AMD MUX encoding, Session-1 internal-panel display topology caching (`View-Only` when BIOS does not expose software MUX), AMD TCC/VRM power handling, live SmartAPC GPU power guardrails, RAM Fan 1.5 `ApExist` custom curve activation with 16-point read-back verification, zero-UAC bidirectional OEM handoff, and automatic voltage-offset gating; models with USB HID 4-zone/per-key RGB keyboards or tri-fan/liquid cooling may still need targeted model profiles.
- **Upgrade Note (from `v1.3.0`)**: Starting in `v1.4.0`, Experimental Compatibility Mode authorization is stored in a dedicated authoritative file (`console-state.json.consent.json`). Users upgrading from `v1.3.0` on unverified models simply confirm Experimental Compatibility Mode once after upgrading; all ordinary settings, fan curves, and game bindings are preserved automatically.
- **Unrelated PCs**: Launching on non-Mechrevo / non-TongFang PCs automatically locks all controls and background services.

### 3. Reporting Issues or Requesting New Model Adaptation (Diagnostic Report First!)

> [!TIP]
> **If you encounter an issue or want your Mechrevo model officially adapted, please attach a diagnostic report BEFORE describing the issue:**
> 1. Click **Copy Diagnostics** in the startup prompt or under **My Device → Adaptation Diagnostics**.
> 2. Follow the in-app prompt to **Enable Takeover & Copy Full Report** or **Relaunch as Administrator & Auto-Copy** (strictly read-only — never modifies hardware settings, and automatically strips usernames, serial numbers, UUIDs, and MAC addresses).
> 3. Open a [GitHub Issue](https://github.com/XinLinYu/mechrevo-console/issues), paste the full report, check off the built-in **8-item verification checklist**, and describe what worked or didn't work.

### 4. Keep Stock ACPI Driver Intact (100% Lossless Takeover)

- Do **not** uninstall the stock Mechrevo ACPI driver or OEM Control Center beforehand. Mechrevo Console performs a **snapshot-based lossless takeover** that cleanly suppresses all OEM UWP / Run / Scheduled Task / Startup entries (so the stock app will not pop up after reboot) and can restore the original OEM setup 100% in one click anytime.

---

## Quick Start

### Option 1: Official Windows Installer (Recommended)

Download **`MechrevoConsole-Setup-vX.Y.Z-x64.exe`** from [GitHub Releases](https://github.com/XinLinYu/mechrevo-console/releases/latest) and run it:

- **Built-in Auto-Updater**: Checks GitHub Releases on launch, downloads updates silently in the background, verifies **SHA-256 checksums**, and lets you upgrade in one click from the top-left badge.
- **Smart In-Place Upgrade**: Automatically stops running instances/services and upgrades cleanly while preserving your personal settings, fan curves, and game bindings.
- **100% Lossless Restore**: Restore the original OEM Control Center anytime from **My Device** inside the app or by uninstalling from Windows **Installed Apps**.

> A portable build (`MechrevoConsole-Portable-vX.Y.Z-win-x64.zip`) and `SHA256SUMS.txt` are also provided on every release.

### Option 2: Manual Takeover / Restore Scripts

```powershell
# Enable full hardware control (Run as Administrator)
powershell -ExecutionPolicy Bypass -File .\tools\Install-Takeover.ps1

# Restore original OEM Control Center anytime (Run as Administrator)
powershell -ExecutionPolicy Bypass -File .\tools\Restore-OriginalConsole.ps1
```

User settings, game bindings, logs, and update caches are stored in `C:\ProgramData\MechrevoConsole` (override via environment variable `MECHREVO_CONSOLE_DATA_DIR`).

---

## Build from Source

### Prerequisites

- Windows 10 (19041+) or Windows 11 (`x64`)
- [.NET 8 SDK (x64)](https://dotnet.microsoft.com/download/dotnet/8.0)
- `clang++` from LLVM-MinGW or MSYS2 UCRT64 (in `PATH`, or via `$env:MECHREVO_CLANGXX`), or Visual Studio C++ Desktop Build Tools (`cl.exe`)

```powershell
# 1. Build C++20 native hardware bridge DLL
powershell -ExecutionPolicy Bypass -File .\src\Mechrevo.Hardware.Native\build-native.ps1

# 2. Build solution and run all unit tests
dotnet build .\MechrevoConsole.sln -c Release -p:Platform=x64
dotnet test .\tests\Mechrevo.Hardware.Tests\Mechrevo.Hardware.Tests.csproj -c Release -p:Platform=x64

# 3. Publish standalone binaries to .\app\
dotnet publish .\src\Mechrevo.Service\Mechrevo.Service.csproj -c Release -p:Platform=x64 -o .\app\Service
dotnet publish .\src\Mechrevo.TrayOsd\Mechrevo.TrayOsd.csproj -c Release -p:Platform=x64 -o .\app\TrayOsd
dotnet publish .\src\Mechrevo.Console\Mechrevo.Console.csproj -c Release -p:Platform=x64 -o .\app\Console
```

<details>
<summary><strong>Developer Documentation & Project Architecture (Click to expand)</strong></summary>

- [Domain Glossary (`GLOSSARY.md`)](GLOSSARY.md)
- [GM6PQ7X Hardware Protocol & Register Reference](docs/architecture/hardware-protocol-reference.md)
- [Wireless Peripheral Protocol Reference](docs/architecture/wireless-peripheral-protocol-reference.md)
- Architecture Decision Records (ADRs):
  - [ADR-0001: Independent Hardware Control Engine](docs/adr/0001-independent-hardware-engine.md)
  - [ADR-0002: Hybrid WinUI 3 + C++20 Stack & 3-Process Topology](docs/adr/0002-hybrid-winui3-and-split-service-topology.md)
  - [ADR-0003: Session 0/1 Boundary & Process-Lifecycle App Binding](docs/adr/0003-session-boundary-and-app-binding.md)
  - [ADR-0004: Cross-Session Shared Runtime Data Directory](docs/adr/0004-cross-session-runtime-paths.md)
  - [ADR-0005: Inno Setup 6 Packaging & GitHub Releases Auto-Update](docs/adr/0005-installer-and-auto-update-architecture.md)
  - [ADR-0006: Safe Hardware Write Routing & Bounded Platform Game Discovery](docs/adr/0006-hardware-write-safety-and-bounded-game-import.md)
  - [ADR-0007: Compatibility Gate, Non-Blocking Bluetooth Observer & Unified Exit Restore](docs/adr/0007-compatibility-gate-bluetooth-observer-and-binding-restore.md)
  - [ADR-0008: Zero-Injection Taskbar Bluetooth Battery Widget & Bidirectional Sync](docs/adr/0008-taskbar-bluetooth-battery-widget.md)
  - [ADR-0009: Three-Tier Compatibility Gate, Experimental Mode & Snapshot Lossless Takeover](docs/adr/0009-tiered-compatibility-and-snapshot-takeover.md)
  - [ADR-0010: Three-Channel Native Bluetooth Observation, Atomic State & Complete Shutdown](docs/adr/0010-resilient-bluetooth-observation-atomic-state-and-complete-shutdown.md)
  - [ADR-0011: Unified Wireless Peripheral Observer & L1/L2 USB Receiver Tiers](docs/adr/0011-unified-wireless-peripheral-observer-and-usb-receiver-tiers.md)
  - [ADR-0012: Event-Driven Wireless Discovery, Short-Sleep Grace & Taskbar Resilience](docs/adr/0012-wireless-event-discovery-grace-and-taskbar-resilience.md)
  - [ADR-0013: Experimental Consent Authority, Locked Read-Only Device Info & Variable UEFI MUX](docs/adr/0013-experimental-consent-authority-and-variable-uefi-mux.md)
  - [ADR-0014: Hardware-Truth Init, Authoritative BLE Link, Fan `ApExist` Handshake & Dual-Track Elevation](docs/adr/0014-hardware-truth-init-ble-authority-and-apexist-fan.md)
  - [ADR-0015: Zero-UAC Bidirectional OEM Handoff, Session-1 Display Topology Caching & Live Battery Guardrails](docs/adr/0015-zero-uac-bidirectional-oem-handoff.md)

```text
src/
├── Mechrevo.Console/          # WinUI 3 desktop UI application
├── Mechrevo.TrayOsd/          # Lightweight tray daemon, OSD overlay & taskbar Bluetooth battery widget
├── Mechrevo.Service/          # Elevated Windows service for boot mode restore & low-level hardware I/O
├── Mechrevo.Hardware.Core/    # Hardware engines, compatibility gate, Bluetooth service, taskbar geometry & app binding
├── Mechrevo.Hardware.Native/  # C++20 native driver & UEFI bridge library
├── Mechrevo.Controls/         # Win2D custom gauges, liquid wave battery orb & vector device illustrations
├── Mechrevo.Motion/           # 240Hz GPU Cubic-Bezier motion system
└── Mechrevo.Contracts/        # Shared cross-process IPC models & preferences contracts
```

</details>

---

## Contributing & License

Contributions, bug reports, UI polish ideas, and new Mechrevo / TongFang model compatibility reports are welcome! If you find this project helpful, consider giving it a **Star** to help more laptop users discover it.

Licensed under the [MIT License](LICENSE).
