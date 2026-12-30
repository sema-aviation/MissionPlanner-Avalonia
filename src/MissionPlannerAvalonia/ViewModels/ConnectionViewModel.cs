using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MissionPlanner;
using MissionPlanner.Comms;
using MissionPlanner.Utilities;
using MissionPlannerAvalonia.Views;

namespace MissionPlannerAvalonia.ViewModels;

public partial class ConnectionViewModel : ViewModelBase, IDisposable {
  private readonly MAVLinkInterface _comPort = AppState.comPort;
  private readonly object _readerSync = new();
  private readonly object _logSync = new();
  private long _readerGeneration;
  private volatile bool _connecting;
  private bool _disposed;

  public ObservableCollection<string> Ports { get; } = new();
  public ObservableCollection<int> Bauds { get; } =
      new() { 9600, 19200, 38400, 57600, 115200, 230400, 460800, 921600 };

  public ObservableCollection<VehicleOption> Vehicles { get; } = new();

  [ObservableProperty]
  private VehicleOption? _selectedVehicle;

  [ObservableProperty]
  private bool _hasMultipleVehicles;

  private bool _syncingVehicles;
  private int _lastProgressPct = -1;
  private string _lastProgressStatus = "";
  private int _progressFlushPending;

  partial void OnSelectedVehicleChanged(VehicleOption? value) {
    if (_syncingVehicles || value == null) {
      return;
    }
    try {
      _comPort.sysidcurrent = value.SysId;
      _comPort.compidcurrent = value.CompId;
      AppState.RaiseConnectionChanged();
    } catch {
    }
  }

  public sealed record VehicleOption(byte SysId, byte CompId, string Label) {
    public override string ToString() => Label;
  }

  [ObservableProperty]
  private string? _selectedPort;

  [ObservableProperty]
  private int _selectedBaud = 115200;

  [ObservableProperty]
  private bool _isConnected;

  [ObservableProperty]
  private string _connectText = "CONNECT";

  [ObservableProperty]
  private string _status = "";

  [ObservableProperty]
  private int _progress = -1;

  [ObservableProperty]
  private bool _readOnly;

  partial void OnReadOnlyChanged(bool value) => _comPort.ReadOnly = value;

  partial void OnSelectedBaudChanged(int value) {
    if (value > 0) {
      try {
        Settings.Instance["baudrate"] = value.ToString();
      } catch {
      }
    }
  }

  public ConnectionViewModel() {
    try {
      int savedBaud = Settings.Instance.GetInt32("baudrate", 115200);
      if (Bauds.Contains(savedBaud)) {
        _selectedBaud = savedBaud;
      }
    } catch {
    }
    _comPort.Progress += OnProgress;
    Ports.Add("AUTO");
    foreach (var net in new[] { "TCP", "UDP", "UDPCl", "WS" }) {
      Ports.Add(net);
    }
    SelectedPort = "AUTO";
    _ = RefreshPortsAsync();
  }

  private Services.ProgressReporter? _connectDialog;
  private CancellationTokenSource? _readerCts;

  private void StartReader() {
    long gen;
    CancellationTokenSource cts;
    lock (_readerSync) {
      StopReaderLocked();
      gen = ++_readerGeneration;
      cts = new CancellationTokenSource();
      _readerCts = cts;
    }

    _ = Task.Run(() => SerialReaderLoop(cts, gen));
  }

  private void ApplyConfiguredStreamRates() {
    try {
      var s = Settings.Instance;
      int att = ClampRate(s.GetInt32("CMB_rateattitude", 4));
      int pos = ClampRate(s.GetInt32("CMB_rateposition", 2));
      int status = ClampRate(s.GetInt32("CMB_ratestatus", 2));
      int sensors = ClampRate(s.GetInt32("CMB_ratesensors", 2));
      int rc = ClampRate(s.GetInt32("CMB_raterc", 2));
      foreach (var mav in _comPort.MAVlist.ToArray()) {
        mav.cs.rateattitude = att;
        mav.cs.rateposition = pos;
        mav.cs.ratestatus = status;
        mav.cs.ratesensors = sensors;
        mav.cs.raterc = rc;
      }
    } catch {
    }
  }

