# Testing this build with SITL

SITL (Software-In-The-Loop) runs a **simulated ArduPilot autopilot** in software — no flight
controller, no aircraft, no risk. It is the correct way to check whether this GCS behaves before you
trust it near real hardware.

> **Safety first.** This is an unverified community port. SITL testing tells you whether a screen
> *works*; it does **not** make the app airworthy. For any real flight, use official Mission Planner
> or QGroundControl as the ground station. Bench-test a real Pixhawk only with **props removed** and
> **never armed**.

There are two ways to get a SITL, depending on the OS.

---

## A. Windows — built-in SITL (your friend's machine, easiest)

The app can download and launch ArduPilot SITL itself.

1. Install & launch the release: unzip `MissionPlannerAvalonia-2026.6.4-win-x64.zip`, run
   `MissionPlannerAvalonia.exe`. (If SmartScreen warns: *More info → Run anyway* — it's unsigned.)
2. Click the **SIMULATION** tab in the top toolbar.
3. Pick the vehicle: **Plane**, **Copter**, **Rover**, or **Heli**.
4. **Model**: leave blank to use the vehicle default (fine for a first test).
5. **Channel**: choose **Stable** (most reliable). "Latest (Dev)" / "Beta" also work; "Skip Download"
   only if you already have a binary.
6. (Optional) drag the **H** home marker on the map; set **Sim speed** = 1; tick **Wipe EEPROM** for a
   clean first run.
7. Click **Start**. First run downloads the SITL binary (needs internet); watch the status line.
8. On success it auto-connects over `tcp:127.0.0.1:5760` and jumps to **FlightData**. Status reads
   *"SITL running and connected."*
9. To stop: back to SIMULATION → **Stop**.

If Start fails: read the status/log line. Usual causes are no internet (download blocked), antivirus
quarantining the binary, or a busy port — Stop, retry, or pick a different channel.

---

## B. macOS / Linux — external SITL (this repo's host machine)

The built-in launcher has **no prebuilt binary on macOS**, so start SITL yourself and connect over UDP.

**Get SITL** (any one):
- Linux / WSL2 / macOS with the ArduPilot dev env:
  ```bash
  git clone --recursive https://github.com/ArduPilot/ardupilot
  cd ardupilot
  ./Tools/environment_install/install-prereqs-ubuntu.sh -y   # or install-prereqs-mac.sh
  ./Tools/autotest/sim_vehicle.py -v ArduPlane --out=udp:127.0.0.1:14550
  ```
  (`-v ArduCopter`/`ArduRover` for other vehicles.) `sim_vehicle.py` builds + runs SITL and forwards
  MAVLink to UDP `14550`.
- Or run SITL in Docker / on another box and point its `--out` at this machine's IP.

**Connect this app:**
1. Launch the app, top-right connection bar.
2. Connection type: **UDP** (listen) on port **14550** — or whatever `--out` you set.
3. Click **Connect**. Params download, then telemetry appears on FlightData.

> macOS note: the host machine here is Apple-Silicon macOS, so use **method B**. Method A is for your
> friend's Windows box.

---

## C. Validation checklist — what to actually exercise

Walk these with SITL connected. The goal is to find pages that read/write wrong, *before* anyone
relies on them. Tick what behaves; report what doesn't.

**Connect & telemetry**
- [ ] Connects; full parameter list downloads without error.
- [ ] FlightData HUD: attitude horizon, altitude, speed, heading move and look sane.
- [ ] Mode shows correctly; arm/disarm from the GCS reflects in HUD (SITL, props irrelevant).
- [ ] Map shows the vehicle at the home location; it moves when the vehicle moves.

**Mission**
- [ ] PLAN tab: draw a few waypoints, **Write** to vehicle, **Read** back — they match.
- [ ] Auto mode flies the mission in SITL.

**Config pages reworked in this release (the point of the validation)**
- [ ] **Radio Calibration**: bars move with SITL RC; reverse checkboxes write `RCn_REVERSED`.
- [ ] **Flight Modes**: reads the 6 mode slots; Save writes them back.
- [ ] **Failsafe / Battery Monitor**: values populate; calibration writes the expected params.
- [ ] **Compass**: priority grid lists compasses; reorder/Use checkboxes write `COMPASS_*`.
- [ ] **Serial Ports / ADSB**: OPTIONS bitmask flyouts toggle the right bits.
- [ ] **Full Parameter List**: edit one param, write, refresh — value persisted.
- [ ] **Antenna Tracker** page only enables on ArduTracker firmware (expected: disabled otherwise).

**Stability**
- [ ] Switch between all six top tabs repeatedly — no crash, no frozen telemetry.
- [ ] Leave it connected for ~10 min — link stays up, no runaway memory.

Anything that misbehaves is a real bug to fix before this port is trustworthy. Until the checklist
passes cleanly for the screens you depend on, **fly with official Mission Planner**, not this build.

---

## D. Automated Live SITL & Real Flight Log Suite (Docker + Colima on macOS)

`tests/MissionPlannerAvalonia.Tests/FlightVerificationTests.cs` can run end-to-end against real
flight logs and official ArduPilot Linux SITL binaries (`arduplane` / `arducopter`):

```bash
# 1. Start Colima with Rosetta (Apple Silicon) and launch official ArduPlane (or ArduCopter) SITL
colima start --cpu 2 --memory 2 --vm-type vz --vz-rosetta
docker run -d --name mp-sitl --platform linux/amd64 -p 5760:5760 \
  -v /path/to/sitl:/sitl -w /tmp ubuntu:22.04 \
  /sitl/arduplane --model plane --home 41.0082,28.9784,50,0 --serial0 tcp:0 --wipe

# 2. Run the full suite against live SITL + optional real .tlog/.bin directory
MP_SITL_HOST=127.0.0.1 MP_SITL_PORT=5760 MP_SITL_TYPE=plane \
MP_FLIGHT_LOG_DIR=/path/to/logs \
dotnet test tests/MissionPlannerAvalonia.Tests/MissionPlannerAvalonia.Tests.csproj -c Release

# 3. Clean up all leftovers
docker rm -f mp-sitl && colima stop
```

---

## E. Real Hardware Bench Checklist — Cube Orange / Cube Orange+ / Cube Black (PROPS REMOVED)

Run this checklist on the bench before taking this build to the field:

- [ ] **Port discovery (macOS/Linux/Windows):** Both Cube USB interfaces (MAVLink + SLCAN) appear cleanly without `/dev/tty.*` DCD hangs; selecting the MAVLink port connects and downloads all parameters via MAVFTP.
- [ ] **Live telemetry & HUD:** Attitude horizon, altitude, airspeed/groundspeed, heading, battery 1/2 voltage, GPS fix/sats, EKF/Vibe/PreArm badges update smoothly; `Modes` dropdown shows the exact vehicle modes (Plane/QuadPlane/Copter).
- [ ] **Stale telemetry & physical unplug:** Disconnect telemetry radio or yank USB cable — HUD shows flashing **`NO HEARTBEAT`** within ~4 s, UI stays 100% responsive (no freeze), link recovers cleanly on replug, and `.tlog` file is valid and closed.
- [ ] **Mission round-trip:** On **PLAN**, set Home + 3 waypoints (Takeoff, WP, RTL), click **Write**, clear grid, click **Read** — Home and all 3 waypoints match exact coordinates, frames (`Relative`/`Absolute`/`Terrain`), and altitudes (verify both Meters and Feet).
- [ ] **Safety confirmations:** Verify confirmation dialogs appear before: Disarming while armed, disconnecting while armed, changing mode during Failsafe, `Engine_Stop`, `Terminate_Flight`, `Do_Parachute`, `Preflight_Reboot_Shutdown`, and `Absolute` altitude upload.
- [ ] **Cube Orange peripherals:** Confirm 3 IMUs, multi-compass calibration, dual battery monitor, and carrier-board ADS-B receiver (`ADSB_VEHICLE` traffic) operate without UI errors or crashes.
- [ ] **Firmware selection (dry check):** On `Install Firmware`, confirm `CubeOrange` (`board_id=140`) / `CubeOrangePlus` (`1063`) / `CubeBlack` (`9`, FMUv3 2 MB) selects the standard platform image and never picks `SimOnHardWare` or `periph`.
