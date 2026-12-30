using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using MissionPlanner;
using MissionPlanner.ArduPilot;
using MissionPlanner.Utilities;
using MissionPlannerAvalonia.Controls;
using MissionPlannerAvalonia.Services;
using MissionPlannerAvalonia.ViewModels;
using Xunit;

namespace MissionPlannerAvalonia.Tests;

[Collection("MavLinkE2E")]
public class FlightVerificationTests {
  private static async Task PumpUiUntilAsync(Func<bool> predicate, int timeoutMs = 15000) {
    var sw = Stopwatch.StartNew();
    while (!predicate() && sw.ElapsedMilliseconds < timeoutMs) {
      Dispatcher.UIThread.RunJobs();
      await Task.Delay(25);
    }
    Dispatcher.UIThread.RunJobs();
  }

  [AvaloniaFact]
  public async Task RealFlightLog_DataFlashBin_ParsesTypes_GraphsCurves_ReadsRows_And_ShowsTrack() {
    string? dir = Environment.GetEnvironmentVariable("MP_FLIGHT_LOG_DIR");
    if (string.IsNullOrWhiteSpace(dir)) {
      return;
    }
    string binPath = Path.Combine(dir, "log171.bin");
    if (!File.Exists(binPath)) {
      return;
    }

    var sw = Stopwatch.StartNew();
    var vm = new LogBrowseViewModel();
    await vm.LoadFileAsync(binPath);
    long loadMs = sw.ElapsedMilliseconds;

    Assert.NotEmpty(vm.MessageTypes);
    Assert.True(vm.MessageTypes.Count >= 10, $"Expected >=10 message types, got {vm.MessageTypes.Count}");
    Assert.True(loadMs < 15000, $"Loading 2.8MB .bin took {loadMs}ms");

    // Read real attitude curve and row table without crashing.
    if (vm.MessageTypes.Contains("ATT")) {
      var curve = vm.ReadCurve("ATT", "Roll");
      Assert.True(curve.HasValue);
      var c = curve.GetValueOrDefault();
      Assert.True(c.xs.Count > 100, $"Expected >100 ATT.Roll points, got {c.xs.Count}");
      var (cols, rows) = vm.ReadRows("ATT");
      Assert.NotEmpty(cols);
      Assert.True(rows.Count > 100);
    }

    // Read MODE overlays.
    var modes = vm.ReadOverlay("MODE", "Mode");
    Assert.NotNull(modes);

    // Render static track on MapView without NaN/bounds crashes.
    var map = new MapView { Width = 400, Height = 300, LiveVehicle = false };
    var win = new Window { Width = 420, Height = 320, Content = map };
    win.Show();
    try {
      map.ShowStaticTrack(vm.Track);
      win.UpdateLayout();
      Dispatcher.UIThread.RunJobs();
    } finally {
      win.Close();
    }
  }

  [AvaloniaFact]
  public async Task RealFlightLog_Tlog_ReplaysThrough_CurrentState_Hud_And_Map() {
    string? dir = Environment.GetEnvironmentVariable("MP_FLIGHT_LOG_DIR");
    if (string.IsNullOrWhiteSpace(dir)) {
      return;
    }
    string tlogPath = Path.Combine(dir, "flight.tlog");
    if (!File.Exists(tlogPath)) {
      return;
    }

    var player = new TlogPlayer();
    player.Open(tlogPath);
    Assert.True(player.IsOpen);
    Assert.True(player.Duration > TimeSpan.FromSeconds(5),
        $"Expected >5s flight duration, got {player.Duration}");

    var hud = new HudControl { Width = 400, Height = 260 };
    var map = new MapView { Width = 400, Height = 260 };
    var win = new Window {
      Width = 840,
      Height = 300,
      Content = new StackPanel { Children = { hud, map } },
    };
    win.Show();

    int packetsReceived = 0;
    try {
      player.Packet += msg => {
        packetsReceived++;
        if (msg.data is MAVLink.mavlink_attitude_t att) {
          Dispatcher.UIThread.Post(() => {
            hud.Roll = att.roll * (180.0 / Math.PI);
            hud.Pitch = att.pitch * (180.0 / Math.PI);
            hud.Yaw = ((att.yaw * (180.0 / Math.PI)) + 360.0) % 360.0;
          });
        } else if (msg.data is MAVLink.mavlink_vfr_hud_t vfr) {
          Dispatcher.UIThread.Post(() => {
            hud.AirSpeed = vfr.airspeed;
            hud.GroundSpeed = vfr.groundspeed;
            hud.Alt = vfr.alt;
            hud.VerticalSpeed = vfr.climb;
          });
        }
      };

      player.Speed = 10.0;
      player.Play();

      await PumpUiUntilAsync(() => packetsReceived >= 200, timeoutMs: 8000);
      Assert.True(packetsReceived >= 200, $"Expected >=200 replayed packets, got {packetsReceived}");

      // Exercise Seek, Pause, Resume, Stop.
      player.Seek(0.5);
      await Task.Delay(150);
      Dispatcher.UIThread.RunJobs();
      player.Pause();
      Assert.False(player.IsPlaying);
      player.Play();
      Assert.True(player.IsPlaying);

      hud.InvalidateVisual();
      win.UpdateLayout();
      Dispatcher.UIThread.RunJobs();
    } finally {
      player.Close();
      win.Close();
    }
  }