  private static int ClampRate(int rate) => Math.Clamp(rate, -1, 50);

  private void RequestStreams() {
    try {
      foreach (var mav in _comPort.MAVlist.ToArray()) {
        _comPort.requestDatastream(MAVLink.MAV_DATA_STREAM.EXTENDED_STATUS, mav.cs.ratestatus, mav.sysid, mav.compid);
        _comPort.requestDatastream(MAVLink.MAV_DATA_STREAM.POSITION, mav.cs.rateposition, mav.sysid, mav.compid);
        _comPort.requestDatastream(MAVLink.MAV_DATA_STREAM.EXTRA1, mav.cs.rateattitude, mav.sysid, mav.compid);
        _comPort.requestDatastream(MAVLink.MAV_DATA_STREAM.EXTRA2, mav.cs.rateattitude, mav.sysid, mav.compid);
        _comPort.requestDatastream(MAVLink.MAV_DATA_STREAM.EXTRA3, mav.cs.ratesensors, mav.sysid, mav.compid);
        _comPort.requestDatastream(MAVLink.MAV_DATA_STREAM.RAW_SENSORS, mav.cs.ratesensors, mav.sysid, mav.compid);
        _comPort.requestDatastream(MAVLink.MAV_DATA_STREAM.RC_CHANNELS, mav.cs.raterc, mav.sysid, mav.compid);
      }
    } catch {
    }
  }

  private void StopReader() {
    lock (_readerSync) {
      StopReaderLocked();
    }
  }

  private void StopReaderLocked() {
    _readerGeneration++;
    var old = _readerCts;
    _readerCts = null;
    if (old != null) {
      try {
        old.Cancel();
      } catch {
      }
      try {
        old.Dispose();
      } catch {
      }
    }
  }

  private static bool IsStreamOpenSafe(ICommsSerial? stream) {
    try {
      return stream?.IsOpen == true;
    } catch {
      return false;
    }
  }

  private async Task SerialReaderLoop(CancellationTokenSource cts, long generation) {
    var ct = cts.Token;
    var lastHeartbeat = DateTime.MinValue;
    var lastSettingsUpdate = DateTime.MinValue;
    var lastVersionRetry = DateTime.MinValue;
    int versionRetries = 0;
    int consecutiveErrors = 0;
    int consecutiveHeartbeatErrors = 0;

    while (!ct.IsCancellationRequested) {
      bool isConnecting = _connecting;
      if (!IsStreamOpenSafe(_comPort.BaseStream)) {
        if (isConnecting) {
          try {
            await Task.Delay(20, ct).ConfigureAwait(false);
          } catch (OperationCanceledException) {
            break;
          }
          continue;
        }
        HandleLinkLost(generation);
        break;
      }

      try {
        bool readAny = false;
        if (_comPort.giveComport == false) {
          var start = DateTime.UtcNow;
          while (_comPort.giveComport == false && IsStreamOpenSafe(_comPort.BaseStream) &&
                 !ct.IsCancellationRequested && start.AddSeconds(1) > DateTime.UtcNow) {
            int avail;
            try {
              avail = _comPort.BaseStream.BytesToRead;
            } catch {
              throw;
            }
            if (avail <= 0) {
              break;
            }
            await _comPort.readPacketAsync().ConfigureAwait(false);
            readAny = true;
          }

          var now = DateTime.UtcNow;
          if (!isConnecting && (now - lastSettingsUpdate).TotalMilliseconds >= 50) {
            lastSettingsUpdate = now;
            var mavs = _comPort.MAVlist.ToArray();
            foreach (var mav in mavs) {
              mav.cs.UpdateCurrentSettings(null, false, _comPort, mav);
            }
            if (mavs.Length != Vehicles.Count) {
              Dispatcher.UIThread.Post(RefreshVehicles);
            }
          }

          // Retry AUTOPILOT_VERSION if initial connect missed capabilities (enables FTP / MISSION_INT).
          if (!isConnecting && versionRetries < 3
              && (now - lastVersionRetry).TotalSeconds >= 5
              && _comPort.MAV?.cs?.capabilities == 0) {
            lastVersionRetry = now;
            versionRetries++;
            try {
              _comPort.getVersion(_comPort.MAV.sysid, _comPort.MAV.compid, false);
            } catch {
            }
          }
        }

        // Send GCS heartbeats even while giveComport == true (slow param/mission/log transfers)
        // so ArduPilot FS_GCS_ENABLE does not trigger mid-transfer.
        var hbNow = DateTime.UtcNow;
        if (!isConnecting && (hbNow - lastHeartbeat).TotalSeconds >= 1) {
          lastHeartbeat = hbNow;
          if (!ShouldSendHeartbeat() || SendHeartbeat()) {
            consecutiveHeartbeatErrors = 0;
          } else if (!_comPort.giveComport && ++consecutiveHeartbeatErrors >= 3) {
            HandleLinkLost(generation);
            break;
          }
        }

        consecutiveErrors = 0;
        int delayMs = _comPort.giveComport ? 25 : (readAny ? 2 : 15);
        await Task.Delay(delayMs, ct).ConfigureAwait(false);
      } catch (OperationCanceledException) {
        break;
      } catch {
        if (isConnecting) {
          try {
            await Task.Delay(25, ct).ConfigureAwait(false);
          } catch (OperationCanceledException) {
            break;
          }
          continue;
        }
        if (++consecutiveErrors >= 5) {
          HandleLinkLost(generation);
          break;
        }
        try {
          await Task.Delay(50, ct).ConfigureAwait(false);
        } catch (OperationCanceledException) {
          break;
        }
      }
    }
  }

