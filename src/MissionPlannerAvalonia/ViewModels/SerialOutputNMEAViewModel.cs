using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MissionPlanner;
using MissionPlanner.Comms;

namespace MissionPlannerAvalonia.ViewModels;

public partial class SerialOutputNMEAViewModel : ViewModelBase, IDisposable {
  private readonly MAVLinkInterface _comPort = AppState.comPort;

  private TcpListener? _listener;
  private ICommsSerial? _stream;
  private Thread? _thread;
  private volatile bool _run;

  public SerialOutputNMEAViewModel() {
    RefreshPorts();
    SelectedBaud = 4800;
    UpdateRateHz = 5;
  }

  public ObservableCollection<string> Ports { get; } = new();

  public ObservableCollection<int> Bauds { get; } = new() {
      4800, 9600, 19200, 38400, 57600, 115200,
  };

  public ObservableCollection<double> Rates { get; } = new() { 1, 2, 5, 10 };

  [ObservableProperty]
  private string? _selectedPort;

  [ObservableProperty]
  private int _selectedBaud;

  [ObservableProperty]
  private double _updateRateHz;

  [ObservableProperty]
  private string _status = "Stopped.";

  [ObservableProperty]
  private string _connectButtonText = "Connect";

  [ObservableProperty]
  private string _lastSentence = "";

  public bool IsRunning => _run;

  [RelayCommand]
  private void RefreshPorts() {
    var sel = SelectedPort;
    Ports.Clear();
    foreach (var p in Services.SerialPortDiscovery.GetPorts()) {
      Ports.Add(p);
    }

    Ports.Add("TCP Host - 14551");
    Ports.Add("UDP Host - 14551");
    SelectedPort = sel != null && Ports.Contains(sel) ? sel : Ports.FirstOrDefault();
  }

  [RelayCommand]
  private async Task ToggleConnect() {
    if (_run || _listener != null) {
      Stop();
      return;
    }

    if (string.IsNullOrEmpty(SelectedPort)) {
      Status = "Pick a port first.";
      return;
    }

    string port = SelectedPort;
    int baud = SelectedBaud;
    try {
      switch (port) {
        case "TCP Host - 14551": {
            var tcp = new TcpSerial();
            _stream = tcp;
            _listener = new TcpListener(IPAddress.Any, 14551);
            _listener.Start(0);
            _listener.BeginAcceptTcpClient(OnAcceptTcpClient, (_listener, tcp));
            break;
          }

        case "UDP Host - 14551": {
            var udp = new UdpSerialConnect();
            await Task.Run(() => udp.Open("127.0.0.1", "14551"));
            _stream = udp;
            break;
          }

        default: {
            var sp = new SerialPort { PortName = port, BaudRate = baud };
            sp.BaudRate = baud;
            await Task.Run(() => sp.Open());
            _stream = sp;
            break;
          }
      }
    } catch (Exception ex) {
      Stop();
      Status = "Error connecting: " + ex.Message;
      return;
    }

    _run = true;
    _thread = new Thread(MainLoop) { IsBackground = true, Name = "Nmea output" };
    _thread.Start();
    ConnectButtonText = "Stop";
    Status = $"Emitting NMEA on {port}.";
    OnPropertyChanged(nameof(IsRunning));
  }

  private void OnAcceptTcpClient(IAsyncResult ar) {
    var (listener, tcp) = ((TcpListener, TcpSerial))ar.AsyncState!;
    try {
      var client = listener.EndAcceptTcpClient(ar);
      tcp.client = client;
      listener.BeginAcceptTcpClient(OnAcceptTcpClient, (listener, tcp));
    } catch {

    }
  }