  [AvaloniaFact]
  [Obsolete]
  public async Task LiveSitl_FullFlightFlow_Connect_Params_MissionRoundTrip_ModeSwitch_ParamWrite_And_Backstage() {
    string? host = Environment.GetEnvironmentVariable("MP_SITL_HOST");
    string? portStr = Environment.GetEnvironmentVariable("MP_SITL_PORT");
    string? vehicle = Environment.GetEnvironmentVariable("MP_SITL_TYPE");
    if (string.IsNullOrWhiteSpace(host) || !int.TryParse(portStr, out int port)) {
      return;
    }

    bool isPlane = string.Equals(vehicle, "plane", StringComparison.OrdinalIgnoreCase);
    using var main = new MainWindowViewModel();
    try {
      // 1. Connect to real official ArduPilot SITL over TCP.
      bool ok = await main.Connection.ConnectTcpAsync(host, port, showDialog: false);
      Assert.True(ok, $"Failed to connect to live ArduPilot SITL at {host}:{port}");
      Assert.True(main.Connection.IsConnected);

      // 2. Verify real ArduPilot parameter list (real ArduPlane/ArduCopter has 600-1400+ params).
      Assert.True(AppState.comPort.MAV.param.Count >= 300,
          $"Expected >=300 real SITL params, got {AppState.comPort.MAV.param.Count}");

      // 3. Verify firmware detection & live telemetry flow.
      await PumpUiUntilAsync(() =>
          AppState.comPort.MAV.cs.satcount >= 6
          && Math.Abs(AppState.comPort.MAV.cs.lat) > 0.1
          && !string.IsNullOrEmpty(AppState.comPort.MAV.cs.mode), timeoutMs: 15000);

      var expectedFw = isPlane ? Firmwares.ArduPlane : Firmwares.ArduCopter2;
      Assert.Equal(expectedFw, AppState.comPort.MAV.cs.firmware);
      Assert.True(AppState.comPort.MAV.cs.satcount >= 6);
      Assert.True(Math.Abs(AppState.comPort.MAV.cs.lat) > 0.1);

      // 4. Verify dynamic mode list matches the live vehicle firmware.
      main.FlightData.RefreshModesForFirmware(AppState.comPort.MAV.cs.firmware);
      if (isPlane) {
        Assert.Contains("FBWA", main.FlightData.Modes);
        Assert.Contains("CRUISE", main.FlightData.Modes);
        Assert.Contains("QSTABILIZE", main.FlightData.Modes);
      } else {
        Assert.Contains(main.FlightData.Modes, m => string.Equals(m, "Stabilize", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(main.FlightData.Modes, m => string.Equals(m, "AltHold", StringComparison.OrdinalIgnoreCase));
      }

      // 5. Real Mission Upload (with WP0 Home) -> Download -> Verify round-trip against live ArduPilot!
      double homeLat = AppState.comPort.MAV.cs.lat;
      double homeLng = AppState.comPort.MAV.cs.lng;
      var uploadRows = new List<WpRow> {
        new() {
          Seq = 1,
          Command = (ushort)MAVLink.MAV_CMD.TAKEOFF,
          Frame = (byte)MAVLink.MAV_FRAME.GLOBAL_RELATIVE_ALT,
          P1 = isPlane ? 15 : 0,
          Lat = homeLat + 0.001,
          Lng = homeLng + 0.001,
          Alt = 50,
        },
        new() {
          Seq = 2,
          Command = (ushort)MAVLink.MAV_CMD.WAYPOINT,
          Frame = (byte)MAVLink.MAV_FRAME.GLOBAL_RELATIVE_ALT,
          Lat = homeLat + 0.002,
          Lng = homeLng + 0.002,
          Alt = 80,
        },
        new() {
          Seq = 3,
          Command = (ushort)MAVLink.MAV_CMD.RETURN_TO_LAUNCH,
          Frame = (byte)MAVLink.MAV_FRAME.GLOBAL_RELATIVE_ALT,
          Lat = 0,
          Lng = 0,
          Alt = 0,
        },
      };

      var uploadList = FlightPlannerViewModel.BuildMissionUploadList(
          MAVLink.MAV_MISSION_TYPE.MISSION, uploadRows, homeLat, homeLng, 100, 1f);
      Assert.Equal(4, uploadList.Count); // Home + 3 WPs

      await AppState.RunMavCommandAsync(async () =>
          await mav_mission.upload(AppState.comPort, AppState.comPort.MAV.sysid,
              AppState.comPort.MAV.compid, MAVLink.MAV_MISSION_TYPE.MISSION, uploadList)
              .ConfigureAwait(false)).Unwrap();

      var downloaded = await AppState.RunMavCommandAsync(async () =>
          await mav_mission.download(AppState.comPort, AppState.comPort.MAV.sysid,
              AppState.comPort.MAV.compid, MAVLink.MAV_MISSION_TYPE.MISSION)
              .ConfigureAwait(false)).Unwrap();

      var (dlHome, dlRows) = FlightPlannerViewModel.UnpackDownloadedMission(
          MAVLink.MAV_MISSION_TYPE.MISSION, downloaded, 1f);
      Assert.NotNull(dlHome);
      Assert.Equal(3, dlRows.Count);
      Assert.Equal((ushort)MAVLink.MAV_CMD.TAKEOFF, dlRows[0].Command);
      Assert.Equal(50, dlRows[0].Alt, 1);
      Assert.Equal((ushort)MAVLink.MAV_CMD.WAYPOINT, dlRows[1].Command);
      Assert.Equal(homeLat + 0.002, dlRows[1].Lat, 4);
      Assert.Equal(80, dlRows[1].Alt, 1);
      Assert.Equal((ushort)MAVLink.MAV_CMD.RETURN_TO_LAUNCH, dlRows[2].Command);

      // 6. Real Mode Switch verified via live HEARTBEAT telemetry!
      string targetMode = isPlane ? "FBWA" : "AltHold";
      await AppState.RunMavCommandAsync(() => AppState.comPort.setMode(targetMode));
      await PumpUiUntilAsync(() =>
          string.Equals(AppState.comPort.MAV.cs.mode, targetMode, StringComparison.OrdinalIgnoreCase),
          timeoutMs: 8000);
      Assert.Equal(targetMode, AppState.comPort.MAV.cs.mode, ignoreCase: true);

      // 7. Real Parameter Write + Readback on live ArduPilot!
      string testParam = AppState.comPort.MAV.param.ContainsKey("WP_RADIUS")
          ? "WP_RADIUS"
          : "WPNAV_RADIUS";
      if (AppState.comPort.MAV.param.ContainsKey(testParam)) {
        double targetVal = testParam == "WP_RADIUS" ? 45.0 : 250.0;
        bool setOk = await AppState.RunMavCommandAsync(() => AppState.comPort.setParam(testParam, targetVal));
        Assert.True(setOk, $"setParam({testParam}) failed on live SITL");
        Assert.Equal(targetVal, AppState.comPort.MAV.param[testParam].Value, 1);
      }

      // 8. Exercise every visible Setup and Config page with real 1,000+ SITL parameters!
      int exercised = 0;
      foreach (var (tab, backstage) in new (string, BackstageViewModel)[] {
        ("SETUP", main.Setup),
        ("CONFIG", main.Config),
      }) {
        main.NavigateCommand.Execute(tab);
        Dispatcher.UIThread.RunJobs();
        foreach (var page in backstage.Pages) {
          if (page.IsHeader || !page.Visible) {
            continue;
          }
          backstage.SelectCommand.Execute(page);
          Dispatcher.UIThread.RunJobs();
          Assert.NotNull(page.CreatedContent);
          exercised++;
        }
      }
      main.NavigateCommand.Execute("DATA");
      Dispatcher.UIThread.RunJobs();
      Assert.True(exercised >= 25, $"Expected >=25 backstage pages exercised on live SITL, got {exercised}");

      // 9. Clean disconnect closes logs cleanly.
      bool disc = await main.Connection.DisconnectAsync(confirmArmed: false);
      Assert.True(disc);
      Assert.False(main.Connection.IsConnected);
      Assert.Null(AppState.comPort.logfile);
    } finally {
      await main.Connection.DisconnectAsync(confirmArmed: false);
    }
  }
}