  private static bool ShouldSendHeartbeat() {
    try {
      return Settings.Instance.GetBoolean("CHK_GCSheartbeat", true);
    } catch {
      return true;
    }
  }

  private bool SendHeartbeat() {
    var mavs = _comPort.MAVlist.ToArray();
    if (mavs.Length == 0) {
      return IsStreamOpenSafe(_comPort.BaseStream);
    }
    bool anyOk = false;
    var sentProtocols = new HashSet<(bool MavV2, bool Signing)>();
    foreach (var mav in mavs) {
      if (!sentProtocols.Add((mav.mavlinkv2, mav.signing))) {
        continue;
      }
      try {
        _comPort.sendPacket(
            new MAVLink.mavlink_heartbeat_t {
              type = (byte)MAVLink.MAV_TYPE.GCS,
              autopilot = (byte)MAVLink.MAV_AUTOPILOT.INVALID,
              mavlink_version = 3,
            },
            mav.sysid, mav.compid);
        anyOk = true;
      } catch {
      }
    }
    return anyOk;
  }

  private void RefreshVehicles() {
    try {
      var mavs = _comPort.MAVlist.ToArray();
      _syncingVehicles = true;
      try {
        Vehicles.Clear();
        foreach (var m in mavs) {
          string label = $"MAV {m.sysid}:{m.compid} ({m.aptype})";
          Vehicles.Add(new VehicleOption(m.sysid, m.compid, label));
        }
        HasMultipleVehicles = Vehicles.Count > 1;
        SelectedVehicle = Vehicles.FirstOrDefault(
            v => v.SysId == _comPort.sysidcurrent && v.CompId == _comPort.compidcurrent)
            ?? Vehicles.FirstOrDefault();
      } finally {
        _syncingVehicles = false;
      }
    } catch {
    }
  }

  private void HandleLinkLost(long generation) {
    lock (_readerSync) {
      if (_readerGeneration != generation) {
        return;
      }
      StopReaderLocked();
    }

    _ = AppState.TransportRelease.Begin(_comPort);
    CloseLogs();

    Dispatcher.UIThread.Post(() => {
      IsConnected = false;
      ConnectText = "CONNECT";
      Status = "Connection lost.";
      Vehicles.Clear();
      HasMultipleVehicles = false;
      SelectedVehicle = null;
      AppState.RaiseConnectionChanged();
    });
  }

  private void OnProgress(int percent, string status) {
    Volatile.Write(ref _lastProgressPct, percent);
    if (!string.IsNullOrEmpty(status)) {
      Volatile.Write(ref _lastProgressStatus, status);
    }
    if (Interlocked.Exchange(ref _progressFlushPending, 1) != 0) {
      return;
    }
    Dispatcher.UIThread.Post(() => {
      Interlocked.Exchange(ref _progressFlushPending, 0);
      if (_disposed) {
        return;
      }
      int pct = Volatile.Read(ref _lastProgressPct);
      string st = Volatile.Read(ref _lastProgressStatus);
      Progress = pct;
      if (!string.IsNullOrEmpty(st)) {
        Status = st;
      }
      _connectDialog?.Set(pct < 0 ? 0 : pct, st);
    });
  }

