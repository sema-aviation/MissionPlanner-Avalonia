using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using MissionPlanner;
using MissionPlanner.ArduPilot;
using MissionPlanner.Comms;
using MissionPlanner.Utilities;
using MissionPlannerAvalonia.Controls;
using MissionPlannerAvalonia.ViewModels;
using MissionPlannerAvalonia.ViewModels.GCSViews.ConfigurationView;
using Xunit;

namespace MissionPlannerAvalonia.Tests;

[CollectionDefinition("MavLinkE2E", DisableParallelization = true)]
public sealed class MavLinkE2ECollection { }

[Collection("MavLinkE2E")]
public class MockMavLinkEndToEndTests {
  private static async Task PumpUiUntilAsync(Func<bool> predicate, int timeoutMs = 6000) {
    var sw = Stopwatch.StartNew();
    while (!predicate() && sw.ElapsedMilliseconds < timeoutMs) {
      Dispatcher.UIThread.RunJobs();
      await Task.Delay(20);
    }
    Dispatcher.UIThread.RunJobs();
  }

  [AvaloniaFact]
  public async Task EndToEnd_Connect_DownloadParams_StreamTelemetry_WriteParam_And_Disconnect() {
    using var mock = new MockCubeBlackSerial();
    using var conn = new ConnectionViewModel();
    try {
      bool ok = await conn.ConnectStreamAsync(mock, "MockCubeBlack", showDialog: false);
      Assert.True(ok, "ConnectionViewModel should connect cleanly to MockCubeBlackSerial");
      Assert.True(conn.IsConnected);
      Assert.True(AppState.comPort.MAV.param.Count >= mock.ParameterCount,
          $"Expected >= {mock.ParameterCount} params, got {AppState.comPort.MAV.param.Count}");
      Assert.Equal(Firmwares.ArduCopter2, AppState.comPort.MAV.cs.firmware);

      // Wait for live telemetry packets to flow through SerialReaderLoop -> UpdateCurrentSettings.
      await PumpUiUntilAsync(() =>
          AppState.comPort.MAV.cs.satcount >= 14
          && AppState.comPort.MAV.cs.battery_voltage > 15f
          && AppState.comPort.MAV.cs.lat > 40.0);

      Assert.True(AppState.comPort.MAV.cs.satcount >= 14);
      Assert.True(AppState.comPort.MAV.cs.battery_voltage > 15f);
      Assert.InRange(AppState.comPort.MAV.cs.lat, 40.9, 41.1);
      Assert.InRange(AppState.comPort.MAV.cs.lng, 28.8, 29.1);

      // Round-trip a real parameter write through AppState.RunMavCommandAsync.
      await AppState.RunMavCommandAsync(() => AppState.comPort.setParam("FENCE_ALT_MAX", 125f));
      Assert.Equal(125f, mock.GetParam("FENCE_ALT_MAX"), 2);

      // Clean disconnect should close logs and reset state.
      bool disconnected = await conn.DisconnectAsync(confirmArmed: false);
      Assert.True(disconnected);
      Assert.False(conn.IsConnected);
      Assert.Null(AppState.comPort.logfile);
      Assert.Null(AppState.comPort.rawlogfile);
    } finally {
      await conn.DisconnectAsync(confirmArmed: false);
    }
  }

  [AvaloniaFact]
  public async Task EndToEnd_CubeBlack_StatusTextBurst_And_NaNTelemetry_NeverCrashes_UI() {
    using var mock = new MockCubeBlackSerial { InjectNaNTelemetry = true };
    using var conn = new ConnectionViewModel();
    using var fd = new FlightDataViewModel { IsActive = true };
    using var compassMot = new ConfigCompassMotViewModel();

    var hud = new HudControl { Width = 320, Height = 220 };
    var map = new MapView { Width = 320, Height = 220 };
    var win = new Window {
      Width = 700,
      Height = 300,
      Content = new StackPanel { Children = { hud, map } },
    };
    win.Show();
    try {
      bool ok = await conn.ConnectStreamAsync(mock, "MockCubeBlackNaN", showDialog: false);
      Assert.True(ok);

      // Hammer cs.messages with 120 STATUSTEXT packets while pumping UI + HUD + Map.
      mock.BurstStatusText(120);

      for (int i = 0; i < 15; i++) {
        hud.Roll = AppState.comPort.MAV.cs.roll;
        hud.Pitch = AppState.comPort.MAV.cs.pitch;
        hud.Yaw = AppState.comPort.MAV.cs.yaw;
        hud.AirSpeed = AppState.comPort.MAV.cs.airspeed;
        hud.VerticalSpeed = AppState.comPort.MAV.cs.verticalspeed;
        hud.Aoa = AppState.comPort.MAV.cs.AOA;
        hud.InvalidateVisual();
        win.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        await Task.Delay(25);
      }

      await PumpUiUntilAsync(() => !string.IsNullOrEmpty(fd.StatusText), timeoutMs: 3000);
      Assert.Contains("CubeBlack", fd.StatusText);
    } finally {
      win.Close();
      await conn.DisconnectAsync(confirmArmed: false);
    }
  }

