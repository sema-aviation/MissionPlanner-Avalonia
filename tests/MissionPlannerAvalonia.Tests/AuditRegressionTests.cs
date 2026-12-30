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
}