  [RelayCommand]
  private void RefreshPorts() {
    ApplyPortList(Services.SerialPortDiscovery.GetPorts());
  }

  private async Task RefreshPortsAsync() {
    try {
      var discovered = await Task.Run(Services.SerialPortDiscovery.GetPorts).ConfigureAwait(false);
      Dispatcher.UIThread.Post(() => {
        if (!_disposed) {
          ApplyPortList(discovered);
        }
      });
    } catch {
    }
  }

  private void ApplyPortList(string[] discovered) {
    var cur = SelectedPort;
    Ports.Clear();
    Ports.Add("AUTO");
    foreach (var p in discovered) {
      Ports.Add(p);
    }
    foreach (var net in new[] { "TCP", "UDP", "UDPCl", "WS" }) {
      Ports.Add(net);
    }

    SelectedPort = !string.IsNullOrEmpty(cur) && Ports.Contains(cur)
        ? cur
        : Ports.FirstOrDefault(p => p != "AUTO");
  }

  internal static IEnumerable<string> DedupePorts(string[] names) =>
      Services.SerialPortDiscovery.DedupePorts(names);

  private void OpenLogs() {
    lock (_logSync) {
      CloseLogsLocked();
      try {
        Directory.CreateDirectory(Settings.Instance.LogDir);
        var dt = DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss");
        string tlog = Path.Combine(Settings.Instance.LogDir, dt + ".tlog");
        string rlog = Path.Combine(Settings.Instance.LogDir, dt + ".rlog");
        int a = 1;
        while (File.Exists(tlog) || File.Exists(rlog)) {
          dt = DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss") + "-" + a++;
          tlog = Path.Combine(Settings.Instance.LogDir, dt + ".tlog");
          rlog = Path.Combine(Settings.Instance.LogDir, dt + ".rlog");
        }
        BufferedStream? tStream = null;
        BufferedStream? rStream = null;
        try {
          tStream = new BufferedStream(
              File.Open(tlog, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None));
          rStream = new BufferedStream(
              File.Open(rlog, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None));
          _comPort.logfile = tStream;
          _comPort.rawlogfile = rStream;
        } catch {
          tStream?.Dispose();
          rStream?.Dispose();
        }
      } catch {
      }
    }
  }

  private void CloseLogs() {
    lock (_logSync) {
      CloseLogsLocked();
    }
  }

  private void CloseLogsLocked() {
    var t = _comPort.logfile;
    var r = _comPort.rawlogfile;
    _comPort.logfile = null;
    _comPort.rawlogfile = null;
    try {
      t?.Flush();
      t?.Close();
    } catch {
    }
    try {
      r?.Flush();
      r?.Close();
    } catch {
    }
  }

  public async Task<bool> DisconnectAsync(bool confirmArmed = true) {
    if (!IsStreamOpenSafe(_comPort.BaseStream)) {
      StopReader();
      CloseLogs();
      IsConnected = false;
      ConnectText = "CONNECT";
      return true;
    }

    if (confirmArmed && _comPort.MAV?.cs?.armed == true) {
      bool confirm = await Services.Dialogs.Confirm(
          "Disconnect while armed?",
          "The vehicle is currently ARMED. Disconnect telemetry link anyway?");
      if (!confirm) {
        return false;
      }
    }

    StopReader();
    await AppState.TransportRelease.WaitForCurrentAsync(_comPort, TimeSpan.FromSeconds(2));
    CloseLogs();
    IsConnected = false;
    ConnectText = "CONNECT";
    Status = "Disconnected.";
    Vehicles.Clear();
    HasMultipleVehicles = false;
    SelectedVehicle = null;
    AppState.RaiseConnectionChanged();
    return true;
  }