  [AvaloniaFact]
  public async Task EndToEnd_AbruptPhysicalUsbUnplug_RecoversCleanly_And_AllowsReconnect() {
    using var mock1 = new MockCubeBlackSerial { CloseDelayMs = 400 };
    using var conn = new ConnectionViewModel();
    try {
      Assert.True(await conn.ConnectStreamAsync(mock1, "MockUSB1", showDialog: false));
      Assert.True(conn.IsConnected);

      // Physically yank USB cable mid-stream; Close() hangs 400ms on driver.
      var sw = Stopwatch.StartNew();
      mock1.SimulatePhysicalUnplug();

      await PumpUiUntilAsync(() => !conn.IsConnected, timeoutMs: 4000);
      Assert.False(conn.IsConnected);
      Assert.Equal("Connection lost.", conn.Status);
      Assert.True(sw.ElapsedMilliseconds < 4000, "Unplug recovery took too long");

      // Reconnect immediately to a second mock autopilot without any deadlock or stale reader race.
      using var mock2 = new MockCubeBlackSerial();
      Assert.True(await conn.ConnectStreamAsync(mock2, "MockUSB2", showDialog: false));
      Assert.True(conn.IsConnected);
      Assert.True(AppState.comPort.MAV.param.Count >= mock2.ParameterCount);
    } finally {
      await conn.DisconnectAsync(confirmArmed: false);
    }
  }

  [AvaloniaFact]
  public async Task EndToEnd_RapidConnectDisconnectStress_FiveCycles_ZeroDeadlocks() {
    using var conn = new ConnectionViewModel();
    try {
      for (int cycle = 0; cycle < 5; cycle++) {
        using var mock = new MockCubeBlackSerial();
        bool ok = await conn.ConnectStreamAsync(mock, $"StressCycle-{cycle}", showDialog: false);
        Assert.True(ok, $"Cycle {cycle} failed to connect");
        Assert.True(conn.IsConnected);
        Assert.True(AppState.comPort.MAV.param.Count >= mock.ParameterCount,
            $"Cycle {cycle} missed parameters");

        bool disc = await conn.DisconnectAsync(confirmArmed: false);
        Assert.True(disc, $"Cycle {cycle} failed to disconnect");
        Assert.False(conn.IsConnected);
      }
    } finally {
      await conn.DisconnectAsync(confirmArmed: false);
    }
  }

  [AvaloniaFact]
  [Obsolete]
  public async Task EndToEnd_AllSetupAndConfigBackstagePages_InstantiateActivateDeactivate_ZeroCrashes() {
    using var mock = new MockCubeBlackSerial();
    using var main = new MainWindowViewModel();
    try {
      Assert.True(await main.Connection.ConnectStreamAsync(mock, "MockParity", showDialog: false));
      await PumpUiUntilAsync(() => AppState.comPort.MAV.param.Count >= mock.ParameterCount);

      // Navigate across all top-level tabs.
      foreach (var tab in new[] { "DATA", "PLAN", "SETUP", "CONFIG", "SIMULATION", "HELP" }) {
        main.NavigateCommand.Execute(tab);
        Dispatcher.UIThread.RunJobs();
      }

      // Instantiate, activate, and deactivate every visible Setup and Config backstage page.
      var testedPages = new List<string>();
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
          testedPages.Add($"{tab}/{page.Header}");
        }
      }

