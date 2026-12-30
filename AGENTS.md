# Engineering & Agent Guidelines (`AGENTS.md`)

This document is the canonical engineering contract for both human contributors and AI coding agents working on **MissionPlanner-Avalonia**.

## 1. Priority Hierarchy (Non-Negotiable)

When making trade-offs, follow this strict order:

1. **Flight & Hardware Safety** — Never risk incorrect parameters, unexpected motor spin, wrong firmware images, or silently dropped commands on real autopilots (Cube/Pixhawk/ArduPilot).
2. **Crash-Freedom & Thread Safety** — No unhandled exceptions on the Avalonia UI thread, no deadlocks on physical USB unplug, no concurrent collection corruption.
3. **Security** — Treat MAVLink payloads, remote filenames, update manifests, `.lua` scripts, `.kml`/`.kmz`/`.tlog`/`.bin` files, and CI refs as untrusted inputs.
4. **UI Responsiveness & Resource Discipline** — Never freeze the UI thread on serial/disk/network I/O, never run hidden timers or unbounded per-frame allocations.
5. **Upstream Feature Parity** — Match [ArduPilot/MissionPlanner](https://github.com/ArduPilot/MissionPlanner) closely, **never** by shipping fake controls, stubbed safety checks, or rushed copy-paste code.

## 2. Upstream Backend Boundary (`external/MissionPlanner`)

Mission Planner's core libraries live in the pinned git submodule `external/MissionPlanner` (`netstandard2.0`). Never edit files inside the submodule directly; use MSBuild build-time compatibility targets in `Directory.Build.targets` when an upstream bug must be fixed without forking.

Known upstream hazards every contributor must account for:
- **Non-thread-safe collections:** `MAVLinkInterface.MAVlist`, `CurrentState.messages`, and `MAVLinkParamList` are mutated on background MAVLink threads. Always snapshot (`MAVlist.ToArray()`) and catch `Exception` (not only `InvalidOperationException` — `List<T>.ToArray()` throws `ArgumentException`/`IndexOutOfRangeException` on concurrent growth).
- **Non-thread-safe `Settings` & CoreCLR `/usr/share` trap:** Upstream `Settings.config` and `Settings.GetDataDirectory()` are patched in `Directory.Build.targets` and initialized via `Services.AppPaths.Initialize()`. Always use `AppPaths` for user-writable config/data/cache/state paths — never write to `AppContext.BaseDirectory`.
- **Blocking physical USB `Close()`:** Unplugging a real Cube/Pixhawk over USB can make OS serial `Close()` block indefinitely. Always detach/release transports via `AppState.TransportRelease` (never call synchronous `_comPort.Close()` on UI/exit threads).
- **Static UI hooks:** Upstream code invokes `CustomMessageBox.ShowEvent`, `MAVLinkInterface.CreateIProgressReporterDialogue`, and `CommsBase.Settings`. Keep these wired in `AppState.cs`, and wrap `BeginInvoke` callbacks in `try/catch`.
- **Side-effecting `CurrentState` properties:** Never reflect over all `CurrentState` properties on a fast timer (`GeoFenceDist` runs LINQ/polygon math; `localsnrdb`/`remotesnrdb` mutate state; `Location` allocates). Gate Status reflection to when the Status tab is visible and exclude known side-effecting properties.

## 3. Avalonia UI, Threading & Performance Invariants

- **Zero unprotected `DispatcherTimer` ticks or `async void` handlers:** Wrap every timer callback, `async void` UI handler, and MAVLink `[RelayCommand]` in `try/catch`. An uncaught exception on the UI thread terminates the entire GCS immediately.
- **Stop work when hidden:** `MainWindow` hosts all top-level screens simultaneously. Controls and ViewModels must check `IsEffectivelyVisible` / `IsActive` and stop/skip timers and redraws when not visible.
- **Mandatory page lifecycle:** Every Backstage page with timers, MAVLink subscriptions, serial ports, or native handles must implement `IBackstageLifecycle` (`OnActivated` / `OnDeactivated`) and `IDisposable`. `BackstageViewModel` manages activation/disposal.
- **No synchronous I/O on the UI thread:** Serial/MAVLink calls (`getParamList`, `setParam`, `doCommand`, `Open`), `srtm.getAltitude` (reads `.hgt` 2 bytes at a time), HTTP requests, and `.bin`/`.tlog` parsing must run off the UI thread (`AppState.RunMavCommandAsync(...)` for serialized MAVLink writes/commands, `Task.Run` for disk/network).
- **Defensive telemetry math & locale safety:** Real flight controllers emit `NaN` and `±Infinity` before sensor/EKF lock. Remember that in C# **`double.NaN <= 0` is `false`** and **`Math.Clamp(double.NaN, a, b)` returns `NaN`**. Always guard with `double.IsFinite(...)` before clamping, converting to `int`, rotating matrices, or projecting coordinates (`lat` clamped to `[-85.0511, 85.0511]`). Always parse/format coordinates, altitudes, speeds, and mission files with `CultureInfo.InvariantCulture` (never current culture — breaks on Turkish/European decimal commas).
- **No per-frame graphics churn:** Cache static `Pen`, `Brush`, `SolidColorBrush`, and `FormattedText` instances (`HudControl` uses demand-driven easing that stops when converged + bounded 512-entry text cache). Batch `LivePlot` series updates (`FlushRefresh()` once per tick) and coalesce map waypoint drag updates (`MoveWaypointsBatch` + 60 Hz throttle). Dispose native resources (`LibVLC`, `MediaPlayer`, `WriteableBitmap`, `CancellationTokenSource`, `CancellationTokenRegistration`).

## 4. Real-Hardware Safety & Honest UI

- **ArduPilot mission protocol:** For `MAV_MISSION_TYPE.MISSION`, ALWAYS prepend Home (`MAV_FRAME.GLOBAL`, `MAV_CMD.WAYPOINT`) at `seq = 0` (`FlightPlannerViewModel.BuildMissionUploadList`) and unpack `seq = 0` back to Home on download (`UnpackDownloadedMission`), upload/download via `mav_mission` (`MISSION_INT`), convert UI altitudes/speeds by `CurrentState.multiplieralt` / `CurrentState.multiplierspeed`, preserve `WpRow.Frame` in `.waypoints` files, and confirm before uploading `Absolute` (AMSL) altitudes.
- **Dynamic vehicle modes & stale-link cue:** Populate `FlightDataViewModel.Modes` dynamically from `MissionPlanner.ArduPilot.Common.getModesList(firmware)` (covering ArduPlane, QuadPlane, ArduCopter, ArduRover) and keep `HudControl.LinkLost` (`NO HEARTBEAT` after 4 s silence) wired to `MAV.lastvalidpacket` (`UTC`).
- **Explicit confirmations:** Require `Dialogs.Confirm(...)` before: disconnecting while armed, disarming while armed/airborne, changing flight mode during failsafe, commanding `TakeOffHere`, setting `ESC_CALIBRATION`, deleting vehicle files via MAVFTP, or sending destructive actions (`Terminate_Flight`, `Do_Parachute`, `Engine_Stop`, `Preflight_Reboot_Shutdown`).
- **Calibration, serial ports & firmware safety:** Validate calibration inputs (`MeasuredVoltage > 0`, `MeasuredCurrent > 0`, finite values). Discover serial ports exclusively via `Services.SerialPortDiscovery.GetPorts()` (prefers `/dev/cu.*` on macOS, avoids DCD-blocking `/dev/tty.*`). Check `fw_maxsize` (FMUv2 1 MB vs FMUv3/CubeBlack 2 MB), reject `SimOnHardWare`/`periph` manifest variants for flight controllers (`CubeOrange` board 140 / `CubeOrangePlus` board 1063), and qualify `MissionPlanner.Comms.SerialPort`.
- Never steal raw bytes from an active MAVLink `BaseStream` (e.g., Terminal must stay idle unless MAVLink polling is paused).
- **No fake controls:** Never ship checkboxes or buttons that look functional (especially security/safety controls like `PasswordProtect` or unported external feeds) unless backed by working logic. Disable or omit unported items explicitly.

## 5. Security Invariants

- **Never interpolate untrusted strings into shells or `Process.Start`:** Always use `ProcessStartInfo.ArgumentList` (`UseShellExecute = false`), or pass untrusted text via `StandardInput` / environment variables.
- **Enforce path containment:** Validate every remote/manifest/archive path (`Updater`, `MavFTP`, `SitlLauncher`) with `Path.GetFullPath(...)` prefix checks, rejecting `..`, null bytes, and rooted paths.
- **Validate URLs & XML:** Restrict `Dialogs.OpenUrl` to `http://`/`https://` (`OpenLocalFile` is separate). Restrict firmware/update downloads to `https://`. Parse XML with `DtdProcessing.Prohibit` and `XmlResolver = null`, and cap decompressed archive sizes.
- **Keep Lua sandboxed:** `LuaScriptHost` must use `CoreModules.Preset_SoftSandbox` (no `os.execute`, `io.open`, `dofile`).
- **GitHub Actions hygiene:** Never inline `${{ ... }}` expressions into `run:` shell scripts — pass through `env:`. Keep workflow permissions minimal (`contents: read` at top level).

## 6. Toolchain, Style & Verification

- **SDK:** `.NET 10` (`global.json`). Keep all `Avalonia.*` packages aligned at `11.3.24` (`Avalonia.Controls.DataGrid` stays at `11.3.13`; do **not** bump to Avalonia 12 while Mapsui 5.1 is in use).
- **Style:** Google C# Style Guide (2-space indent, 100 cols, K&R braces, System-first usings, `_camelCase` private fields, file-scoped namespaces).
- **Commits:** Conventional Commits (`fix:`, `feat:`, `perf:`, `docs:`, `test:`, `build:`, `ci:`, `refactor:`), concise one-line subject.
- **Required verification before committing or opening a PR:**
  ```bash
  dotnet format whitespace src/MissionPlannerAvalonia/MissionPlannerAvalonia.csproj --verify-no-changes --exclude external/
  dotnet format style src/MissionPlannerAvalonia/MissionPlannerAvalonia.csproj --verify-no-changes --exclude external/
  dotnet format whitespace tests/MissionPlannerAvalonia.Tests/MissionPlannerAvalonia.Tests.csproj --verify-no-changes --exclude external/
  dotnet format style tests/MissionPlannerAvalonia.Tests/MissionPlannerAvalonia.Tests.csproj --verify-no-changes --exclude external/
  dotnet test tests/MissionPlannerAvalonia.Tests/MissionPlannerAvalonia.Tests.csproj -c Release
  ```
- Any bug fix touching security, path handling, updater manifests, telemetry math, or connection lifecycle **must** include a regression unit test in `tests/MissionPlannerAvalonia.Tests/`.
