using System;
using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MissionPlanner.ArduPilot;
using MissionPlannerAvalonia.Services;

namespace MissionPlannerAvalonia.ViewModels.GCSViews.ConfigurationView;

public partial class ConfigFailSafeViewModel : ParamPageBase, IBackstageLifecycle, IDisposable {
  private static readonly IBrush _normalBrush = new SolidColorBrush(Color.Parse("#94C11F"));
  private static readonly IBrush _throttleLowBrush = Brushes.Red;

  private readonly DispatcherTimer _timer;

  public string Vehicle { get; }
  public bool IsCopter { get; }
  public bool IsPlane { get; }
  public bool IsRover { get; }
  public string WikiUrl { get; }

  public ObservableCollection<ParamField> RadioFields { get; } = new();
  public ObservableCollection<ParamField> GcsFields { get; } = new();
  public ObservableCollection<ParamField> BatteryFields { get; } = new();

  public FailsafeChannel[] Channels { get; }

  [ObservableProperty]
  private string _currentMode = "—";

  [ObservableProperty]
  private string _armedText = "Disarmed";

  [ObservableProperty]
  private string _gpsText = "GPS: No GPS";

  [ObservableProperty]
  private IBrush _modeBrush = _normalBrush;

  [RelayCommand]
  private void OpenWiki() => Dialogs.OpenUrl(WikiUrl);

  public ConfigFailSafeViewModel() {
    Title = "Failsafe";
    Intro = "Throttle, battery and GCS failsafe behaviour. Ensure props are removed before testing.";

    var fw = comPort.MAV.cs.firmware;
    IsCopter = fw == Firmwares.ArduCopter2;
    IsPlane = fw == Firmwares.ArduPlane;
    IsRover = fw == Firmwares.ArduRover;
    Vehicle = fw.ToString();
    WikiUrl = IsCopter
        ? "https://ardupilot.org/copter/docs/failsafe-landing-page.html"
        : "https://ardupilot.org/plane/docs/advanced-failsafe-configuration.html";

    if (IsPlane) {

      FG(RadioFields, "THR_FAILSAFE", "combo");
      FG(RadioFields, "THR_FS_VALUE");
      FG(RadioFields, "THR_FS_ACTION", "combo");

      FG(GcsFields, "FS_GCS_ENABL", "combo");
      FG(GcsFields, "FS_SHORT_ACTN", "combo");
      FG(GcsFields, "FS_LONG_ACTN", "combo");

      FGfirst(BatteryFields, "combo", "BATT_FS_LOW_ACT", "FS_BATT_ENABLE");
      FGfirst(BatteryFields, null, "BATT_LOW_VOLT", "FS_BATT_VOLTAGE", "LOW_VOLT");
      FGfirst(BatteryFields, null, "BATT_LOW_MAH", "FS_BATT_MAH");
      if (comPort.MAV.param.ContainsKey("BATT_LOW_TIMER")) {
        FG(BatteryFields, "BATT_LOW_TIMER");
      }
    } else {

      FG(RadioFields, "FS_THR_ENABLE", "combo");
      FG(RadioFields, "FS_THR_VALUE");

      FG(GcsFields, "FS_GCS_ENABLE", "combo");

      FGfirst(BatteryFields, "combo", "BATT_FS_LOW_ACT", "FS_BATT_ENABLE");
      FGfirst(BatteryFields, null, "LOW_VOLT", "FS_BATT_VOLTAGE", "BATT_LOW_VOLT");
      FGfirst(BatteryFields, null, "FS_BATT_MAH", "BATT_LOW_MAH");

      if (comPort.MAV.param.ContainsKey("BATT_LOW_TIMER")) {
        FG(BatteryFields, "BATT_LOW_TIMER");
      }
    }

    Channels = new FailsafeChannel[16];
    for (int i = 0; i < 16; i++) {
      Channels[i] = new FailsafeChannel(i + 1) { InBrush = _normalBrush, OutBrush = _normalBrush };
    }

    _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
    _timer.Tick += (_, _) => Pump();
  }

  public void OnActivated() {
    Pump();
    _timer.Start();
  }