      // Switch back to DATA so all Setup/Config timers are deactivated.
      main.NavigateCommand.Execute("DATA");
      Dispatcher.UIThread.RunJobs();
      Assert.True(testedPages.Count >= 25,
          $"Expected at least 25 backstage pages exercised, got {testedPages.Count}");
    } finally {
      await main.Connection.DisconnectAsync(confirmArmed: false);
    }
  }

  [AvaloniaFact]
  public void Performance_HudControl_120Frames_RendersFast_WithTextCache() {
    var hud = new HudControl {
      Width = 640,
      Height = 400,
      Mode = "STABILIZE",
      Armed = true,
      SatCount = 14,
      GpsFixType = 3,
      BatteryVoltage = 16.2,
      BatteryRemaining = 82,
      LinkQuality = 98,
    };
    var win = new Window { Width = 660, Height = 420, Content = hud };
    win.Show();
    try {
      var sw = Stopwatch.StartNew();
      for (int i = 0; i < 120; i++) {
        hud.Roll = Math.Sin(i * 0.1) * 25;
        hud.Pitch = Math.Cos(i * 0.1) * 15;
        hud.Yaw = (i * 3) % 360;
        hud.Alt = 25.0 + i * 0.2;
        hud.AirSpeed = 12.0 + Math.Sin(i * 0.05) * 3;
        hud.GroundSpeed = 11.5;
        hud.VerticalSpeed = 0.5;
        hud.InvalidateVisual();
        win.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
      }
      sw.Stop();
      Assert.True(sw.ElapsedMilliseconds < 4000,
          $"120 HUD headless frames took {sw.ElapsedMilliseconds}ms (expected < 4000ms)");
    } finally {
      win.Close();
    }
  }
}

/// <summary>
/// Full in-memory bidirectional MAVLink v2 Cube Black / ArduCopter simulator implementing ICommsSerial.
/// Exercises real MAVLinkInterface framing, parameter download/set, command ACKs, telemetry bursts,
/// NaN edge cases, and abrupt physical USB unplug recovery.
/// </summary>
internal sealed class MockCubeBlackSerial : ICommsSerial {
  private readonly MAVLink.MavlinkParse _txParse = new();
  private readonly MAVLink.MavlinkParse _rxParse = new();
  private readonly object _rxLock = new();
  private readonly Queue<byte> _rxQueue = new();
  private readonly ManualResetEventSlim _rxReady = new(false);
  private readonly MemoryStream _txAccum = new();
  private readonly object _txLock = new();
  private readonly ConcurrentDictionary<string, float> _params = new(StringComparer.Ordinal);
  private readonly List<string> _paramOrder;
  private readonly CancellationTokenSource _cts = new();
  private readonly MockBackingStream _backingStream;

  private volatile bool _isOpen;
  private volatile bool _unplugged;
  private volatile bool _armed;
  private int _disposed;
  private int _seq;
  private Task? _simTask;

  public bool InjectNaNTelemetry { get; set; }
  public int CloseDelayMs { get; set; }
  public int ParameterCount => _paramOrder.Count;

  public MockCubeBlackSerial() {
    var seed = new (string Name, float Value)[] {
      ("SYSID_THISMAV", 1f),
      ("FRAME_CLASS", 1f),
      ("FRAME_TYPE", 1f),
      ("RCMAP_ROLL", 1f),
      ("RCMAP_PITCH", 2f),
      ("RCMAP_THROTTLE", 3f),
      ("RCMAP_YAW", 4f),
      ("FLTMODE1", 0f),
      ("FLTMODE2", 2f),
      ("FLTMODE3", 5f),
      ("FLTMODE4", 3f),
      ("FLTMODE5", 6f),
      ("FLTMODE6", 9f),
      ("BATT_MONITOR", 4f),
      ("BATT_VOLT_MULT", 10.1f),
      ("BATT_CAPACITY", 5200f),
      ("FENCE_ENABLE", 1f),
      ("FENCE_TYPE", 7f),
      ("FENCE_ALT_MAX", 100f),
      ("RTL_ALT", 1500f),
      ("MOT_SPIN_MIN", 0.15f),
      ("BRD_CAN_ENABLE", 2f),
      ("ARSPD_TYPE", 0f),
      ("RNGFND1_TYPE", 0f),
    };
    _paramOrder = seed.Select(x => x.Name).ToList();
    foreach (var (name, value) in seed) {
      _params[name] = value;
    }
    _backingStream = new MockBackingStream(this);
  }