  public async Task<bool> ConnectTcpAsync(string host, int port, bool showDialog = false) {
    if (_connecting) {
      return false;
    }
    if (IsStreamOpenSafe(_comPort.BaseStream)) {
      return true;
    }

    Store("TCP_host", host);
    Store("TCP_port", port.ToString());
    return await ConnectStreamAsync(new TcpSerial(), $"TCP {host}:{port}", showDialog);
  }

  [RelayCommand]
  private async Task ToggleConnect() {
    if (_connecting) {
      return;
    }

    if (IsStreamOpenSafe(_comPort.BaseStream)) {
      await DisconnectAsync(confirmArmed: true);
      return;
    }

    var sel = SelectedPort;
    if (string.IsNullOrEmpty(sel)) {
      await Services.Dialogs.Alert("Connect", "No port selected.");
      return;
    }

    ICommsSerial? stream = await BuildStreamAsync(sel);
    if (stream == null) {
      Status = "";
      return;
    }

    await ConnectStreamAsync(stream, sel, showDialog: true);
  }

  internal async Task<bool> ConnectStreamAsync(
      ICommsSerial stream, string label, bool showDialog) {
    if (_connecting) {
      return false;
    }

    _connecting = true;
    Services.ProgressReporter? dlg = null;
    CancellationTokenRegistration cancelReg = default;
    try {
      await AppState.TransportRelease.WaitForCurrentAsync(_comPort, TimeSpan.FromSeconds(1));

      // Reset stale MAV states and playback flags before opening the new link.
      try {
        _comPort.logreadmode = false;
        _comPort.logplaybackfile = null;
        _comPort.MAVlist.Clear();
        _comPort.MAV.cs.ResetInternals();
      } catch {
      }

      _comPort.BaseStream = stream;
      OpenLogs();

      // Start the background packet reader BEFORE Open() (matching upstream MainV2) so
      // getVersion(), DO_SEND_BANNER, and getParamListMavftp() receive packets during connect.
      StartReader();

      if (showDialog) {
        dlg = new Services.ProgressReporter("Connecting Mavlink");
        _connectDialog = dlg;
        AppState.ActiveConnectReporter = dlg;
        dlg.Set(0, $"Connecting {label}…");

        cancelReg = dlg.Token.Register(() => {
          StopReader();
          _ = AppState.TransportRelease.Begin(_comPort);
          Dispatcher.UIThread.Post(() => {
            IsConnected = false;
            ConnectText = "CONNECT";
            Status = "";
            AppState.RaiseConnectionChanged();
          });
        });
        dlg.Show2();
      }

      Exception? openError = null;
      bool bgParams = false;
      try {
        bgParams = Settings.Instance.GetBoolean("Params_BG", false);
      } catch {
      }
      try {
        await Task.Run(() => _comPort.Open(getparams: false, skipconnectedcheck: true, showui: showDialog));
        if (!bgParams && IsStreamOpenSafe(_comPort.BaseStream) && dlg?.CancelRequested != true &&
            _comPort.MAV.compid != (byte)MAVLink.MAV_COMPONENT.MAV_COMP_ID_PERIPHERAL) {
          await Task.Run(() => _comPort.getParamList());
        }
      } catch (Exception ex) {
        openError = ex;
      }

      _connectDialog = null;
      AppState.ActiveConnectReporter = null;
      cancelReg.Dispose();

      if (dlg?.CancelRequested == true) {
        dlg.MarkCompleted();
        dlg.Close();
        StopReader();
        _ = AppState.TransportRelease.Begin(_comPort);
        CloseLogs();
        IsConnected = false;
        ConnectText = "CONNECT";
        Status = "";
        AppState.RaiseConnectionChanged();
        return false;
      }

      if (openError != null) {
        if (dlg != null) {
          dlg.MarkCompleted();
          dlg.Close();
        }
        StopReader();
        _ = AppState.TransportRelease.Begin(_comPort);
        CloseLogs();
        IsConnected = false;
        ConnectText = "CONNECT";
        Status = "";
        if (showDialog) {
          await Services.Dialogs.Alert("Connection error", openError.Message);
        }
        return false;
      }

      bool connected = IsStreamOpenSafe(_comPort.BaseStream);
      IsConnected = connected;
      ConnectText = connected ? "DISCONNECT" : "CONNECT";
      if (connected) {
        RefreshVehicles();
        Status = bgParams
            ? "Connected. Loading params in background…"
            : $"Connected. {_comPort.MAV.param.Count} params.";

        _ = Task.Run(() => {
          ApplyConfiguredStreamRates();
          RequestStreams();
          if (bgParams && IsStreamOpenSafe(_comPort.BaseStream)
              && _comPort.MAV.compid != (byte)MAVLink.MAV_COMPONENT.MAV_COMP_ID_PERIPHERAL) {
            try {
              _comPort.getParamList();
              Dispatcher.UIThread.Post(() => {
                if (IsConnected) {
                  Status = $"Connected. {_comPort.MAV.param.Count} params.";
                }
              });
            } catch {
            }
          }
          try {
            RawParamsViewModel.SaveSnapshot(_comPort);
          } catch {
          }
          try {
            var ver = _comPort.MAV?.cs?.version;
            if (ver != null && ver.Major > 0) {
              _ = ParameterMetaDataRepositoryAPMpdef.GetMetaDataVersioned(ver);
            }
          } catch {
          }
        });

        if (dlg != null) {
          dlg.Set(100, Status);
          dlg.MarkCompleted();
          await Task.Delay(800);
          dlg.Close();
        }
      } else {
        string reason = !string.IsNullOrWhiteSpace(dlg?.LastError)
            ? dlg!.LastError
            : $"Could not connect on {label}.";
        if (dlg != null) {
          dlg.MarkCompleted();
          dlg.Close();
        }
        StopReader();
        _ = AppState.TransportRelease.Begin(_comPort);
        CloseLogs();
        Status = "";
        if (showDialog) {
          await Services.Dialogs.Alert("Connection failed", reason);
        }
      }
      AppState.RaiseConnectionChanged();
      return connected;
    } catch (Exception ex) {
      _connectDialog = null;
      AppState.ActiveConnectReporter = null;
      cancelReg.Dispose();
      if (dlg != null) {
        dlg.MarkCompleted();
        dlg.Close();
      }
      StopReader();
      _ = AppState.TransportRelease.Begin(_comPort);
      CloseLogs();
      Status = "";
      IsConnected = false;
      ConnectText = "CONNECT";
      if (showDialog) {
        await Services.Dialogs.Alert("Connection error", ex.Message);
      }
      return false;
    } finally {
      _connecting = false;
    }
  }

