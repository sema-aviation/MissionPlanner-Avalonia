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
  private bool _connecting;
  private bool _disposed;

  public ObservableCollection<string> Ports { get; } = new();
  public ObservableCollection<int> Bauds { get; } =
      new() { 9600, 19200, 38400, 57600, 115200, 230400, 460800, 921600 };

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

  public ConnectionViewModel() {
    _comPort.Progress += OnProgress;
    RefreshPorts();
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

    _ = Task.Run(() => {
      try {
        foreach (var mav in _comPort.MAVlist.ToArray()) {
          mav.cs.rateattitude = 4;
          mav.cs.rateposition = 2;
          mav.cs.ratestatus = 2;
          mav.cs.ratesensors = 2;
          mav.cs.raterc = 2;
        }
        RequestStreams();
      } catch {
      }
      return SerialReaderLoop(cts, gen);
    });
  }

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
    int consecutiveErrors = 0;
    int consecutiveHeartbeatErrors = 0;

    while (!ct.IsCancellationRequested) {
      if (!IsStreamOpenSafe(_comPort.BaseStream)) {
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
          if (readAny || (now - lastSettingsUpdate).TotalMilliseconds >= 50) {
            lastSettingsUpdate = now;
            foreach (var mav in _comPort.MAVlist.ToArray()) {
              mav.cs.UpdateCurrentSettings(null, false, _comPort, mav);
            }
          }

          if ((now - lastHeartbeat).TotalSeconds >= 1) {
            lastHeartbeat = now;
            if (SendHeartbeat()) {
              consecutiveHeartbeatErrors = 0;
            } else if (++consecutiveHeartbeatErrors >= 3) {
              HandleLinkLost(generation);
              break;
            }
          }
        }

        consecutiveErrors = 0;
        int delayMs = _comPort.giveComport ? 50 : (readAny ? 2 : 15);
        await Task.Delay(delayMs, ct).ConfigureAwait(false);
      } catch (OperationCanceledException) {
        break;
      } catch {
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

  private bool SendHeartbeat() {
    var mavs = _comPort.MAVlist.ToArray();
    if (mavs.Length == 0) {
      return IsStreamOpenSafe(_comPort.BaseStream);
    }
    bool anyOk = false;
    foreach (var mav in mavs) {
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
      AppState.RaiseConnectionChanged();
    });
  }

  private void OnProgress(int percent, string status) =>
      Dispatcher.UIThread.Post(() => {
        Progress = percent;
        if (!string.IsNullOrEmpty(status)) {
          Status = status;
        }
        _connectDialog?.Set(percent < 0 ? 0 : percent, status);
      });

  [RelayCommand]
  private void RefreshPorts() {
    var cur = SelectedPort;
    Ports.Clear();
    Ports.Add("AUTO");
    try {
      foreach (var p in DedupePorts(SerialPort.GetPortNames())) {
        Ports.Add(p);
      }
    } catch {
    }
    foreach (var net in new[] { "TCP", "UDP", "UDPCl", "WS" }) {
      Ports.Add(net);
    }

    SelectedPort = Ports.Contains(cur ?? "") ? cur : Ports.FirstOrDefault(p => p != "AUTO");
  }

  private static readonly string[] _internalPorts = { "Bluetooth-Incoming-Port", "debug-console" };

  internal static IEnumerable<string> DedupePorts(string[] names) {
    var all = names.Distinct()
        .Where(n => !_internalPorts.Any(p => n.Contains(p, StringComparison.OrdinalIgnoreCase)))
        .ToList();
    var cuDevices = new HashSet<string>(
        all.Where(n => n.Contains("/cu.")).Select(n => n.Replace("/cu.", "/tty.")));
    var filtered = all.Where(n => !cuDevices.Contains(n)).ToList();

    if (OperatingSystem.IsLinux()) {
      var resolvedTargets = new HashSet<string>(
          filtered.Where(n => !n.StartsWith("/dev/serial/by-id/", StringComparison.Ordinal)),
          StringComparer.Ordinal);
      filtered = filtered.Where(n => {
        if (!n.StartsWith("/dev/serial/by-id/", StringComparison.Ordinal)) {
          return true;
        }
        try {
          var target = new FileInfo(n).ResolveLinkTarget(returnFinalTarget: true)?.FullName;
          return string.IsNullOrEmpty(target) || !resolvedTargets.Contains(target);
        } catch {
          return true;
        }
      }).ToList();
    }

    return filtered.OrderBy(n => n, StringComparer.Ordinal);
  }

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

  [RelayCommand]
  private async Task ToggleConnect() {
    if (_connecting) {
      return;
    }

    if (IsStreamOpenSafe(_comPort.BaseStream)) {
      if (_comPort.MAV?.cs?.armed == true) {
        bool confirm = await Services.Dialogs.Confirm(
            "Disconnect while armed?",
            "The vehicle is currently ARMED. Disconnect telemetry link anyway?");
        if (!confirm) {
          return;
        }
      }

      StopReader();
      await AppState.TransportRelease.WaitForCurrentAsync(_comPort, TimeSpan.FromSeconds(2));
      CloseLogs();
      IsConnected = false;
      ConnectText = "CONNECT";
      Status = "Disconnected.";
      AppState.RaiseConnectionChanged();
      return;
    }

    var sel = SelectedPort;
    if (string.IsNullOrEmpty(sel)) {
      await Services.Dialogs.Alert("Connect", "No port selected.");
      return;
    }

    _connecting = true;
    Services.ProgressReporter? dlg = null;
    CancellationTokenRegistration cancelReg = default;
    try {
      ICommsSerial? stream = await BuildStreamAsync(sel);
      if (stream == null) {
        Status = "";
        return;
      }

      await AppState.TransportRelease.WaitForCurrentAsync(_comPort, TimeSpan.FromSeconds(1));
      _comPort.BaseStream = stream;

      OpenLogs();

      dlg = new Services.ProgressReporter("Connecting Mavlink");
      _connectDialog = dlg;
      AppState.ActiveConnectReporter = dlg;
      dlg.Set(0, $"Connecting {sel}…");

      cancelReg = dlg.Token.Register(() => {
        _ = AppState.TransportRelease.Begin(_comPort);
        Dispatcher.UIThread.Post(() => {
          IsConnected = false;
          ConnectText = "CONNECT";
          Status = "";
          AppState.RaiseConnectionChanged();
        });
      });
      dlg.Show2();

      Exception? openError = null;
      try {
        await Task.Run(() => _comPort.Open(getparams: false, skipconnectedcheck: true, showui: true));
        if (IsStreamOpenSafe(_comPort.BaseStream) && !dlg.CancelRequested &&
            _comPort.MAV.compid != (byte)MAVLink.MAV_COMPONENT.MAV_COMP_ID_PERIPHERAL) {
          await Task.Run(() => _comPort.getParamList());
        }
      } catch (Exception ex) {
        openError = ex;
      }

      _connectDialog = null;
      AppState.ActiveConnectReporter = null;
      cancelReg.Dispose();

      if (dlg.CancelRequested) {
        dlg.MarkCompleted();
        dlg.Close();
        _ = AppState.TransportRelease.Begin(_comPort);
        CloseLogs();
        IsConnected = false;
        ConnectText = "CONNECT";
        Status = "";
        AppState.RaiseConnectionChanged();
        return;
      }

      if (openError != null) {
        dlg.MarkCompleted();
        dlg.Close();
        _ = AppState.TransportRelease.Begin(_comPort);
        CloseLogs();
        IsConnected = false;
        Status = "";
        await Services.Dialogs.Alert("Connection error", openError.Message);
        return;
      }

      IsConnected = IsStreamOpenSafe(_comPort.BaseStream);
      ConnectText = IsConnected ? "DISCONNECT" : "CONNECT";
      if (IsConnected) {
        Status = $"Connected. {_comPort.MAV.param.Count} params.";
        StartReader();

        _ = Task.Run(() => {
          try {
            RawParamsViewModel.SaveSnapshot(_comPort);
          } catch {
          }
        });

        dlg.Set(100, Status);
        dlg.MarkCompleted();
        await Task.Delay(800);
        dlg.Close();
      } else {
        string reason = !string.IsNullOrWhiteSpace(dlg.LastError)
            ? dlg.LastError
            : $"Could not connect on {sel}.";
        dlg.MarkCompleted();
        dlg.Close();
        _ = AppState.TransportRelease.Begin(_comPort);
        CloseLogs();
        Status = "";
        await Services.Dialogs.Alert("Connection failed", reason);
      }
      AppState.RaiseConnectionChanged();
    } catch (Exception ex) {
      _connectDialog = null;
      AppState.ActiveConnectReporter = null;
      cancelReg.Dispose();
      if (dlg != null) {
        dlg.MarkCompleted();
        dlg.Close();
      }
      _ = AppState.TransportRelease.Begin(_comPort);
      CloseLogs();
      Status = "";
      IsConnected = false;
      await Services.Dialogs.Alert("Connection error", ex.Message);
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

      default:
        return new SerialPort { PortName = sel, BaudRate = SelectedBaud };
    }
  }

  private ICommsSerial? ScanForPort() {
    try {
      CommsSerialScan.Scan(false);
      var deadline = DateTime.UtcNow.AddSeconds(20);
      while (!CommsSerialScan.foundport && CommsSerialScan.run == 1 && DateTime.UtcNow < deadline) {
        Thread.Sleep(300);
      }
      return CommsSerialScan.portinterface?.FirstOrDefault();
    } finally {
      CommsSerialScan.run = 0;
    }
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