  public float GetParam(string name) => _params.TryGetValue(name, out var v) ? v : float.NaN;

  public Stream BaseStream => _backingStream;
  public int BaudRate { get; set; } = 115200;
  public int DataBits { get; set; } = 8;
  public bool DtrEnable { get; set; }
  public bool RtsEnable { get; set; }
  public string PortName { get; set; } = "MOCK_CUBE_BLACK";
  public int ReadBufferSize { get; set; } = 65536;
  public int ReadTimeout { get; set; } = 500;
  public int WriteBufferSize { get; set; } = 65536;
  public int WriteTimeout { get; set; } = 500;
  public int BytesToWrite => 0;

  public bool IsOpen => _isOpen && !_unplugged;

  public int BytesToRead {
    get {
      if (_unplugged) {
        throw new IOException("USB device disconnected.");
      }
      lock (_rxLock) {
        return _rxQueue.Count;
      }
    }
  }

  public void Open() {
    if (_unplugged) {
      throw new IOException("USB device disconnected.");
    }
    _isOpen = true;
    // Immediately emit heartbeat + banner so MAVLinkInterface.Open() locks on fast.
    EmitHeartbeat();
    EmitStatusText("ChibiOS: CubeBlack 0034001F", (byte)MAVLink.MAV_SEVERITY.INFO);
    EmitAutopilotVersion();
    _simTask ??= Task.Run(SimLoopAsync);
  }

  public void Close() {
    if (CloseDelayMs > 0) {
      Thread.Sleep(CloseDelayMs);
    }
    _isOpen = false;
    try {
      _cts.Cancel();
    } catch (ObjectDisposedException) {
    }
    try {
      _rxReady.Set();
    } catch (ObjectDisposedException) {
    }
  }

  public void SimulatePhysicalUnplug() {
    _unplugged = true;
    _isOpen = false;
    try {
      _cts.Cancel();
    } catch (ObjectDisposedException) {
    }
    try {
      _rxReady.Set();
    } catch (ObjectDisposedException) {
    }
  }

  public void BurstStatusText(int count) {
    for (int i = 0; i < count; i++) {
      EmitStatusText($"CubeBlack burst message #{i}", (byte)MAVLink.MAV_SEVERITY.WARNING);
    }
  }

  public void DiscardInBuffer() {
    lock (_rxLock) {
      _rxQueue.Clear();
      _rxReady.Reset();
    }
  }

  public int Read(byte[] buffer, int offset, int count) {
    if (_unplugged) {
      throw new IOException("USB device disconnected.");
    }
    if (!_isOpen) {
      return 0;
    }
    if (!_rxReady.Wait(Math.Clamp(ReadTimeout, 10, 500))) {
      return 0;
    }
    if (_unplugged) {
      throw new IOException("USB device disconnected.");
    }
    lock (_rxLock) {
      int n = Math.Min(count, _rxQueue.Count);
      for (int i = 0; i < n; i++) {
        buffer[offset + i] = _rxQueue.Dequeue();
      }
      if (_rxQueue.Count == 0) {
        _rxReady.Reset();
      }
      return n;
    }
  }

  public int ReadByte() {
    var b = new byte[1];
    int n = Read(b, 0, 1);
    return n == 1 ? b[0] : -1;
  }

  public int ReadChar() => ReadByte();
  public string ReadExisting() => "";
  public string ReadLine() => "";
  public void Write(string text) { }
  public void Write(char[] buffer, int offset, int count) { }
  public void WriteLine(string text) { }
  public void toggleDTR() { }

