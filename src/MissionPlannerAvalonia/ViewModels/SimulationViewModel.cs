using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MissionPlanner;
using MissionPlanner.Comms;
using MissionPlanner.Utilities;
using MissionPlannerAvalonia.Services;

namespace MissionPlannerAvalonia.ViewModels;

public partial class SimulationViewModel : ViewModelBase, IDisposable {
  private const int _maxLogChars = 48_000;
  private readonly SitlLauncher _sitl = new();
  private readonly MAVLinkInterface _comPort = AppState.comPort;
  private readonly ConnectionViewModel? _connection;
  private bool _disposed;

  public event Action? RequestFlightData;

  [ObservableProperty]
  private string _status = "Select a firmware to simulate, then press Start.";

  [ObservableProperty]
  private string _log = "";

  [ObservableProperty]
  [NotifyCanExecuteChangedFor(nameof(StartStopCommand))]
  private bool _isBusy;

  [ObservableProperty]
  private bool _isRunning;

  [ObservableProperty]
  private string _startStopText = "Start";

  [ObservableProperty]
  private bool _isPlane = true;

  [ObservableProperty]
  private bool _isRover;

  [ObservableProperty]
  private bool _isCopter;

  [ObservableProperty]
  private bool _isHeli;

  [ObservableProperty]
  private double _homeLat;

  [ObservableProperty]
  private double _homeLng;

  [ObservableProperty]
  private double _homeAlt;

  [ObservableProperty]
  private int _heading;

  [ObservableProperty]
  private int _simSpeed = 1;

  [ObservableProperty]
  private string _selectedModel = "";

  [ObservableProperty]
  private string _extraCmdline = "";

  [ObservableProperty]
  private bool _wipeEeprom;

  [ObservableProperty]
  private int _selectedChannelIndex;

  public IReadOnlyList<string> Models { get; } = new[] {
    "", "quadplane", "xplane", "xplane-heli", "firefly", "+", "quad", "copter", "x",
    "hexa", "octa", "tri", "y6", "heli", "heli-dual", "heli-compound", "singlecopter",
    "coaxcopter", "rover", "crrcsim", "jsbsim", "flightaxis", "gazebo", "last_letter",
    "tracker", "balloon", "plane", "calibration", "plane-jet", "sailboat", "motorboat",
    "morse-rover", "rover-skid", "plane-3d",
  };

  public IReadOnlyList<string> Channels { get; } = new[] {
    "Latest (Dev)", "Beta", "Stable", "Skip Download",
  };

  public SimulationViewModel(ConnectionViewModel? connection = null) {
    _connection = connection;
    _sitl.Log += OnLog;

    try {
      SelectedChannelIndex = Settings.Instance.GetInt32("sitl_download_version");
    } catch {
      SelectedChannelIndex = 0;
    }

    if (SelectedChannelIndex < 0 || SelectedChannelIndex >= Channels.Count) {
      SelectedChannelIndex = 0;
    }

    InitHome();

    if (!SitlSupported) {
      Status = "No prebuilt SITL for macOS. Build from source or run under Linux/WSL.";
    }
  }

  public bool SitlSupported => SitlLauncher.PlatformSupported;

  private void InitHome() {
    var planned = _comPort.MAV?.cs?.PlannedHomeLocation;
    if (planned != null && (planned.Lat != 0 || planned.Lng != 0)) {
      SetHome(planned.Lat, planned.Lng);
    } else {
      SetHome(-35.3633515, 149.1652412);
    }
  }

  public void SetHome(double lat, double lng, bool fetchAltitude = true) {
    HomeLat = lat;
    HomeLng = lng;
    if (!fetchAltitude) {
      return;
    }
    _ = Task.Run(() => {
      double alt = 0;
      try {
        alt = srtm.getAltitude(lat, lng).alt;
        if (!double.IsFinite(alt)) {
          alt = 0;
        }
      } catch {
      }
      Dispatcher.UIThread.Post(() => {
        if (Math.Abs(HomeLat - lat) < 1e-7 && Math.Abs(HomeLng - lng) < 1e-7) {
          HomeAlt = alt;
        }
      });
    });
  }

