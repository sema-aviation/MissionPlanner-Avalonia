# Architecture & Core Patterns

## Overview

`MissionPlannerAvalonia` is a native cross-platform (.NET 10 + Avalonia 11.3) UI layer built on top of the official ArduPilot Mission Planner protocol/logic libraries (`external/MissionPlanner` git submodule).

```
┌──────────────────────────────────────────────────────────┐
│  Avalonia UI (Views / Controls)                          │
│  MainWindow -> FlightData | Plan | Setup | Config | Sim  │
├──────────────────────────────────────────────────────────┤
│  ViewModels (CommunityToolkit.Mvvm)                      │
│  ConnectionVM | FlightDataVM | BackstageVM | ParamField  │
├──────────────────────────────────────────────────────────┤
│  Platform Services (src/MissionPlannerAvalonia/Services) │
│  AppPaths | MavLinkTransportRelease | ProgressDialogs    │
│  Dialogs | Updater | LuaScriptHost | Speech | Sitl       │
├──────────────────────────────────────────────────────────┤
│  Upstream Submodule (external/MissionPlanner/ExtLibs)    │
│  MAVLinkInterface | CurrentState | Comms | Utilities     │
│  (Build-time compatibility patches: Directory.Build.targets)
└──────────────────────────────────────────────────────────┘
```

## Key Architectural Mechanisms

### 1. Non-Invasive Upstream Patching (`Directory.Build.targets`)
To keep `external/MissionPlanner` clean and upgradable while fixing CoreCLR / .NET 10 incompatibilities, `Directory.Build.targets` generates intermediate patched copies during `CoreCompile`:
- **Security package overrides:** Upgrades vulnerable transitive dependencies (`log4net`, `SharpCompress`, `SkiaSharp`).
- **Thread-safe `Settings` & writable Unix paths:** Converts `Settings.config` to `ConcurrentDictionary<string, string>`, adds locking to `Settings.Instance` and `Settings.Save()`, injects `CustomDataDirectory`, and adds `src/UpstreamCompat/MonoRuntimeSettingsCompatibility.cs` so Unix builds never attempt to write to read-only `/usr/share/Mission Planner/`.
- **Session-only `MAVState` params:** Disables upstream's undisposed background `paramcache` timer so stale parameters from a previous vehicle cannot bleed across connections.

### 2. User-Writable Paths (`Services/AppPaths.cs`)
`AppPaths.Initialize()` runs in `Program.Main` before Avalonia startup. It resolves OS-standard config/data/cache/state directories (macOS `Library/Application Support` & `Caches`, Linux XDG, Windows `%APPDATA%`/`%LOCALAPPDATA%`) and configures `Settings.AppConfigName`, `Settings.CustomDataDirectory`, `srtm.datadirectory`, `logdirectory`, and `CrashLogPath`.

### 3. Connection, Serial Discovery & Non-Blocking Transport Lifecycle
- `AppState.comPort` is the shared `MAVLinkInterface`; `AppState.RunMavCommandAsync` serializes ad-hoc parameter/command writes through `AppState.MavCommandLock` so background commands do not collide on `giveComport`.
- `AppState.PlannerSettingChanged` broadcasts live `ConfigPlannerView` changes (`hudcolor`, `CHK_hudshow`, `NUM_tracklength`, `CHK_maprotation`, `SlowMachine`, `displayview`, `speechenable`, etc.) to active views/controls without requiring restart.
- `Services.SerialPortDiscovery` centralizes cross-platform port discovery (macOS `/dev/cu.*` preference to avoid DCD-blocking `/dev/tty.*`, Linux deduping) across `ConnectionViewModel`, `InstallFirmwareViewModel`, and all serial peripheral pages.
- `AppState.TransportRelease` (`MavLinkTransportRelease`) atomically replaces `MAVLinkInterface._baseStream` with a closed sentinel via `[UnsafeAccessor]` and closes/disposes the old transport on a dedicated `LongRunning` thread so unplugged USB flight controllers never block UI/exit threads.
- `ConnectionViewModel` starts `SerialReaderLoop` **before** `MAVLinkInterface.Open()` (matching upstream `MainV2` so `getVersion()` and MAVFTP `@PARAM/param.pck` succeed on initial connect), supports `Params_BG` background param loading, wires `CHK_resetapmonconnect`/`CHK_rtsresetesp32` DTR/RTS flags, snapshots `MAVlist.ToArray()`, throttles idle polling (`15 ms`), gates `UpdateCurrentSettings` to ~20 Hz, and detects silent USB unplug via consecutive heartbeat write failures.

### 4. Screen, Backstage & Render Performance Lifecycle
- `MainWindowViewModel` owns a single shared `ConfigParamLoadingViewModel` across `Setup` and `Config`, tracks the active top-level screen, and notifies `FlightData.IsActive` and `Setup`/`Config.SetScreenActive(bool)`.
- `BackstageViewModel` implements `IDisposable`, honors `displayview == "Basic"` for `IsAdvanced` pages, and drives `IBackstageLifecycle` (`OnActivated` / `OnDeactivated`) across all 12 timer-driven Backstage pages + `ConfigParamLoadingViewModel` so zero hidden timers tick.
- `HudControl` uses demand-driven easing (stops `_ease` when converged, restarts on telemetry change), a bounded 512-entry `FormattedText` cache, static pens/brushes, and a flashing `NO HEARTBEAT` warning after 4 s silence.
- `MapView` uses a `Queue<Coordinate>` ring buffer bound to `NUM_tracklength`, and `FlightPlannerMap` coalesces waypoint/group drag redraws via `MoveWaypointsBatch` + 16 ms (~60 Hz) throttling.
- `App.axaml.cs` disposes `MainWindowViewModel`, stops `Speech` and `SitlLauncher`, and persists `Settings.Instance.Save()` on exit.

### 5. Automated Verification Stack (`tests/MissionPlannerAvalonia.Tests`)
- **Unit & security regressions** (`AuditRegressionTests.cs`, `UpdaterTests.cs`, `MissionFileTests.cs`, `GeoTests.cs`, `ParamFieldTests.cs`, `SecureCommandSignTests.cs`, `ShellSmokeTests.cs`).
- **Mock Cube Black MAVLink v2 E2E & stress suite** (`MockMavLinkEndToEndTests.cs`): in-memory `ICommsSerial` autopilot testing connect/params/telemetry/param-write/disconnect, 120-`STATUSTEXT` + `NaN` bursts, abrupt USB unplug + hanging driver `Close()`, 5-cycle rapid stress, 25+ Setup/Config backstage pages, and 120-frame HUD benchmark.
- **Real flight log & live SITL suite** (`FlightVerificationTests.cs`): opt-in via `MP_FLIGHT_LOG_DIR` (`.bin` + `.tlog` replay) and `MP_SITL_HOST`/`MP_SITL_PORT`/`MP_SITL_TYPE` (live ArduPlane/ArduCopter SITL full mission/mode/param/backstage verification).

### 5. Reusable Configuration Engines
- **Param-page engine:** `ParamPageBase` + `ParamField` + `Controls/ParamFieldsView.axaml` (supports numeric, combo, bool, and bitmask fields with MAVFTP-to-MAVLink fallback).
- **Action-page engine:** `ActionPageViewModel` + `Views/ActionPageView.axaml`.