  public void Write(byte[] buffer, int offset, int count) {
    if (_unplugged || !_isOpen) {
      throw new IOException("Port is not open.");
    }
    lock (_txLock) {
      _txAccum.Seek(0, SeekOrigin.End);
      _txAccum.Write(buffer, offset, count);
      _txAccum.Position = 0;

      while (_txAccum.Position < _txAccum.Length) {
        long start = _txAccum.Position;
        int first = _txAccum.ReadByte();
        if (first != 0xFE && first != 0xFD) {
          continue;
        }
        _txAccum.Position = start;

        // Check if a complete frame is buffered before handing to ReadPacket.
        int headerLen = first == 0xFD ? 10 : 6;
        if (_txAccum.Length - start < headerLen + 2) {
          break;
        }
        _txAccum.Position = start + 1;
        int payloadLen = _txAccum.ReadByte();
        int incompat = first == 0xFD ? _txAccum.ReadByte() : 0;
        int sigLen = (first == 0xFD && (incompat & 0x01) != 0) ? 13 : 0;
        int totalLen = headerLen + payloadLen + 2 + sigLen;
        if (_txAccum.Length - start < totalLen) {
          _txAccum.Position = start;
          break;
        }

        _txAccum.Position = start;
        MAVLink.MAVLinkMessage? pkt = null;
        try {
          pkt = _rxParse.ReadPacket(_txAccum);
        } catch {
        }
        if (pkt != null) {
          HandleIncomingPacket(pkt);
        }
        if (_txAccum.Position <= start) {
          _txAccum.Position = start + totalLen;
        }
      }

      long rem = _txAccum.Length - _txAccum.Position;
      if (rem <= 0) {
        _txAccum.SetLength(0);
        _txAccum.Position = 0;
      } else if (_txAccum.Position > 0) {
        var tail = new byte[rem];
        _txAccum.Read(tail, 0, (int)rem);
        _txAccum.SetLength(0);
        _txAccum.Write(tail, 0, tail.Length);
        _txAccum.Position = 0;
      }
    }
  }

  private void HandleIncomingPacket(MAVLink.MAVLinkMessage msg) {
    switch ((MAVLink.MAVLINK_MSG_ID)msg.msgid) {
      case MAVLink.MAVLINK_MSG_ID.PARAM_REQUEST_LIST:
        EmitAllParams();
        break;

      case MAVLink.MAVLINK_MSG_ID.PARAM_REQUEST_READ:
        if (msg.data is MAVLink.mavlink_param_request_read_t req) {
          int idx = req.param_index;
          if (idx >= 0 && idx < _paramOrder.Count) {
            EmitParam(idx);
          } else {
            string name = DecodeParamId(req.param_id);
            int found = _paramOrder.IndexOf(name);
            if (found >= 0) {
              EmitParam(found);
            }
          }
        }
        break;

      case MAVLink.MAVLINK_MSG_ID.PARAM_SET:
        if (msg.data is MAVLink.mavlink_param_set_t ps) {
          string name = DecodeParamId(ps.param_id);
          _params[name] = ps.param_value;
          int idx = _paramOrder.IndexOf(name);
          if (idx < 0) {
            _paramOrder.Add(name);
            idx = _paramOrder.Count - 1;
          }
          EmitParam(idx);
        }
        break;

      case MAVLink.MAVLINK_MSG_ID.COMMAND_LONG:
        if (msg.data is MAVLink.mavlink_command_long_t cmd) {
          var mavCmd = (MAVLink.MAV_CMD)cmd.command;
          if (mavCmd == MAVLink.MAV_CMD.REQUEST_AUTOPILOT_CAPABILITIES
              || (mavCmd == MAVLink.MAV_CMD.REQUEST_MESSAGE
                  && (int)cmd.param1 == (int)MAVLink.MAVLINK_MSG_ID.AUTOPILOT_VERSION)) {
            EmitAutopilotVersion();
          } else if (mavCmd == MAVLink.MAV_CMD.DO_SEND_BANNER) {
            EmitStatusText("ArduCopter V4.5.7 (CubeBlack)", (byte)MAVLink.MAV_SEVERITY.INFO);
          } else if (mavCmd == MAVLink.MAV_CMD.COMPONENT_ARM_DISARM) {
            _armed = cmd.param1 >= 0.5f;
          }
          EnqueuePacket(MAVLink.MAVLINK_MSG_ID.COMMAND_ACK, new MAVLink.mavlink_command_ack_t {
            command = cmd.command,
            result = (byte)MAVLink.MAV_RESULT.ACCEPTED,
          });
        }
        break;

      case MAVLink.MAVLINK_MSG_ID.MISSION_REQUEST_LIST:
        EnqueuePacket(MAVLink.MAVLINK_MSG_ID.MISSION_COUNT, new MAVLink.mavlink_mission_count_t {
          target_system = msg.sysid,
          target_component = msg.compid,
          count = 0,
        });
        break;
    }
  }