  private async Task<ICommsSerial?> BuildStreamAsync(string sel) {
    switch (sel) {
      case "AUTO":
        return await Task.Run(ScanForPort);

      case "TCP": {
          var v = await PromptAsync("TCP client", "Host / IP", Setting("TCP_host", "127.0.0.1"),
                                     "Remote port", Setting("TCP_port", "5760"));
          if (v == null) {
            return null;
          }

          Store("TCP_host", v[0]);
          Store("TCP_port", v[1]);
          return new TcpSerial();
        }

      case "UDPCl": {
          var v = await PromptAsync("UDP client", "Host / IP", Setting("UDP_host", "127.0.0.1"),
                                     "Remote port", Setting("UDP_port", "14550"));
          if (v == null) {
            return null;
          }

          Store("UDP_host", v[0]);
          Store("UDP_port", v[1]);
          return new UdpSerialConnect();
        }

      case "UDP": {
          var v = await PromptAsync("UDP listener", "Local port", Setting("UDP_port", "14550"), null, "");
          if (v == null) {
            return null;
          }

          Store("UDP_port", v[0]);
          return new UdpSerial();
        }

      case "WS": {
          var v = await PromptAsync("WebSocket", "URL", Setting("WS_url", "ws://127.0.0.1:8080"), null, "");
          if (v == null) {
            return null;
          }

          Store("WS_url", v[0]);
          return new WebSocket();
        }

      default: {
          var sp = new SerialPort { PortName = sel, BaudRate = SelectedBaud };
          try {
            sp.DtrEnable = Settings.Instance.GetBoolean("CHK_resetapmonconnect", false);
            sp.RtsEnable = Settings.Instance.GetBoolean("CHK_rtsresetesp32", false);
          } catch {
          }
          return sp;
        }
    }
  }