  private SitlVehicle SelectedVehicle =>
      IsCopter ? SitlVehicle.Copter :
      IsRover ? SitlVehicle.Rover :
      IsHeli ? SitlVehicle.Heli :
      SitlVehicle.Plane;

  private SitlChannel SelectedChannel => SelectedChannelIndex switch {
    1 => SitlChannel.Beta,
    2 => SitlChannel.Stable,
    3 => SitlChannel.Skip,
    _ => SitlChannel.Dev,
  };

  private string BuildHome() => string.Format(CultureInfo.InvariantCulture, "{0},{1},{2},{3}",
      HomeLat, HomeLng, HomeAlt, Heading);

  private void OnLog(string line) {
    if (_disposed) {
      return;
    }
    Dispatcher.UIThread.Post(() => {
      if (_disposed) {
        return;
      }
      var next = Log + line + "\n";
      if (next.Length > _maxLogChars) {
        next = next[^_maxLogChars..];
      }
      Log = next;
      Status = line;
    });
  }

  [RelayCommand(CanExecute = nameof(CanStartStop))]
  private async Task StartStop() {
    if (IsRunning) {
      _sitl.Stop();
      await DisconnectAsync();
      IsRunning = false;
      StartStopText = "Start";
      Status = "SITL stopped.";
      return;
    }

    try {
      Settings.Instance["sitl_download_version"] =
          SelectedChannelIndex.ToString(CultureInfo.InvariantCulture);
    } catch {

    }

    IsBusy = true;
    StartStopText = "Starting…";
    try {
      var opts = new SitlStartOptions {
        Vehicle = SelectedVehicle,
        Channel = SelectedChannel,
        Model = SelectedModel,
        Home = BuildHome(),
        Speed = SimSpeed,
        ExtraCmdline = ExtraCmdline,
        WipeEeprom = WipeEeprom,
      };

      bool ok = await _sitl.StartAsync(opts);
      if (!ok) {
        Status = "SITL did not start (no prebuilt binary on this platform/channel?). See log.";
        StartStopText = "Start";
        return;
      }

      Status = $"Connecting to {_sitl.TcpEndpoint} …";
      bool connected = await ConnectAsync();
      IsRunning = true;
      StartStopText = "Stop";
      Status = connected
          ? $"SITL running and connected on {_sitl.TcpEndpoint}."
          : $"SITL running on {_sitl.TcpEndpoint}. Auto-connect failed, connect manually.";

      if (connected) {
        RequestFlightData?.Invoke();
      }
    } catch (Exception ex) {
      Status = "Start error: " + ex.Message;
      StartStopText = "Start";
    } finally {
      IsBusy = false;
    }
  }

  private bool CanStartStop() => !IsBusy && SitlSupported;

  private async Task<bool> ConnectAsync() {
    if (_connection != null) {
      return await _connection.ConnectTcpAsync("127.0.0.1", 5760, showDialog: false);
    }
    if (_comPort.BaseStream?.IsOpen == true) {
      return true;
    }

    AppState.CommsSettings["TCP_host"] = "127.0.0.1";
    AppState.CommsSettings["TCP_port"] = "5760";
    _comPort.BaseStream = new TcpSerial();
    try {
      await Task.Run(() => _comPort.Open(getparams: true, skipconnectedcheck: true, showui: false));
      bool open = _comPort.BaseStream.IsOpen;
      if (open) {
        AppState.RaiseConnectionChanged();
      }
      return open;
    } catch (Exception ex) {
      OnLog("Connect error: " + ex.Message);
      return false;
    }
  }

  private async Task DisconnectAsync() {
    if (_connection != null) {
      await _connection.DisconnectAsync(confirmArmed: false);
      return;
    }
    if (_comPort.BaseStream?.IsOpen == true) {
      await AppState.TransportRelease.WaitForCurrentAsync(_comPort, TimeSpan.FromSeconds(2));
      AppState.RaiseConnectionChanged();
    }
  }

  public void Dispose() {
    if (_disposed) {
      return;
    }
    _disposed = true;
    _sitl.Log -= OnLog;
    try {
      _sitl.Stop();
    } catch {
    }
  }
}