  private async Task SimLoopAsync() {
    int tick = 0;
    while (!_cts.IsCancellationRequested && _isOpen && !_unplugged) {
      try {
        if (tick % 4 == 0) {
          EmitHeartbeat();
        }
        EmitTelemetry(tick++);
        await Task.Delay(50, _cts.Token).ConfigureAwait(false);
      } catch (OperationCanceledException) {
        break;
      } catch {
      }
    }
  }

  private void EmitHeartbeat() {
    byte baseMode = (byte)MAVLink.MAV_MODE_FLAG.CUSTOM_MODE_ENABLED;
    if (_armed) {
      baseMode |= (byte)MAVLink.MAV_MODE_FLAG.SAFETY_ARMED;
    }
    EnqueuePacket(MAVLink.MAVLINK_MSG_ID.HEARTBEAT, new MAVLink.mavlink_heartbeat_t {
      type = (byte)MAVLink.MAV_TYPE.QUADROTOR,
      autopilot = (byte)MAVLink.MAV_AUTOPILOT.ARDUPILOTMEGA,
      base_mode = baseMode,
      custom_mode = 0, // STABILIZE
      system_status = (byte)MAVLink.MAV_STATE.STANDBY,
      mavlink_version = 3,
    });
  }

  private void EmitAutopilotVersion() {
    EnqueuePacket(MAVLink.MAVLINK_MSG_ID.AUTOPILOT_VERSION, new MAVLink.mavlink_autopilot_version_t {
      capabilities = (ulong)(MAVLink.MAV_PROTOCOL_CAPABILITY.PARAM_FLOAT
          | MAVLink.MAV_PROTOCOL_CAPABILITY.MISSION_INT
          | MAVLink.MAV_PROTOCOL_CAPABILITY.COMMAND_INT),
      flight_sw_version = (4u << 24) | (5u << 16) | (7u << 8),
      middleware_sw_version = 0,
      os_sw_version = 0,
      board_version = 9,
      vendor_id = 0x2DAE,
      product_id = 0x1011,
      uid = 0x123456789ABCDEF0UL,
      flight_custom_version = new byte[8],
      middleware_custom_version = new byte[8],
      os_custom_version = new byte[8],
      uid2 = new byte[18],
    });
  }

  private void EmitTelemetry(int tick) {
    uint ms = (uint)(tick * 50);
    EnqueuePacket(MAVLink.MAVLINK_MSG_ID.ATTITUDE, new MAVLink.mavlink_attitude_t {
      time_boot_ms = ms,
      roll = (float)(Math.Sin(tick * 0.1) * 0.2),
      pitch = (float)(Math.Cos(tick * 0.1) * 0.1),
      yaw = (float)((tick * 0.05) % (Math.PI * 2)),
    });
    EnqueuePacket(MAVLink.MAVLINK_MSG_ID.GLOBAL_POSITION_INT, new MAVLink.mavlink_global_position_int_t {
      time_boot_ms = ms,
      lat = 410082000,
      lon = 289784000,
      alt = 55000,
      relative_alt = 15000,
      hdg = 9000,
    });
    EnqueuePacket(MAVLink.MAVLINK_MSG_ID.VFR_HUD, new MAVLink.mavlink_vfr_hud_t {
      airspeed = InjectNaNTelemetry ? float.NaN : 12.5f,
      groundspeed = 11.8f,
      heading = 90,
      throttle = 42,
      alt = 15.0f,
      climb = InjectNaNTelemetry ? float.PositiveInfinity : 0.4f,
    });
    EnqueuePacket(MAVLink.MAVLINK_MSG_ID.SYS_STATUS, new MAVLink.mavlink_sys_status_t {
      voltage_battery = 16400,
      current_battery = 1250,
      battery_remaining = 78,
    });
    EnqueuePacket(MAVLink.MAVLINK_MSG_ID.BATTERY_STATUS, new MAVLink.mavlink_battery_status_t {
      id = 0,
      voltages = new ushort[] { 4100, 4100, 4100, 4100, ushort.MaxValue, ushort.MaxValue, ushort.MaxValue, ushort.MaxValue, ushort.MaxValue, ushort.MaxValue },
      current_battery = 1250,
      battery_remaining = 78,
    });
    EnqueuePacket(MAVLink.MAVLINK_MSG_ID.GPS_RAW_INT, new MAVLink.mavlink_gps_raw_int_t {
      time_usec = (ulong)ms * 1000,
      fix_type = 3,
      lat = 410082000,
      lon = 289784000,
      alt = 55000,
      eph = 80,
      epv = 100,
      satellites_visible = 14,
    });
    EnqueuePacket(MAVLink.MAVLINK_MSG_ID.RC_CHANNELS, new MAVLink.mavlink_rc_channels_t {
      time_boot_ms = ms,
      chancount = 8,
      chan1_raw = 1500,
      chan2_raw = 1500,
      chan3_raw = 1100,
      chan4_raw = 1500,
      chan5_raw = 1500,
      chan6_raw = 1500,
      chan7_raw = 1500,
      chan8_raw = 1500,
    });
    EnqueuePacket(MAVLink.MAVLINK_MSG_ID.SERVO_OUTPUT_RAW, new MAVLink.mavlink_servo_output_raw_t {
      time_usec = ms * 1000,
      servo1_raw = 1500,
      servo2_raw = 1500,
      servo3_raw = 1500,
      servo4_raw = 1500,
    });
  }