  private ICommsSerial? ScanForPort() {
    // Use filtered SerialPortDiscovery ports on background tasks (never upstream CommsSerialScan,
    // which spawns foreground threads opening DCD-blocking /dev/tty.* devices on macOS).
    var ports = Services.SerialPortDiscovery.GetPorts();
    if (ports.Length == 0) {
      return null;
    }

    int[] bauds = { 115200, 57600 };
    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
    var foundTcs = new TaskCompletionSource<ICommsSerial?>(
        TaskCreationOptions.RunContinuationsAsynchronously);

    var tasks = ports.Select(portName => Task.Run(() => {
      foreach (int baud in bauds) {
        if (cts.IsCancellationRequested) {
          return;
        }
        SerialPort? sp = null;
        try {
          sp = new SerialPort {
            PortName = portName,
            BaudRate = baud,
            ReadTimeout = 500,
            WriteTimeout = 500,
          };
          sp.Open();
          var deadline = DateTime.UtcNow.AddMilliseconds(1600);
          var parser = new MAVLink.MavlinkParse();
          using var rxStream = new MemoryStream();
          var buf = new byte[256];
          while (DateTime.UtcNow < deadline && !cts.IsCancellationRequested && sp.IsOpen) {
            if (sp.BytesToRead > 0) {
              int n = sp.Read(buf, 0, Math.Min(buf.Length, sp.BytesToRead));
              rxStream.Write(buf, 0, n);
              if (ContainsValidMavlinkFrame(rxStream.GetBuffer(), (int)rxStream.Length, parser)) {
                try {
                  sp.Close();
                } catch {
                }
                if (foundTcs.TrySetResult(new SerialPort { PortName = portName, BaudRate = baud })) {
                  cts.Cancel();
                }
                return;
              }
              if (rxStream.Length > 4096) {
                var tail = rxStream.ToArray();
                rxStream.SetLength(0);
                rxStream.Write(tail, tail.Length - 512, 512);
              }
            } else {
              Thread.Sleep(40);
            }
          }
        } catch {
        } finally {
          try {
            sp?.Close();
          } catch {
          }
          try {
            sp?.Dispose();
          } catch {
          }
        }
      }
    }, cts.Token)).ToArray();

    try {
      Task.WhenAll(tasks).ContinueWith(
          _ => foundTcs.TrySetResult(null), TaskScheduler.Default);
      return foundTcs.Task.Wait(TimeSpan.FromSeconds(13)) ? foundTcs.Task.Result : null;
    } catch {
      return null;
    }
  }

  internal static bool ContainsValidMavlinkFrame(byte[] buffer, int length, MAVLink.MavlinkParse parser) {
    for (int i = 0; i < length; i++) {
      if (buffer[i] != 0xFE && buffer[i] != 0xFD) {
        continue;
      }
      int remaining = length - i;
      if (remaining < 8) {
        break;
      }
      try {
        using var ms = new MemoryStream(buffer, i, remaining, writable: false);
        var pkt = parser.ReadPacket(ms);
        if (pkt != null && pkt.Length >= 8) {
          return true;
        }
      } catch {
      }
    }
    return false;
  }

  private static string Setting(string key, string fallback) {
    var v = AppState.CommsSettings.TryGetValue(key, out var s) ? s : Settings.Instance[key] ?? "";
    return string.IsNullOrEmpty(v) ? fallback : v;
  }

  private static void Store(string key, string? value) {
    string val = value ?? "";
    AppState.CommsSettings[key] = val;
    try {
      Settings.Instance[key] = val;
    } catch {
    }
  }

  private static async Task<string[]?> PromptAsync(
      string title, string l1, string v1, string? l2, string v2) {
    var owner = (Avalonia.Application.Current?.ApplicationLifetime
                 as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
    if (owner == null) {
      return new[] { v1, v2 };
    }

    var r = await ConnectDialog.Show(owner, title, l1, v1, l2, v2);
    if (r == null) {
      return null;
    }

    return new[] { r[0] ?? "", r[1] ?? "" };
  }

  public void Dispose() {
    if (_disposed) {
      return;
    }
    _disposed = true;
    _comPort.Progress -= OnProgress;
    StopReader();
    _ = AppState.TransportRelease.Begin(_comPort);
    CloseLogs();
  }
}
