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

### 3. Connection & Non-Blocking Transport Lifecycle
- `AppState.comPort` is the shared `MAVLinkInterface`.
- `AppState.TransportRelease` (`MavLinkTransportRelease`) atomically replaces `MAVLinkInterface._baseStream` with a closed sentinel via `[UnsafeAccessor]` and closes/disposes the old transport on a dedicated `LongRunning` thread. This prevents UI/exit hangs if an unplugged USB flight controller blocks inside the OS serial driver's `Close()`.
- `ConnectionViewModel.SerialReaderLoop` snapshots `MAVlist.ToArray()`, throttles idle polling (`15 ms`), gates `UpdateCurrentSettings` to ~20 Hz, and detects silent USB unplug via consecutive heartbeat write failures.

### 4. Screen & Backstage Lifecycle
- `MainWindowViewModel` tracks the active top-level screen and notifies `FlightData.IsActive` and `Setup`/`Config.SetScreenActive(bool)`.
- `BackstageViewModel` implements `IDisposable` and drives `IBackstageLifecycle` (`OnActivated` / `OnDeactivated`) on page selection and screen switching so background timers and hardware listeners stop when a page is inactive.
- `App.axaml.cs` disposes `MainWindowViewModel`, stops `Speech` and `SitlLauncher`, and persists `Settings.Instance.Save()` on exit.

### 5. Reusable Configuration Engines
- **Param-page engine:** `ParamPageBase` + `ParamField` + `Controls/ParamFieldsView.axaml` (supports numeric, combo, bool, and bitmask fields with MAVFTP-to-MAVLink fallback).
- **Action-page engine:** `ActionPageViewModel` + `Views/ActionPageView.axaml`.