  private void EmitAllParams() {
    for (int i = 0; i < _paramOrder.Count; i++) {
      EmitParam(i);
    }
  }

  private void EmitParam(int index) {
    string name = _paramOrder[index];
    float value = _params[name];
    var idBytes = new byte[16];
    Encoding.ASCII.GetBytes(name, 0, Math.Min(16, name.Length), idBytes, 0);
    EnqueuePacket(MAVLink.MAVLINK_MSG_ID.PARAM_VALUE, new MAVLink.mavlink_param_value_t {
      param_id = idBytes,
      param_value = value,
      param_type = (byte)MAVLink.MAV_PARAM_TYPE.REAL32,
      param_count = (ushort)_paramOrder.Count,
      param_index = (ushort)index,
    });
  }

  private void EmitStatusText(string text, byte severity) {
    var bytes = new byte[50];
    Encoding.ASCII.GetBytes(text, 0, Math.Min(50, text.Length), bytes, 0);
    EnqueuePacket(MAVLink.MAVLINK_MSG_ID.STATUSTEXT, new MAVLink.mavlink_statustext_t {
      severity = severity,
      text = bytes,
    });
  }

  private void EnqueuePacket(MAVLink.MAVLINK_MSG_ID id, object payload) {
    if (_unplugged) {
      return;
    }
    int seq = Interlocked.Increment(ref _seq) & 0xFF;
    byte[] pkt = _txParse.GenerateMAVLinkPacket20(id, payload, sign: false, sysid: 1, compid: 1, sequence: seq);
    lock (_rxLock) {
      foreach (byte b in pkt) {
        _rxQueue.Enqueue(b);
      }
      _rxReady.Set();
    }
  }

  private static string DecodeParamId(byte[]? raw) {
    if (raw == null) {
      return "";
    }
    int len = Array.IndexOf(raw, (byte)0);
    if (len < 0) {
      len = raw.Length;
    }
    return Encoding.ASCII.GetString(raw, 0, len);
  }

  public void Dispose() {
    if (Interlocked.Exchange(ref _disposed, 1) != 0) {
      return;
    }
    _isOpen = false;
    try {
      _cts.Cancel();
    } catch {
    }
    try {
      _rxReady.Set();
    } catch {
    }
    try {
      _cts.Dispose();
    } catch {
    }
    try {
      _rxReady.Dispose();
    } catch {
    }
    try {
      _txAccum.Dispose();
    } catch {
    }
  }

  private sealed class MockBackingStream : Stream {
    private readonly MockCubeBlackSerial _owner;
    public MockBackingStream(MockCubeBlackSerial owner) => _owner = owner;
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => 0;
    public override long Position { get => 0; set { } }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => _owner.Read(buffer, offset, count);
    public override long Seek(long offset, SeekOrigin origin) => 0;
    public override void SetLength(long value) { }
    public override void Write(byte[] buffer, int offset, int count) => _owner.Write(buffer, offset, count);
  }
}
