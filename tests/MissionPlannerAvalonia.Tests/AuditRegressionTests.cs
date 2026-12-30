using System.Net;
using System.Security;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using MissionPlanner;
using MissionPlannerAvalonia.Controls;
using MissionPlannerAvalonia.Services;
using MissionPlannerAvalonia.ViewModels;
using MissionPlannerAvalonia.ViewModels.GCSViews.ConfigurationView;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;

namespace MissionPlannerAvalonia.Tests;

public class AuditRegressionTests {
  private sealed class StaticHandler : HttpMessageHandler {
    public readonly Dictionary<string, byte[]> Routes = new();

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct) {
      var url = req.RequestUri!.AbsoluteUri;
      return Task.FromResult(Routes.TryGetValue(url, out var body)
          ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }
          : new HttpResponseMessage(HttpStatusCode.NotFound));
    }
  }

  private static (Ed25519PrivateKeyParameters priv, byte[] pub) NewKey() {
    var gen = new Ed25519KeyPairGenerator();
    gen.Init(new Ed25519KeyGenerationParameters(new SecureRandom()));
    var kp = gen.GenerateKeyPair();
    return ((Ed25519PrivateKeyParameters)kp.Private, ((Ed25519PublicKeyParameters)kp.Public).GetEncoded());
  }

  private static byte[] Sign(Ed25519PrivateKeyParameters key, byte[] data) {
    var s = new Ed25519Signer();
    s.Init(true, key);
    s.BlockUpdate(data, 0, data.Length);
    return s.GenerateSignature();
  }

  [Theory]
  [InlineData("../escape.dll")]
  [InlineData("sub/../../escape.dll")]
  [InlineData("/etc/passwd")]
  [InlineData("")]
  [InlineData("a//b.dll")]
  public void Updater_rejects_path_traversal_and_rooted_paths(string badPath) {
    string root = Path.Combine(Path.GetTempPath(), "mp-root-" + Guid.NewGuid().ToString("N"));
    Assert.Throws<SecurityException>(() => UpdateEngine.ResolveSafeChildPath(root, badPath));
  }

  [Fact]
  public async Task Updater_rejects_cross_rid_manifest() {
    var (priv, pub) = NewKey();
    byte[] json = JsonSerializer.SerializeToUtf8Bytes(new {
      version = "2026.12.1",
      rid = "win-x64",
      notes = "https://example.com/notes",
      files = Array.Empty<object>(),
    });

    var handler = new StaticHandler();
    handler.Routes["https://test.local/linux-x64/manifest.json"] = json;
    handler.Routes["https://test.local/linux-x64/manifest.sig"] =
        System.Text.Encoding.ASCII.GetBytes(Convert.ToBase64String(Sign(priv, json)));

    var engine = new UpdateEngine(
        new HttpClient(handler), Path.GetTempPath(), "https://test.local", pub, "linux-x64");

    await Assert.ThrowsAsync<SecurityException>(() => engine.FetchManifestAsync());
  }

  [Fact]
  public async Task Updater_rejects_non_https_bundle_url() {
    var (_, pub) = NewKey();
    var engine = new UpdateEngine(
        new HttpClient(new StaticHandler()), Path.GetTempPath(), "https://test.local", pub, "osx-arm64");
    var bundle = new UpdateEngine.ManifestBundle("http://insecure.example/app.zip", "00", 10);

    await Assert.ThrowsAsync<SecurityException>(() =>
        engine.DownloadBundleAsync(bundle, Path.Combine(Path.GetTempPath(), "unused.zip")));
  }

  [Theory]
  [InlineData("../pwn.txt")]
  [InlineData("..\\pwn.txt")]
  [InlineData("/etc/passwd")]
  [InlineData("sub/file.bin")]
  [InlineData("..")]
  [InlineData(".")]
  public void MavFtp_rejects_path_traversal_filenames(string badName) {
    string dest = Path.Combine(Path.GetTempPath(), "mp-ftp-" + Guid.NewGuid().ToString("N"));
    Assert.Throws<InvalidDataException>(() => MavFTPUIViewModel.ResolveSafeDownloadPath(dest, badName));
  }

  [Fact]
  public void MavFtp_accepts_safe_leaf_filename() {
    string dest = Path.Combine(Path.GetTempPath(), "mp-ftp-" + Guid.NewGuid().ToString("N"));
    string resolved = MavFTPUIViewModel.ResolveSafeDownloadPath(dest, "00000001.BIN");
    Assert.Equal(Path.GetFullPath(Path.Combine(dest, "00000001.BIN")), resolved);
  }

  [Fact]
  public async Task LuaScriptHost_sandbox_blocks_os_and_io_modules() {
    var host = new LuaScriptHost();
    var lines = new List<string>();
    host.Output += line => {
      lock (lines) {
        lines.Add(line);
      }
    };

    await host.RunAsync(
        "print(tostring(os.execute == nil) .. ':' .. tostring(os.remove == nil) .. ':' "
        + ".. tostring(os.getenv == nil) .. ':' .. tostring(io == nil) .. ':' "
        + ".. tostring(dofile == nil) .. ':' .. tostring(2 + 3))");

    Assert.Contains("true:true:true:true:true:5", lines);
  }

  [Theory]
  [InlineData("https://ardupilot.org/planner", true)]
  [InlineData("http://localhost:8080", true)]
  [InlineData("file:///etc/passwd", false)]
  [InlineData("javascript:alert(1)", false)]
  [InlineData("/bin/sh", false)]
  [InlineData("", false)]
  public void Dialogs_OpenUrl_allows_only_http_and_https(string url, bool expected) {
    Assert.Equal(expected, Dialogs.IsSafeHttpUrl(url));
  }

  [Theory]
  [InlineData("..", "sitl")]
  [InlineData(".", "sitl")]
  [InlineData("../escape", "escape")]
  [InlineData("quad --flag", "quad_--flag")]
  [InlineData("plane", "plane")]
  public void SitlLauncher_SafeDir_sanitizes_traversal_and_flags(string input, string expected) {
    Assert.Equal(expected, SitlLauncher.SafeDir(input));
  }

  [Theory]
  [InlineData("https://firmware.ardupilot.org/Copter/stable/SITL_x86_64_linux_gnu/arducopter", true)]
  [InlineData("http://firmware.ardupilot.org/Copter/stable/arducopter", false)]
  [InlineData("https://evil.example/arducopter", false)]
  public void SitlLauncher_restricts_firmware_url_scheme_and_host(string url, bool expected) {
    Assert.Equal(expected, SitlLauncher.IsAllowedFirmwareUrl(url));
  }

  [Fact]
  public void ConfigSecureAp_sibling_paths_never_collide_without_pem_extension() {
    string savePath = Path.Combine(Path.GetTempPath(), "my_signing_key.key");
    var (privDat, pubDat) = ConfigSecureApViewModel.DeriveSiblingKeyPaths(savePath);

    Assert.NotEqual(savePath, privDat);
    Assert.NotEqual(savePath, pubDat);
    Assert.NotEqual(privDat, pubDat);
    Assert.EndsWith("my_signing_key_private_key.dat", privDat);
    Assert.EndsWith("my_signing_key_public_key.dat", pubDat);
  }

  [Fact]
  public void AppPaths_resolves_distinct_writable_roots_per_platform() {
    var mac = AppPaths.Resolve(AppPlatform.MacOS, "/Users/test", "", "", _ => null);
    Assert.Contains("Library/Application Support/MissionPlannerAvalonia", mac.ConfigRoot.Replace('\\', '/'));
    Assert.Contains("Library/Caches/MissionPlannerAvalonia", mac.CacheRoot.Replace('\\', '/'));

    var linux = AppPaths.Resolve(AppPlatform.Linux, "/home/test", "", "", k => k switch {
      "XDG_CONFIG_HOME" => "/home/test/.cfg",
      _ => null,
    });
    Assert.Equal("/home/test/.cfg/MissionPlannerAvalonia", linux.ConfigRoot.Replace('\\', '/'));
    Assert.Equal("/home/test/.cache/MissionPlannerAvalonia", linux.CacheRoot.Replace('\\', '/'));
  }

  [Fact]
  public async Task MavLinkTransportRelease_detaches_without_blocking() {
    var link = new MAVLinkInterface();
    var release = new MavLinkTransportRelease();
    bool ok = await release.WaitForCurrentAsync(link, TimeSpan.FromSeconds(1));
    Assert.True(ok);
    Assert.False(link.BaseStream?.IsOpen == true);
  }

  [Fact]
  public void ConnectionViewModel_DedupePorts_drops_internal_and_macos_tty_duplicates() {
    var ports = ConnectionViewModel.DedupePorts(new[] {
      "/dev/cu.usbmodem14101",
      "/dev/tty.usbmodem14101",
      "/dev/cu.Bluetooth-Incoming-Port",
      "/dev/cu.debug-console",
    }).ToList();

    Assert.Single(ports);
    Assert.Equal("/dev/cu.usbmodem14101", ports[0]);
  }

  [AvaloniaFact]
  public void Telemetry_controls_tolerate_NaN_and_Infinity_without_throwing() {
    var hud = new HudControl {
      Width = 300,
      Height = 200,
      Roll = double.NaN,
      Pitch = double.PositiveInfinity,
      Yaw = double.NegativeInfinity,
      Alt = double.NaN,
      AirSpeed = double.NaN,
      GroundSpeed = double.PositiveInfinity,
      VerticalSpeed = double.NaN,
      TurnRate = double.NaN,
      Aoa = double.NaN,
      Mode = null!,
    };
    var gauge = new Gauge {
      Width = 100,
      Height = 100,
      Value = double.NaN,
      Value2 = double.PositiveInfinity,
      CapColor = "not-a-color",
      Label = null!,
    };
    var hsi = new Hsi {
      Width = 100,
      Height = 100,
      Heading = double.NaN,
      NavHeading = double.PositiveInfinity,
      WpDist = double.NaN,
    };
    var qv = new QuickView {
      Width = 100,
      Height = 60,
      Number = double.NaN,
      Desc = null!,
    };

    var win = new Window {
      Width = 400,
      Height = 400,
      Content = new StackPanel { Children = { hud, gauge, hsi, qv } },
    };
    win.Show();
    win.UpdateLayout();
    win.Close();
  }

  [AvaloniaFact]
  public void HudControl_ResolveHudColor_parses_named_and_falls_back_to_white() {
    Assert.Equal(Avalonia.Media.Colors.Cyan, HudControl.ResolveHudColor("Cyan"));
    Assert.Equal(Avalonia.Media.Colors.Yellow, HudControl.ResolveHudColor("Yellow"));
    Assert.Equal(Avalonia.Media.Colors.White, HudControl.ResolveHudColor("not-a-color"));
    Assert.Equal(Avalonia.Media.Colors.White, HudControl.ResolveHudColor(null));
  }

  [Fact]
  public void MapView_FormatVehicleTooltip_handles_NaN_and_substitutes_tokens() {
    var cs = new MissionPlanner.CurrentState {
      alt = float.NaN,
      airspeed = float.PositiveInfinity,
      satcount = 12,
      gpshdop = 0.8f,
      battery_voltage = 16.4f,
    };
    var text = MapView.FormatVehicleTooltip(
        "{alt}{altunit} {airspeed}{speedunit} Sats:{satcount} HDOP:{gpshdop} Volts:{battery_voltage}",
        cs);
    Assert.Contains("0.0", text);
    Assert.Contains("Sats:12", text);
    Assert.Contains("HDOP:0.8", text);
    Assert.Contains("Volts:16.4", text);
    Assert.DoesNotContain("NaN", text);
    Assert.DoesNotContain("Infinity", text);
  }

  [Fact]
  public void FlightPlannerViewModel_MoveWaypointsBatch_coalesces_WaypointsChanged() {
    using var vm = new FlightPlannerViewModel();
    for (int i = 0; i < 10; i++) {
      vm.AddWaypointAt(40.0 + i * 0.001, 29.0 + i * 0.001);
    }

    int changedCount = 0;
    vm.WaypointsChanged += () => changedCount++;

    var moves = vm.Waypoints
        .Select((w, i) => (w.Seq, 41.0 + (i + 1) * 0.001, 30.0 + (i + 1) * 0.001))
        .ToList();

    vm.MoveWaypointsBatch(moves, notifyMap: false);
    Assert.Equal(0, changedCount);
    Assert.Equal(41.001, vm.Waypoints[0].Lat, 5);
    Assert.Equal(30.010, vm.Waypoints[9].Lng, 5);

    vm.MoveWaypointsBatch(moves, notifyMap: true);
    Assert.Equal(1, changedCount);

    vm.MoveWaypoint(vm.Waypoints[0].Seq, 42.5, 31.5, notifyMap: false);
    Assert.Equal(1, changedCount);
    Assert.Equal(42.5, vm.Waypoints[0].Lat, 5);
  }

  [AvaloniaFact]
  [Obsolete]
  public void MainWindowViewModel_shares_single_ParamLoading_and_honors_Basic_displayview() {
    string? prevLayout = MissionPlanner.Utilities.Settings.Instance["displayview"];
    try {
      MissionPlanner.Utilities.Settings.Instance["displayview"] = "Advanced";
      using var main = new MainWindowViewModel();
      Assert.Same(main.Setup.ParamLoading, main.Config.ParamLoading);

      var advPage = main.Config.Pages.First(p => p.IsAdvanced && !p.RequiresConnection);
      Assert.True(advPage.Visible);

      MissionPlanner.Utilities.Settings.Instance["displayview"] = "Basic";
      AppState.NotifyPlannerSettingChanged("displayview");
      Assert.False(advPage.Visible);

      MissionPlanner.Utilities.Settings.Instance["displayview"] = "Advanced";
      AppState.NotifyPlannerSettingChanged("displayview");
      Assert.True(advPage.Visible);
    } finally {
      MissionPlanner.Utilities.Settings.Instance["displayview"] = prevLayout ?? "Advanced";
      AppState.NotifyPlannerSettingChanged("displayview");
    }
  }

  [Fact]
  public void ConfigPlannerViewModel_updates_Speech_Enabled_and_canonical_GcsSysId_live() {
    bool prevSpeech = MissionPlannerAvalonia.Services.Speech.Enabled;
    int prevGcs = AppState.ReadGcsSysId();
    try {
      var vm = new MissionPlannerAvalonia.ViewModels.GCSViews.ConfigurationView.ConfigPlannerViewModel();
      vm.EnableSpeech = !prevSpeech;
      Assert.Equal(vm.EnableSpeech, MissionPlannerAvalonia.Services.Speech.Enabled);

      vm.GcsId = 250;
      Assert.Equal((byte)250, MissionPlanner.MAVLinkInterface.gcssysid);
      Assert.Equal(250, AppState.ReadGcsSysId());
    } finally {
      MissionPlannerAvalonia.Services.Speech.Enabled = prevSpeech;
      MissionPlanner.Utilities.Settings.Instance["speechenable"] = prevSpeech.ToString();
      AppState.SetGcsSysId(prevGcs);
    }
  }

  [Fact]
  public void FlightPlanner_BuildMissionUploadList_prepends_Home_at_seq0_and_converts_feet_to_meters() {
    var rows = new[] {
      new WpRow {
        Seq = 1,
        Command = (ushort)MAVLink.MAV_CMD.TAKEOFF,
        Frame = (byte)MAVLink.MAV_FRAME.GLOBAL_RELATIVE_ALT,
        Lat = 41.01,
        Lng = 28.98,
        Alt = 328.084, // 100 m in feet
      },
      new WpRow {
        Seq = 2,
        Command = (ushort)MAVLink.MAV_CMD.WAYPOINT,
        Frame = (byte)MAVLink.MAV_FRAME.GLOBAL_TERRAIN_ALT,
        Lat = 41.02,
        Lng = 28.99,
        Alt = 164.042, // 50 m in feet
      },
    };

    const float feetPerMeter = 3.2808399f;
    var uploaded = FlightPlannerViewModel.BuildMissionUploadList(
        MAVLink.MAV_MISSION_TYPE.MISSION, rows, 41.0, 28.97, 328.084, feetPerMeter);

    Assert.Equal(3, uploaded.Count);
    // seq 0 is Home in GLOBAL frame, converted to meters
    Assert.Equal((ushort)MAVLink.MAV_CMD.WAYPOINT, uploaded[0].id);
    Assert.Equal((byte)MAVLink.MAV_FRAME.GLOBAL, uploaded[0].frame);
    Assert.Equal(41.0, uploaded[0].lat, 5);
    Assert.Equal(100f, uploaded[0].alt, 1);
    // seq 1 is user's TAKEOFF
    Assert.Equal((ushort)MAVLink.MAV_CMD.TAKEOFF, uploaded[1].id);
    Assert.Equal(100f, uploaded[1].alt, 1);
    // seq 2 is user's TERRAIN waypoint
    Assert.Equal((byte)MAVLink.MAV_FRAME.GLOBAL_TERRAIN_ALT, uploaded[2].frame);
    Assert.Equal(50f, uploaded[2].alt, 1);

    // Round-trip unpack restores Home and user waypoints in feet.
    var (home, unpacked) = FlightPlannerViewModel.UnpackDownloadedMission(
        MAVLink.MAV_MISSION_TYPE.MISSION, uploaded, feetPerMeter);
    Assert.True(home.HasValue);
    var h = home.GetValueOrDefault();
    Assert.Equal(41.0, h.Lat, 5);
    Assert.Equal(328.084, h.Alt, 1);
    Assert.Equal(2, unpacked.Count);
    Assert.Equal((ushort)MAVLink.MAV_CMD.TAKEOFF, unpacked[0].Command);
    Assert.Equal(328.084, unpacked[0].Alt, 1);
    Assert.Equal((byte)MAVLink.MAV_FRAME.GLOBAL_TERRAIN_ALT, unpacked[1].Frame);
  }

  [AvaloniaFact]
  public void FlightDataViewModel_RefreshModesForFirmware_loads_ArduPlane_and_QuadPlane_modes() {
    using var fd = new FlightDataViewModel();
    fd.RefreshModesForFirmware(MissionPlanner.ArduPilot.Firmwares.ArduPlane);
    Assert.Contains("FBWA", fd.Modes);
    Assert.Contains("CRUISE", fd.Modes);
    Assert.Contains("QSTABILIZE", fd.Modes);
    Assert.Contains("QLOITER", fd.Modes);
    Assert.Contains("QRTL", fd.Modes);

    fd.RefreshModesForFirmware(MissionPlanner.ArduPilot.Firmwares.ArduCopter2);
    Assert.Contains(fd.Modes, m => string.Equals(m, "Stabilize", StringComparison.OrdinalIgnoreCase));
    Assert.Contains(fd.Modes, m => string.Equals(m, "AltHold", StringComparison.OrdinalIgnoreCase));
    Assert.Contains(fd.Modes, m => string.Equals(m, "Loiter", StringComparison.OrdinalIgnoreCase));
  }

  [Fact]
  public void InstallFirmware_SelectFirmwareFromList_picks_CubeOrange_and_rejects_SimOnHardWare_and_periph() {
    var manifest = new[] {
      new MissionPlanner.ArduPilot.APFirmware.FirmwareInfo {
        BoardId = 140,
        MavType = "Fixed Wing",
        MavFirmwareVersionType = "OFFICIAL",
        Format = "apj",
        Platform = "CubeOrange-SimOnHardWare",
        MavFirmwareVersion = new Version(4, 5, 7),
      },
      new MissionPlanner.ArduPilot.APFirmware.FirmwareInfo {
        BoardId = 140,
        MavType = "Fixed Wing",
        MavFirmwareVersionType = "OFFICIAL",
        Format = "apj",
        Platform = "CubeOrange-periph",
        MavFirmwareVersion = new Version(4, 5, 7),
      },
      new MissionPlanner.ArduPilot.APFirmware.FirmwareInfo {
        BoardId = 140,
        MavType = "Fixed Wing",
        MavFirmwareVersionType = "OFFICIAL",
        Format = "apj",
        Platform = "CubeOrange-bdshot",
        MavFirmwareVersion = new Version(4, 5, 7),
      },
      new MissionPlanner.ArduPilot.APFirmware.FirmwareInfo {
        BoardId = 140,
        MavType = "Fixed Wing",
        MavFirmwareVersionType = "OFFICIAL",
        Format = "apj",
        Platform = "CubeOrange",
        MavFirmwareVersion = new Version(4, 5, 7),
      },
    };

    var picked = MissionPlannerAvalonia.ViewModels.Setup.InstallFirmwareViewModel
        .SelectFirmwareFromList(manifest, "Fixed Wing",
            MissionPlanner.ArduPilot.APFirmware.RELEASE_TYPES.OFFICIAL, 140, 2_097_152);
    Assert.NotNull(picked);
    Assert.Equal("CubeOrange", picked!.Platform);
  }

  [Fact]
  public async Task AppState_RunMavCommandAsync_holds_MavCommandLock_across_async_body() {
    var enteredFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var secondStarted = false;

    var first = AppState.RunMavCommandAsync(async () => {
      enteredFirst.TrySetResult();
      await releaseFirst.Task;
      return 42;
    });

    await enteredFirst.Task.WaitAsync(TimeSpan.FromSeconds(5));

    var second = AppState.RunMavCommandAsync(async () => {
      secondStarted = true;
      await Task.Yield();
    });

    await Task.Delay(50);
    Assert.False(secondStarted);

    releaseFirst.TrySetResult();
    Assert.Equal(42, await first.WaitAsync(TimeSpan.FromSeconds(5)));
    await second.WaitAsync(TimeSpan.FromSeconds(5));
    Assert.True(secondStarted);
  }

  [AvaloniaFact]
  public async Task FlightPlanner_SaveFileAsync_writes_Home_at_seq0_and_LoadFileAsync_restores_Home_and_1based_Seq() {
    using var vm = new FlightPlannerViewModel();
    vm.HomeLat = 41.005;
    vm.HomeLng = 28.975;
    vm.HomeAlt = 55;
    vm.Waypoints.Add(new WpRow {
      Command = (ushort)MAVLink.MAV_CMD.TAKEOFF,
      Frame = (byte)MAVLink.MAV_FRAME.GLOBAL_RELATIVE_ALT,
      Lat = 41.006,
      Lng = 28.976,
      Alt = 30,
    });
    vm.Waypoints.Add(new WpRow {
      Command = (ushort)MAVLink.MAV_CMD.WAYPOINT,
      Frame = (byte)MAVLink.MAV_FRAME.GLOBAL_RELATIVE_ALT,
      Lat = 41.008,
      Lng = 28.979,
      Alt = 60,
    });

    var path = Path.Combine(Path.GetTempPath(), $"mp_home_seq0_{Guid.NewGuid():N}.waypoints");
    try {
      await vm.SaveFileAsync(path);
      var lines = File.ReadAllLines(path);
      Assert.Equal(4, lines.Length); // header + seq0 Home + 2 WPs
      Assert.StartsWith("0\t1\t0\t16\t", lines[1]); // seq=0, current=1, GLOBAL(0), WAYPOINT(16)
      Assert.StartsWith("1\t", lines[2]);
      Assert.StartsWith("2\t", lines[3]);

      using var loaded = new FlightPlannerViewModel();
      await loaded.LoadFileAsync(path);
      Assert.Equal(41.005, loaded.HomeLat, 4);
      Assert.Equal(28.975, loaded.HomeLng, 4);
      Assert.Equal(55, loaded.HomeAlt, 1);
      Assert.Equal(2, loaded.Waypoints.Count);
      Assert.Equal(1, loaded.Waypoints[0].Seq);
      Assert.Equal(2, loaded.Waypoints[1].Seq);
      Assert.Equal((ushort)MAVLink.MAV_CMD.TAKEOFF, loaded.Waypoints[0].Command);
      Assert.Equal((ushort)MAVLink.MAV_CMD.WAYPOINT, loaded.Waypoints[1].Command);
    } finally {
      if (File.Exists(path)) {
        File.Delete(path);
      }
    }
  }

  [Fact]
  public void FlightPlanner_ReCalcFence_populates_vertex_counts_in_P1() {
    var rows = new List<WpRow> {
      new() { Command = (ushort)MAVLink.MAV_CMD.FENCE_POLYGON_VERTEX_INCLUSION, Lat = 41.0, Lng = 29.0 },
      new() { Command = (ushort)MAVLink.MAV_CMD.FENCE_POLYGON_VERTEX_INCLUSION, Lat = 41.0, Lng = 29.1 },
      new() { Command = (ushort)MAVLink.MAV_CMD.FENCE_POLYGON_VERTEX_INCLUSION, Lat = 41.1, Lng = 29.1 },
      new() { Command = (ushort)MAVLink.MAV_CMD.FENCE_POLYGON_VERTEX_INCLUSION, Lat = 41.1, Lng = 29.0 },
      new() { Command = (ushort)MAVLink.MAV_CMD.FENCE_POLYGON_VERTEX_EXCLUSION, Lat = 41.02, Lng = 29.02 },
      new() { Command = (ushort)MAVLink.MAV_CMD.FENCE_POLYGON_VERTEX_EXCLUSION, Lat = 41.02, Lng = 29.04 },
      new() { Command = (ushort)MAVLink.MAV_CMD.FENCE_POLYGON_VERTEX_EXCLUSION, Lat = 41.04, Lng = 29.04 },
    };

    FlightPlannerViewModel.ReCalcFence(rows);

    for (int i = 0; i < 4; i++) {
      Assert.Equal(4, rows[i].P1);
    }
    for (int i = 4; i < 7; i++) {
      Assert.Equal(3, rows[i].P1);
    }
  }

  [Fact]
  public void RawParams_IsProtectedParam_flags_all_calibration_and_system_params() {
    foreach (var name in new[] {
      "FORMAT_VERSION", "SYSID_SW_MREV", "GND_ABS_PRESS", "GND_TEMP",
      "ARSPD_OFFSET", "WP_TOTAL", "CMD_TOTAL", "FENCE_TOTAL", "LOG_LASTFILE",
    }) {
      Assert.True(RawParamsViewModel.IsProtectedParam(name));
      Assert.True(RawParamsViewModel.IsProtectedParam(name.ToLowerInvariant()));
    }
    Assert.False(RawParamsViewModel.IsProtectedParam("WPNAV_SPEED"));
    Assert.False(RawParamsViewModel.IsProtectedParam("BATT_CAPACITY"));
  }

  [AvaloniaFact]
  public void HudControl_renders_alerts_and_HudMessage_without_throwing() {
    var hud = new HudControl {
      Width = 420,
      Height = 280,
      LinkLost = true,
      Failsafe = true,
      BatteryRemaining = 12,
      HudMessage = "PreArm: Compass not calibrated",
      EkfStatus = 0.85,
      VibeMax = 65.0,
      VibeClipTotal = 42,
    };
    var win = new Avalonia.Controls.Window { Width = 420, Height = 280, Content = hud };
    win.Show();
    try {
      hud.Measure(new Avalonia.Size(420, 280));
      hud.Arrange(new Avalonia.Rect(0, 0, 420, 280));
      hud.InvalidateVisual();
    } finally {
      win.Close();
    }
  }

  [Fact]
  public void ConfigHWIDViewModel_Load_skips_NaN_and_negative_values() {
    var param = AppState.comPort.MAV.param;
    var hadBad = param.ContainsKey("TEST_BAD_DEVID");
    var hadNeg = param.ContainsKey("TEST_NEG_DEVID");
    try {
      param["TEST_BAD_DEVID"] = new MAVLink.MAVLinkParam("TEST_BAD_DEVID", float.NaN, MAVLink.MAV_PARAM_TYPE.REAL32);
      param["TEST_NEG_DEVID"] = new MAVLink.MAVLinkParam("TEST_NEG_DEVID", -5f, MAVLink.MAV_PARAM_TYPE.REAL32);
      var vm = new MissionPlannerAvalonia.ViewModels.GCSViews.ConfigurationView.ConfigHWIDViewModel();
      Assert.DoesNotContain(vm.Devices, d => d.ParamName == "TEST_BAD_DEVID");
      Assert.DoesNotContain(vm.Devices, d => d.ParamName == "TEST_NEG_DEVID");
    } finally {
      if (!hadBad) {
        param.RemoveAll(p => p.Name == "TEST_BAD_DEVID");
      }
      if (!hadNeg) {
        param.RemoveAll(p => p.Name == "TEST_NEG_DEVID");
      }
    }
  }

  [Fact]
  public void ConfigAC_FenceViewModel_switches_between_RTL_ALT_cm_and_RTL_ALT_M() {
    var param = AppState.comPort.MAV.param;
    var hadRtlM = param.ContainsKey("RTL_ALT_M");
    try {
      param.RemoveAll(p => p.Name == "RTL_ALT_M");
      var vmCm = new MissionPlannerAvalonia.ViewModels.GCSViews.ConfigurationView.ConfigAC_FenceViewModel();
      Assert.Equal("RTL_ALT", vmCm.RtlAlt.Name);
      Assert.Contains("[cm]", vmCm.RtlAltLabel);

      param["RTL_ALT_M"] = new MAVLink.MAVLinkParam("RTL_ALT_M", 25f, MAVLink.MAV_PARAM_TYPE.REAL32);
      var vmM = new MissionPlannerAvalonia.ViewModels.GCSViews.ConfigurationView.ConfigAC_FenceViewModel();
      Assert.Equal("RTL_ALT_M", vmM.RtlAlt.Name);
      Assert.Contains("[m]", vmM.RtlAltLabel);
    } finally {
      if (!hadRtlM) {
        param.RemoveAll(p => p.Name == "RTL_ALT_M");
      }
    }
  }

  [Fact]
  public async Task MavLinkTransportRelease_ReleaseStream_closes_stream_off_thread() {
    Assert.True(await MavLinkTransportRelease.ReleaseStream(null));

    var stub = new StubSerialStream();
    bool ok = await MavLinkTransportRelease.ReleaseStream(stub).WaitAsync(TimeSpan.FromSeconds(5));
    Assert.True(ok);
    Assert.True(stub.Closed);
    Assert.True(stub.Disposed);
  }

  private sealed class StubSerialStream : MissionPlanner.Comms.ICommsSerial {
    public bool Closed { get; private set; }
    public bool Disposed { get; private set; }
    public Stream BaseStream => Stream.Null;
    public int BaudRate { get; set; }
    public int BytesToRead => 0;
    public int BytesToWrite => 0;
    public int DataBits { get; set; }
    public bool DtrEnable { get; set; }
    public bool IsOpen => !Closed;
    public string PortName { get; set; } = "STUB";
    public int ReadBufferSize { get; set; }
    public int ReadTimeout { get; set; }
    public bool RtsEnable { get; set; }
    public int WriteBufferSize { get; set; }
    public int WriteTimeout { get; set; }
    public void Close() => Closed = true;
    public void DiscardInBuffer() { }
    public void Dispose() => Disposed = true;
    public void Open() => Closed = false;
    public int Read(byte[] buffer, int offset, int count) => 0;
    public int ReadByte() => -1;
    public int ReadChar() => -1;
    public string ReadExisting() => "";
    public string ReadLine() => "";
    public void Write(string text) { }
    public void Write(byte[] buffer, int offset, int count) { }
    public void WriteLine(string text) { }
    public void toggleDTR() { }
  }
}
