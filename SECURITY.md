# Security Policy

## Scope & Threat Model

MissionPlanner-Avalonia processes inputs from potentially untrusted sources:
- MAVLink telemetry, `STATUSTEXT`, and MAVFTP directory/file responses over radio or network links,
- User-imported `.lua` scripts, `.kml`/`.kmz` no-fly overlays, `.param` files, `.tlog` and `.bin` flight logs,
- Remote auto-update manifests (`manifest.json` + Ed25519 `manifest.sig`) and ArduPilot firmware/SITL downloads.

Key mitigations enforced in code and verified by `AuditRegressionTests`:
- Auto-update manifests are verified with Ed25519, bound to the target `rid`, restricted to relative child paths inside the install/staging directory, and macOS `.app` bundles are verified with `codesign --verify --deep --strict` before stripping quarantine.
- MAVFTP downloads enforce strict filename and destination-folder containment and a 64 MB size cap.
- `LuaScriptHost` runs inside `CoreModules.Preset_SoftSandbox` (no `os.execute`, `os.remove`, `io.open`, `dofile`).
- External process launches (`Speech`, `Dialogs`, `Updater`, `SitlLauncher`) avoid shell string interpolation and use `ArgumentList`, `StandardInput`, or environment variables.
- XML/KMZ parsers prohibit DTD processing (`DtdProcessing.Prohibit`, `XmlResolver = null`) and enforce size limits.

## Reporting a Vulnerability

Please report security issues privately via GitHub Security Advisories on `sema-aviation/MissionPlanner-Avalonia` instead of opening a public issue.