  private void MainLoop() {
    while (_run) {
      try {
        if (_stream == null || !_stream.IsOpen) {
          Thread.Sleep(20);
          continue;
        }

        var cs = _comPort.MAV.cs;
        double csLat = double.IsFinite(cs.lat) ? cs.lat : 0;
        double csLng = double.IsFinite(cs.lng) ? cs.lng : 0;
        double csAltAsl = double.IsFinite(cs.altasl) ? cs.altasl : 0;
        double csYaw = double.IsFinite(cs.yaw) ? cs.yaw : 0;
        double csGroundSpeed = double.IsFinite(cs.groundspeed) ? cs.groundspeed : 0;
        double csGroundCourse = double.IsFinite(cs.groundcourse) ? cs.groundcourse : 0;
        double csHdop = double.IsFinite(cs.gpshdop) ? cs.gpshdop : 0;

        double lat = (int)csLat + (csLat - (int)csLat) * .6;
        double lng = (int)csLng + (csLng - (int)csLng) * .6;
        double altM = CurrentState.multiplieralt > 0 ? csAltAsl / CurrentState.multiplieralt : csAltAsl;
        var now = DateTime.UtcNow;

        string line = string.Format(CultureInfo.InvariantCulture,
            "$GP{0},{1:HHmmss.fff},{2},{3},{4},{5},{6},{7},{8},{9},{10},{11},{12},{13},", "GGA",
            now, Math.Abs(lat * 100).ToString("0000.00000", CultureInfo.InvariantCulture),
            csLat < 0 ? "S" : "N",
            Math.Abs(lng * 100).ToString("00000.00000", CultureInfo.InvariantCulture),
            csLng < 0 ? "W" : "E",
            cs.gpsstatus >= 3 ? 1 : 0, cs.satcount, csHdop,
            altM, "M", "0.0", "M", "");
        Send(line);

        line = string.Format(CultureInfo.InvariantCulture,
            "$GP{0},{1},{2},{3},{4},{5:HHmmss.fff},{6},{7}", "GLL",
            Math.Abs(lat * 100).ToString("0000.00", CultureInfo.InvariantCulture),
            csLat < 0 ? "S" : "N",
            Math.Abs(lng * 100).ToString("00000.00", CultureInfo.InvariantCulture),
            csLng < 0 ? "W" : "E", now, "A", "A");
        Send(line);

        line = string.Format(CultureInfo.InvariantCulture,
            "$GP{0},{1:0.0},{2},{3},{4},{5}", "HDG", csYaw, 0, "E", 0, "E");
        Send(line);

        double groundSpeedMs = CurrentState.multiplierspeed > 0
            ? csGroundSpeed / CurrentState.multiplierspeed
            : csGroundSpeed;
        line = string.Format(CultureInfo.InvariantCulture,
            "$GP{0},{1},{2},{3},{4}", "VTG",
            csGroundCourse.ToString("000", CultureInfo.InvariantCulture),
            csYaw.ToString("000", CultureInfo.InvariantCulture),
            (groundSpeedMs * 1.943844).ToString("00.0", CultureInfo.InvariantCulture),
            (groundSpeedMs * 3.6).ToString("00.0", CultureInfo.InvariantCulture));
        Send(line);

        line = string.Format(CultureInfo.InvariantCulture,
            "$GP{0},{1:HHmmss.fff},{2},{3},{4},{5},{6},{7},{8},{9:ddMMyy},{10},{11},{12}", "RMC",
            now, "A", Math.Abs(lat * 100).ToString("0.00000", CultureInfo.InvariantCulture),
            csLat < 0 ? "S" : "N",
            Math.Abs(lng * 100).ToString("0.00000", CultureInfo.InvariantCulture),
            csLng < 0 ? "W" : "E",
            (groundSpeedMs * 1.943844).ToString("0.0", CultureInfo.InvariantCulture),
            csGroundCourse.ToString("0.0", CultureInfo.InvariantCulture), now, 0, "E", "A");
        Send(line);

        double rate = double.IsFinite(UpdateRateHz) ? Math.Clamp(UpdateRateHz, 0.1, 20.0) : 5.0;
        var nextSend = DateTime.UtcNow.AddMilliseconds(1000.0 / rate);
        var sleepFor = Math.Min((int)Math.Abs((nextSend - DateTime.UtcNow).TotalMilliseconds), 4000);
        Thread.Sleep(Math.Max(1, sleepFor));
      } catch {
        Thread.Sleep(50);
      }
    }
  }

  private void Send(string line) {
    string checksum = GetChecksum(line);
    string full = line + "*" + checksum + "\r";
    _stream?.WriteLine(full);
    Dispatcher.UIThread.Post(() => LastSentence = full.TrimEnd());
  }

  public static string GetChecksum(string sentence) {
    int checksum = 0;
    foreach (char c in sentence) {
      if (c == '$') {
        continue;
      }

      if (c == '*') {
        break;
      }

      int b = c & 0xFF;
      checksum = checksum == 0 ? b : checksum ^ b;
    }

    return checksum.ToString("X2", CultureInfo.InvariantCulture);
  }

  private void Stop() {
    _run = false;
    try {
      _listener?.Stop();
    } catch {
    }

    _listener = null;

    var stream = _stream;
    _stream = null;
    if (stream != null) {
      _ = Services.MavLinkTransportRelease.ReleaseStream(stream);
    }

    var thread = _thread;
    _thread = null;
    if (thread != null) {
      _ = Task.Run(() => {
        try {
          thread.Join(500);
        } catch {
        }
      });
    }

    ConnectButtonText = "Connect";
    Status = "Stopped.";
    OnPropertyChanged(nameof(IsRunning));
  }

  public void Dispose() => Stop();
}
