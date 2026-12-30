# MissionPlanner Avalonia

A native, cross-platform (macOS / Linux / Windows) port of the **ArduPilot Mission Planner** UI,
built with **Avalonia (.NET 10)**. The original is Windows-only WinForms; this rebuilds the interface
while **reusing Mission Planner's flight / protocol / log / param / mission logic unchanged**.

> Independent community port — **not** affiliated with or endorsed by ArduPilot. Based on
> [Mission Planner](https://github.com/ArduPilot/MissionPlanner) (© Michael Oborne), GPLv3. See [`NOTICE.md`](NOTICE.md).

## Build & run

Requires the **.NET 10 SDK**. Mission Planner's libraries come in as a git submodule.

```bash
git clone --recurse-submodules https://github.com/sema-aviation/MissionPlanner-Avalonia.git
cd MissionPlanner-Avalonia
dotnet run --project src/MissionPlannerAvalonia
```

Already cloned without submodules: `git submodule update --init --recursive`.

## Development & verification

```bash
dotnet format whitespace src/MissionPlannerAvalonia/MissionPlannerAvalonia.csproj --verify-no-changes --exclude external/
dotnet format style src/MissionPlannerAvalonia/MissionPlannerAvalonia.csproj --verify-no-changes --exclude external/
dotnet format whitespace tests/MissionPlannerAvalonia.Tests/MissionPlannerAvalonia.Tests.csproj --verify-no-changes --exclude external/
dotnet format style tests/MissionPlannerAvalonia.Tests/MissionPlannerAvalonia.Tests.csproj --verify-no-changes --exclude external/
dotnet test tests/MissionPlannerAvalonia.Tests/MissionPlannerAvalonia.Tests.csproj -c Release
```

## Documentation

- [`AGENTS.md`](AGENTS.md) — Engineering invariants, backend boundary rules, safety/security standards, and SDLC checklist (also referenced by [`CLAUDE.md`](CLAUDE.md)).
- [`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md) — Architecture overview, build-time upstream compatibility patches, and lifecycle patterns.
- [`docs/AUDIT-2026-12.md`](docs/AUDIT-2026-12.md) — 4-axis engineering audit findings, applied fixes, and follow-up roadmap.
- [`SITL-TESTING.md`](SITL-TESTING.md) — Software-In-The-Loop validation checklist before testing with real hardware.
- [`SECURITY.md`](SECURITY.md) — Threat model, security mitigations, and vulnerability disclosure.

## License

**GPLv3** (see [`LICENSE`](LICENSE)). This is a derivative work of Mission Planner and inherits its license.