  public void OnDeactivated() => _timer.Stop();

  private ParamField FG(ObservableCollection<ParamField> group, string name, string? kind = null) {
    var f = F(name, kind);
    group.Add(f);
    return f;
  }

  private void FGfirst(ObservableCollection<ParamField> group, string? kind, params string[] names) {
    foreach (var n in names) {
      if (comPort.MAV.param.ContainsKey(n)) {
        FG(group, n, kind);
        return;
      }
    }
  }

  private readonly float[] _inBuf = new float[16];
  private readonly float[] _outBuf = new float[16];

  private void Pump() {
    try {
      var cs = comPort.MAV?.cs;
      if (cs == null) {
        return;
      }
      _inBuf[0] = cs.ch1in;
      _inBuf[1] = cs.ch2in;
      _inBuf[2] = cs.ch3in;
      _inBuf[3] = cs.ch4in;
      _inBuf[4] = cs.ch5in;
      _inBuf[5] = cs.ch6in;
      _inBuf[6] = cs.ch7in;
      _inBuf[7] = cs.ch8in;
      _inBuf[8] = cs.ch9in;
      _inBuf[9] = cs.ch10in;
      _inBuf[10] = cs.ch11in;
      _inBuf[11] = cs.ch12in;
      _inBuf[12] = cs.ch13in;
      _inBuf[13] = cs.ch14in;
      _inBuf[14] = cs.ch15in;
      _inBuf[15] = cs.ch16in;

      _outBuf[0] = cs.ch1out;
      _outBuf[1] = cs.ch2out;
      _outBuf[2] = cs.ch3out;
      _outBuf[3] = cs.ch4out;
      _outBuf[4] = cs.ch5out;
      _outBuf[5] = cs.ch6out;
      _outBuf[6] = cs.ch7out;
      _outBuf[7] = cs.ch8out;
      _outBuf[8] = cs.ch9out;
      _outBuf[9] = cs.ch10out;
      _outBuf[10] = cs.ch11out;
      _outBuf[11] = cs.ch12out;
      _outBuf[12] = cs.ch13out;
      _outBuf[13] = cs.ch14out;
      _outBuf[14] = cs.ch15out;
      _outBuf[15] = cs.ch16out;

      double fsThr = 0;
      var param = comPort.MAV?.param;
      if (param != null) {
        if (param.ContainsKey("FS_THR_VALUE")) {
          fsThr = param["FS_THR_VALUE"].Value;
        } else if (param.ContainsKey("THR_FS_VALUE")) {
          fsThr = param["THR_FS_VALUE"].Value;
        }
      }

      for (int i = 0; i < 16; i++) {
        Channels[i].In = double.IsFinite(_inBuf[i]) ? _inBuf[i] : 0;
        Channels[i].Out = double.IsFinite(_outBuf[i]) ? _outBuf[i] : 0;
      }

      bool thrLow = double.IsFinite(fsThr) && fsThr > 0 && _inBuf[2] > 0 && _inBuf[2] < fsThr;
      Channels[2].InBrush = thrLow ? _throttleLowBrush : _normalBrush;

      CurrentMode = cs.mode ?? "—";
      ModeBrush = thrLow ? _throttleLowBrush : _normalBrush;
      ArmedText = cs.armed ? "Armed" : "Disarmed";
      GpsText = (int)cs.gpsstatus switch {
        0 => "GPS: No GPS",
        1 => "GPS: No Fix",
        2 => "GPS: 2D Fix",
        3 => "GPS: 3D Fix",
        _ => "GPS: 3D Fix (RTK)",
      };
    } catch {
    }
  }

  public void Dispose() => _timer.Stop();
}

public partial class FailsafeChannel : ObservableObject {
  public FailsafeChannel(int number) {
    Number = number;
  }

  public int Number { get; }

  [ObservableProperty]
  private double _in;

  [ObservableProperty]
  private double _out;

  [ObservableProperty]
  private IBrush _inBrush = Brushes.Gray;

  [ObservableProperty]
  private IBrush _outBrush = Brushes.Gray;
}
