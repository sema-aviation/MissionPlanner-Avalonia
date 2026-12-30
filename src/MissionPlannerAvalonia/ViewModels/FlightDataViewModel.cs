using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MissionPlanner;
using MissionPlanner.Utilities;
using MissionPlannerAvalonia.Services;
using MissionPlannerAvalonia.ViewModels.GCSViews.ConfigurationView;

namespace MissionPlannerAvalonia.ViewModels;

public partial class FlightDataViewModel : ViewModelBase, IDisposable {
  private readonly MAVLinkInterface _comPort = AppState.comPort;
  private readonly DispatcherTimer _timer;
  private readonly TlogPlayer _tlog = new();
  private readonly LuaScriptHost _lua = new();
  private bool _disposed;
  private bool _suppressMountNudge;
  private long _lastStatusRefreshTick;

  private bool _isActive = true;
  public bool IsActive {
    get => _isActive;
    set {
      if (_isActive == value) {
        return;
      }
      _isActive = value;
      if (_disposed) {
        return;
      }
      if (value) {
        if (!_timer.IsEnabled) {
          _timer.Start();
        }
      } else if (_timer.IsEnabled) {
        _timer.Stop();
      }
    }
  }
  public bool IsStatusTabActive { get; set; }
  public string ActiveSubTab { get; set; } = "Quick";

  public event Action<double, double>? GuidedTargetUpdated;

  [ObservableProperty]
  private double _roll;

  [ObservableProperty]
  private double _pitch;

  [ObservableProperty]
  private double _yaw;

  [ObservableProperty]
  private double _alt;

  [ObservableProperty]
  private double _groundSpeed;

  [ObservableProperty]
  private double _airSpeed;

  [ObservableProperty]
  private double _wpDist;

  [ObservableProperty]
  private int _wpNo;

  [ObservableProperty]
  private double _verticalSpeed;

  [ObservableProperty]
  private double _distToHome;

  [ObservableProperty]
  private double _batteryVoltage;

  [ObservableProperty]
  private int _batteryRemaining;

  [ObservableProperty]
  private double _satCount;

  [ObservableProperty]
  private int _gpsFixType;

  [ObservableProperty]
  private double _gpsHdop;

  [ObservableProperty]
  private string _mode = "—";

  [ObservableProperty]
  private bool _armed;

  [ObservableProperty]
  private string _armText = "ARM";

  [ObservableProperty]
  private string _messages = "";

  [ObservableProperty]
  private string _statusText = "";

  private int _lastMsgCount = -1;
  private string _vehicleMessagesText = "";
  private readonly System.Collections.Generic.List<string> _gcsLogLines = new();
  private string _gcsHudAlert = "";
  private long _gcsHudAlertUntilTick;

  public ObservableCollection<ServoOut> Servos { get; } = new();

  [ObservableProperty]
  private bool _prearmOk;

  [ObservableProperty]
  private string _prearmText = "—";

  [ObservableProperty]
  private double _ekfStatus;

  [ObservableProperty]
  private double _vibeMax;

  [ObservableProperty]
  private long _vibeClipTotal;

  [ObservableProperty]
  private string _hudMessage = "";

  [ObservableProperty]
  private string _altUnit = MissionPlanner.CurrentState.AltUnit ?? "m";

  [ObservableProperty]
  private string _speedUnit = MissionPlanner.CurrentState.SpeedUnit ?? "m/s";

  [ObservableProperty]
  private string _distanceUnit = MissionPlanner.CurrentState.DistanceUnit ?? "m";

  [ObservableProperty]
  private bool _linkLost;

  private MissionPlanner.ArduPilot.Firmwares? _modesFirmware;

  public ObservableCollection<string> Modes { get; } =
      new()
      {
            "STABILIZE",
            "ALT_HOLD",
            "LOITER",
            "AUTO",
            "GUIDED",
            "RTL",
            "LAND",
            "POSHOLD",
            "BRAKE",
            "ACRO",
            "MANUAL",
            "FBWA",
            "FBWB",
            "CRUISE",
            "CIRCLE",
      };

  internal void RefreshModesForFirmware(MissionPlanner.ArduPilot.Firmwares fw) {
    if (_modesFirmware == fw) {
      return;
    }
    _modesFirmware = fw;
    try {
      var list = MissionPlanner.ArduPilot.Common.getModesList(fw);
      if (list == null || list.Count == 0) {
        return;
      }
      var names = list.Select(kv => kv.Value)
          .Where(v => !string.IsNullOrWhiteSpace(v))
          .Distinct(StringComparer.OrdinalIgnoreCase)
          .ToList();
      if (names.Count == 0) {
        return;
      }
      string? prev = SelectedMode;
      Modes.Clear();
      foreach (var n in names) {
        Modes.Add(n);
      }
      SelectedMode = (prev != null && Modes.Contains(prev)) ? prev : Modes[0];
    } catch {
    }
  }

  [ObservableProperty]
  private string _selectedMode = "STABILIZE";

  private bool _lastArmedSpeech;
  private bool _armedSpeechInit;
  private long _lastBattSpeechTick;
  private long _lastAltSpeechTick;
  private long _lastSpeedSpeechTick;

  public FlightDataViewModel() {
    for (int i = 1; i <= 8; i++) {
      Servos.Add(new ServoOut(i));
    }

    for (int ch = 5; ch <= 16; ch++) {
      ServoRelayItems.Add(new ServoChannel(ch));
    }
    for (int r = 0; r < 16; r++) {
      ServoRelayItems.Add(new RelayChannel(r));
    }

    for (int ch = 7; ch <= 13; ch++) {
      AuxOptions.Add(new AuxRow(ch, new ParamField($"RC{ch}_OPTION")));
    }

    InitQuickItems();
    InitTuningFields();

    _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ReadPumpIntervalMs()) };
    _timer.Tick += (_, _) => Pump();
    _timer.Start();

    AppState.PlannerSettingChanged += OnPlannerSettingChanged;
    _tlog.Packet += OnTlogPacket;
    _tlog.Progress += OnTlogProgress;
    _lua.Output += OnLuaOutput;
  }

  private static int ReadPumpIntervalMs() {
    try {
      return Settings.Instance.GetBoolean("SlowMachine", false) ? 250 : 100;
    } catch {
      return 100;
    }
  }

  private void OnPlannerSettingChanged(string key) {
    if (key == "SlowMachine") {
      Dispatcher.UIThread.Post(() => {
        if (!_disposed) {
          _timer.Interval = TimeSpan.FromMilliseconds(ReadPumpIntervalMs());
        }
      });
    } else if (key is "distunits" or "altunits" or "speedunits") {
      Dispatcher.UIThread.Post(() => {
        if (_disposed) {
          return;
        }
        AltUnit = MissionPlanner.CurrentState.AltUnit ?? "m";
        SpeedUnit = MissionPlanner.CurrentState.SpeedUnit ?? "m/s";
        DistanceUnit = MissionPlanner.CurrentState.DistanceUnit ?? "m";
        var cs = _comPort.MAV?.cs;
        foreach (var item in QuickItems) {
          item.Desc = DescFor(cs, item.Field);
        }
      });
    }
  }

  private void CheckSpeechAnnouncements(CurrentState cs) {
    if (!Services.Speech.Enabled) {
      return;
    }
    var s = Settings.Instance;
    bool armedOnly = s.GetBoolean("speech_armed_only", false);

    if (!_armedSpeechInit) {
      _lastArmedSpeech = cs.armed;
      _armedSpeechInit = true;
    } else if (cs.armed != _lastArmedSpeech) {
      _lastArmedSpeech = cs.armed;
      if (s.GetBoolean("speecharmenabled", false)) {
        Services.Speech.Speak(cs.armed ? "Armed" : "Disarmed");
      }
    }

    if (armedOnly && !cs.armed) {
      return;
    }

    long now = Environment.TickCount64;
    if (s.GetBoolean("speechbatteryenabled", false) && now - _lastBattSpeechTick >= 15000) {
      float warnV = s.GetFloat("speechbatteryvolt", 0f);
      int warnPct = s.GetInt32("speechbatterypercent", 20);
      bool lowV = warnV > 0 && cs.battery_voltage > 1 && cs.battery_voltage < warnV;
      bool lowPct = warnPct > 0 && BatteryRemaining > 0 && BatteryRemaining <= warnPct;
      if (lowV || lowPct) {
        _lastBattSpeechTick = now;
        Services.Speech.Speak($"Battery warning {cs.battery_voltage:0.0} volts, {BatteryRemaining} percent");
      }
    }

    if (s.GetBoolean("speechaltenabled", false) && now - _lastAltSpeechTick >= 15000) {
      float minAlt = s.GetFloat("speechaltheight", 0f);
      if (minAlt > 0 && cs.alt > 0 && cs.alt < minAlt) {
        _lastAltSpeechTick = now;
        Services.Speech.Speak($"Low altitude {cs.alt:0} {CurrentState.AltUnit}");
      }
    }

    if (s.GetBoolean("speechlowspeedenabled", false) && now - _lastSpeedSpeechTick >= 15000) {
      float minSpd = s.GetFloat("speechlowspeed", 0f);
      double spd = cs.airspeed > 0 ? cs.airspeed : cs.groundspeed;
      if (minSpd > 0 && spd > 0.5 && spd < minSpd) {
        _lastSpeedSpeechTick = now;
        Services.Speech.Speak($"Low speed {spd:0} {CurrentState.SpeedUnit}");
      }
    }
  }

  private void Pump() {
    if (_disposed || !IsActive) {
      return;
    }
    try {
      var cs = _comPort.MAV?.cs;
      if (cs == null) {
        return;
      }

      Roll = cs.roll;
      Pitch = cs.pitch;
      Yaw = cs.yaw;
      Alt = cs.alt;
      GroundSpeed = cs.groundspeed;
      AirSpeed = cs.airspeed;
      WpDist = cs.wp_dist;
      WpNo = (int)cs.wpno;
      VerticalSpeed = cs.verticalspeed;
      DistToHome = cs.DistToHome;
      BatteryVoltage = cs.battery_voltage;
      double estBatt = EstimateBatteryPercent(
          cs.battery_voltage, cs.current, cs.battery_usedmah, ParamValue("BATT_CAPACITY"),
          ref _peakBattVoltage, cs.battery_remaining);
      BatteryRemaining = double.IsFinite(estBatt) ? (int)Math.Round(estBatt) : 0;
      SatCount = cs.satcount;
      GpsFixType = (int)cs.gpsstatus;
      GpsHdop = cs.gpshdop;
      Mode = cs.mode ?? "—";
      Armed = cs.armed;
      ArmText = cs.armed ? "DISARM" : "ARM";

      Servos[0].Value = (int)cs.ch1out;
      Servos[1].Value = (int)cs.ch2out;
      Servos[2].Value = (int)cs.ch3out;
      Servos[3].Value = (int)cs.ch4out;
      Servos[4].Value = (int)cs.ch5out;
      Servos[5].Value = (int)cs.ch6out;
      Servos[6].Value = (int)cs.ch7out;
      Servos[7].Value = (int)cs.ch8out;

      PrearmOk = cs.prearmstatus;
      PrearmText = PrearmOk ? "Ready to Arm" : "Not Ready to Arm";
      EkfStatus = double.IsFinite(cs.ekfstatus) ? cs.ekfstatus : 0;
      double vx = double.IsFinite(cs.vibex) ? cs.vibex : 0;
      double vy = double.IsFinite(cs.vibey) ? cs.vibey : 0;
      double vz = double.IsFinite(cs.vibez) ? cs.vibez : 0;
      VibeMax = Math.Max(vx, Math.Max(vy, vz));
      VibeClipTotal = cs.vibeclip0 + cs.vibeclip1 + cs.vibeclip2;
      BatCurrent = cs.current;
      NavBearing = cs.nav_bearing;

      WindDir = cs.wind_dir;
      WindVel = cs.wind_vel;
      Aoa = cs.AOA;
      Ssa = cs.SSA;
      XTrackError = cs.xtrack_error;
      TurnRate = cs.turnrate;
      BatteryVoltage2 = cs.battery_voltage2;
      double estBatt2 = cs.battery_remaining2 is > 0 and <= 100
          ? cs.battery_remaining2
          : (cs.battery_remaining2 == 0 ? 0 : Services.BatteryEstimator.EstimatePercent(
              cs.battery_voltage2, cs.battery_remaining2));
      BatteryRemaining2 = double.IsFinite(estBatt2) ? (int)Math.Round(estBatt2) : 0;
      BatCurrent2 = cs.current2;
      ThrottlePercent = cs.ch3percent;
      Failsafe = cs.failsafe;
      SafetyActive = cs.safetyactive;
      LinkQuality = cs.linkqualitygcs;
      var lastPkt = _comPort.MAV?.lastvalidpacket ?? DateTime.MinValue;
      LinkLost = Connected
          && lastPkt != DateTime.MinValue
          && (DateTime.UtcNow - lastPkt).TotalSeconds > 4.0;
      RefreshModesForFirmware(cs.firmware);
      TargetAlt = cs.targetalt;
      TargetSpeed = cs.targetairspeed;

      int wpCount = _comPort.MAV?.wps?.Count ?? 0;
      if (wpCount > WpNumbers.Count - 1) {
        int limit = Math.Min(wpCount + 10, 500);
        for (int i = WpNumbers.Count; i <= limit; i++) {
          WpNumbers.Add(i);
        }
      }

      if (string.Equals(ActiveSubTab, "Quick", StringComparison.OrdinalIgnoreCase)) {
        UpdateQuickItems(cs);
      }
      SampleTuning(cs);
      CheckSpeechAnnouncements(cs);

      if (cs.messages != null && cs.messages.Count != _lastMsgCount) {
        try {
          var snapshot = cs.messages.ToArray();
          _lastMsgCount = snapshot.Length;
          _vehicleMessagesText = string.Join("\n",
              snapshot.TakeLast(200).Select(m => $"{m.time:HH:mm:ss}  {m.message?.TrimEnd()}"));
          RebuildStatusText();
        } catch {
        }
      }

      long tickNow = Environment.TickCount64;
      if (!string.IsNullOrEmpty(_gcsHudAlert) && tickNow < _gcsHudAlertUntilTick) {
        HudMessage = _gcsHudAlert;
      } else {
        string vehicleMsg = "";
        try {
          if (cs.messages != null && cs.messages.Count > 0) {
            var latest = cs.messages[^1];
            if (!string.IsNullOrWhiteSpace(latest.message)
                && (DateTime.Now - latest.time).TotalSeconds <= 15) {
              vehicleMsg = latest.message.Trim();
            }
          }
        } catch {
        }
        HudMessage = vehicleMsg;
      }

      if (_hudUserFields.Count > 0) {
        var sb = new System.Text.StringBuilder();
        foreach (var name in _hudUserFields) {
          if (!_statusPropMap.TryGetValue(name, out var p)) {
            continue;
          }
          object? v;
          try {
            v = p.GetValue(cs);
          } catch {
            v = null;
          }
          sb.AppendLine(v is float or double ? $"{p.Name}: {v:0.00}" : $"{p.Name}: {v}");
        }
        HudCustomText = sb.ToString().TrimEnd();
      } else if (HudCustomText.Length > 0) {
        HudCustomText = "";
      }

      if (IsStatusTabActive) {
        if (tickNow - _lastStatusRefreshTick >= 400) {
          _lastStatusRefreshTick = tickNow;
          RefreshStatus(cs);
        }
      }
      if (string.Equals(ActiveSubTab, "PreFlight", StringComparison.OrdinalIgnoreCase)) {
        RefreshPreflight(cs);
      }
    } catch {
    }
  }

  private double _peakBattVoltage;

  internal static double EstimateBatteryPercent(double voltage, double current, double usedMah,
      double capacityMah, ref double peakVoltage, double firmwarePercent) {
    // Trust autopilot's own SYS_STATUS.battery_remaining whenever valid (0..100).
    // Never override a valid firmware percentage with a voltage/cell-count guess.
    if (double.IsFinite(firmwarePercent) && firmwarePercent > 0 && firmwarePercent <= 100) {
      return firmwarePercent;
    }

    if (voltage < 1.0) {
      peakVoltage = 0;
      return double.IsFinite(firmwarePercent) && firmwarePercent >= 0 ? firmwarePercent : 0;
    }

    if (voltage > peakVoltage) {
      peakVoltage = voltage;
    }

    if (current > 0) {
      var byCapacity = Services.BatteryEstimator.FromCapacity(usedMah, capacityMah);
      if (byCapacity.HasValue) {
        return byCapacity.Value;
      }
    }

    // If firmware explicitly reported 0%, do not fabricate a higher percentage from voltage.
    if (double.IsFinite(firmwarePercent) && firmwarePercent == 0) {
      return 0;
    }

    int cells = Services.BatteryEstimator.InferCells(peakVoltage);
    return Services.BatteryEstimator.EstimatePercent(voltage, cells, firmwarePercent);
  }

  private double ParamValue(string name) {
    try {
      var p = _comPort.MAV?.param;
      return p != null && p.ContainsKey(name) ? p[name].Value : 0;
    } catch {
      return 0;
    }
  }

  [ObservableProperty]
  private double _batCurrent;

  [ObservableProperty]
  private double _windDir;

  [ObservableProperty]
  private double _windVel;

  [ObservableProperty]
  private double _aoa;

  [ObservableProperty]
  private double _ssa;

  [ObservableProperty]
  private double _xTrackError;

  [ObservableProperty]
  private double _turnRate;

  [ObservableProperty]
  private double _batteryVoltage2;

  [ObservableProperty]
  private int _batteryRemaining2;

  [ObservableProperty]
  private double _batCurrent2;

  [ObservableProperty]
  private double _throttlePercent;

  [ObservableProperty]
  private bool _failsafe;

  [ObservableProperty]
  private bool _safetyActive;

  [ObservableProperty]
  private double _linkQuality;

  [ObservableProperty]
  private double _targetAlt;

  [ObservableProperty]
  private double _targetSpeed;

  public ObservableCollection<QuickItem> QuickItems { get; } = new();

  private static readonly (string field, string color)[] _quickDefaults = {
    ("alt", "#D197F8"),
    ("groundspeed", "#FE842E"),
    ("current", "#FF605B"),
    ("airspeed", "#00FF53"),
    ("verticalspeed", "#FEFE56"),
    ("DistToHome", "#00FFFC"),
  };

  private void InitQuickItems() {
    var cs = _comPort.MAV?.cs;
    for (int i = 0; i < _quickDefaults.Length; i++) {
      var key = $"quickView{i + 1}";
      string field = Settings.Instance.ContainsKey(key) && !string.IsNullOrEmpty(Settings.Instance[key])
          ? Settings.Instance[key]
          : _quickDefaults[i].field;
      var item = new QuickItem(field, _quickDefaults[i].color);
      item.Desc = DescFor(cs, field);
      QuickItems.Add(item);
    }
  }

  private static string DescFor(MissionPlanner.CurrentState? cs, string field) {
    try {
      return cs?.GetNameandUnit(field) ?? field;
    } catch {
      return field;
    }
  }

  private void UpdateQuickItems(MissionPlanner.CurrentState cs) {
    foreach (var item in QuickItems) {
      if (!_statusPropMap.TryGetValue(item.Field, out var pi)) {
        continue;
      }
      try {
        object? v = pi.GetValue(cs);
        double num = v switch {
          bool b => b ? 1 : 0,
          IConvertible c => Convert.ToDouble(c, CultureInfo.InvariantCulture),
          _ => item.Number,
        };
        if (double.IsFinite(num)) {
          item.Number = num;
        }
      } catch {
      }
    }
  }

  public void SetQuickField(QuickItem item, string field) {
    item.Field = field;
    item.Desc = DescFor(_comPort.MAV?.cs, field);
    int idx = QuickItems.IndexOf(item);
    if (idx >= 0) {
      Settings.Instance[$"quickView{idx + 1}"] = field;
    }
  }

  public System.Collections.Generic.List<(string name, string desc)> QuickFieldList() {
    var cs = _comPort.MAV?.cs;
    var list = new System.Collections.Generic.List<(string, string)>();
    foreach (var p in _statusProps) {
      var t = Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType;
      if (!IsNumber(t) && t != typeof(bool)) {
        continue;
      }
      list.Add((p.Name, DescFor(cs, p.Name)));
    }
    list.Sort((a, b) => string.Compare(a.Item2, b.Item2, StringComparison.OrdinalIgnoreCase));
    return list;
  }

  public ObservableCollection<StatusItem> Statuses { get; } = new();

  private static readonly System.Collections.Generic.HashSet<string> _excludedStatusProps =
      new(StringComparer.OrdinalIgnoreCase) {
        "GeoFenceDist",
        "Location",
        "localsnrdb",
        "remotesnrdb",
        "DistRSSIRemain",
        "parent",
        "messages",
        "message",
        "connected",
        "crit_AOA",
        "sensors_enabled",
        "sensors_health",
        "sensors_present",
      };

  private static readonly System.Reflection.PropertyInfo[] _statusProps =
      typeof(MissionPlanner.CurrentState)
          .GetProperties()
          .Where(p => p.GetIndexParameters().Length == 0 && p.CanRead
              && !_excludedStatusProps.Contains(p.Name))
          .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
          .ToArray();

  private static readonly System.Collections.Generic.Dictionary<string, System.Reflection.PropertyInfo>
      _statusPropMap = _statusProps.ToDictionary(p => p.Name, StringComparer.Ordinal);

  private void RefreshStatus(MissionPlanner.CurrentState cs) {
    if (Statuses.Count != _statusProps.Length) {
      Statuses.Clear();
      foreach (var p in _statusProps) {
        Statuses.Add(new StatusItem(p.Name));
      }
    }
    for (int i = 0; i < _statusProps.Length; i++) {
      string formatted;
      try {
        object? v = _statusProps[i].GetValue(cs);
        formatted = v is float or double ? $"{v:0.000}" : v?.ToString() ?? "";
      } catch {
        formatted = "";
      }
      Statuses[i].Value = formatted;
    }
  }

  public ObservableCollection<CheckItem> PreflightChecks { get; } = new();

  private const int _autoCheckCount = 6;

  private void RefreshPreflight(MissionPlanner.CurrentState cs) {
    if (PreflightChecks.Count == 0) {
      PreflightChecks.Add(new CheckItem("Ready GPS"));
      PreflightChecks.Add(new CheckItem("Gps Sat Count"));
      PreflightChecks.Add(new CheckItem("Telemetry Signal"));
      PreflightChecks.Add(new CheckItem("Battery Level"));
      PreflightChecks.Add(new CheckItem("Mode"));
      PreflightChecks.Add(new CheckItem("Check Altitude"));
      PreflightChecks.Add(new CheckItem("Tail and wings secured?", manual: true));
      PreflightChecks.Add(new CheckItem("All servos respond to input?", manual: true));
      PreflightChecks.Add(new CheckItem("All servos respond to pitch and roll?", manual: true));
      PreflightChecks.Add(new CheckItem("Center of gravity at indicated point?", manual: true));
      PreflightChecks.Add(new CheckItem("Servo linkages are secure?", manual: true));
      PreflightChecks.Add(new CheckItem("Camera is on and ready to fly?", manual: true));
    }
    float altMult = CurrentState.multiplieralt > 0 ? CurrentState.multiplieralt : 1f;
    double altMeters = double.IsFinite(cs.alt) ? cs.alt / altMult : 0;
    PreflightChecks[0].Set($"Fix {(int)cs.gpsstatus} ({cs.satcount} sats)", cs.gpsstatus >= 3);
    PreflightChecks[1].Set($"{cs.satcount} Sats", cs.satcount >= 6);
    PreflightChecks[2].Set($"{cs.linkqualitygcs}%", cs.linkqualitygcs > 0);
    PreflightChecks[3].Set($"{cs.battery_voltage:0.0} V", cs.battery_voltage > 1);
    PreflightChecks[4].Set(cs.mode ?? "Unknown", !string.IsNullOrEmpty(cs.mode));
    PreflightChecks[5].Set($"{cs.alt:0.0} {AltUnit}", altMeters < 5);
  }

  [RelayCommand]
  private async Task EditPreflight() {
    var top = (Avalonia.Application.Current?.ApplicationLifetime
               as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
    if (top == null) {
      return;
    }
    var current = string.Join(
        Environment.NewLine,
        PreflightChecks.Skip(_autoCheckCount).Select(c => c.Name));
    var box = new Avalonia.Controls.TextBox {
      Text = current,
      AcceptsReturn = true,
      MinWidth = 360,
      MinHeight = 180,
    };
    var ok = new Avalonia.Controls.Button {
      Content = "Save",
      HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
    };
    var dlg = new Avalonia.Controls.Window {
      Title = "Edit Checklist Items",
      Width = 400,
      Height = 280,
      WindowStartupLocation = Avalonia.Controls.WindowStartupLocation.CenterOwner,
      Content = new Avalonia.Controls.StackPanel {
        Margin = new Avalonia.Thickness(10),
        Spacing = 8,
        Children = {
          new Avalonia.Controls.TextBlock { Text = "One checklist item per line:" },
          box,
          ok,
        },
      },
    };
    ok.Click += (_, _) => dlg.Close(box.Text);
    var result = await dlg.ShowDialog<string?>(top);
    if (result == null) {
      return;
    }
    for (int i = PreflightChecks.Count - 1; i >= _autoCheckCount; i--) {
      PreflightChecks.RemoveAt(i);
    }
    foreach (var line in result.Split('\n')) {
      var name = line.Trim();
      if (name.Length > 0) {
        PreflightChecks.Add(new CheckItem(name, manual: true));
      }
    }
  }

  public ObservableCollection<object> ServoRelayItems { get; } = new();

  public ObservableCollection<AuxRow> AuxOptions { get; } = new();

  [RelayCommand]
  [Obsolete]
  private async Task SetServoChannel(string spec) {
    if (!Connected || spec == null) {
      return;
    }
    var parts = spec.Split(':');
    if (parts.Length != 2 || !int.TryParse(parts[0], out int ch)) {
      return;
    }
    var chan = ServoRelayItems.OfType<ServoChannel>().FirstOrDefault(s => s.Number == ch);
    int min = chan?.Min ?? 1100;
    int max = chan?.Max ?? 1900;
    int pwm = parts[1] switch {
      "low" => min,
      "high" => max,
      "toggle" => (chan?.Toggled ?? false) ? min : max,
      _ => (min + max) / 2,
    };
    if (parts[1] == "toggle" && chan != null) {
      chan.Toggled = !chan.Toggled;
    }
    try {
      await AppState.RunMavCommandAsync(() =>
          _comPort.doCommand(_comPort.MAV.sysid, _comPort.MAV.compid, MAVLink.MAV_CMD.DO_SET_SERVO,
              ch, pwm, 0, 0, 0, 0, 0));
      Log($"Servo {ch} -> {pwm}");
    } catch (Exception ex) {
      Log($"Servo {ch} failed: {ex.Message}");
    }
  }

  [ObservableProperty]
  private string _scriptStatus = "No Script Running";

  [ObservableProperty]
  private string _selectedScript = "None";

  [ObservableProperty]
  private bool _redirectOutput = true;

  [ObservableProperty]
  private bool _scriptSelected;

  [ObservableProperty]
  private string _scriptEditorText = "";

  [ObservableProperty]
  private string _scriptOutput = "";

  private string? _selectedScriptPath;

  private void OnLuaOutput(string text) {
    Dispatcher.UIThread.Post(() => {
      string next = ScriptOutput + text + "\n";
      const int maxLen = 32 * 1024;
      if (next.Length > maxLen) {
        next = next.Substring(next.Length - maxLen);
      }
      ScriptOutput = next;
      if (!_lua.IsRunning) {
        ScriptStatus = "No Script Running";
      }
    });
  }

  [RelayCommand]
  private async Task SelectScript() {
    var top = (Avalonia.Application.Current?.ApplicationLifetime
               as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
    if (top == null) {
      return;
    }
    var files = await top.StorageProvider.OpenFilePickerAsync(
        new Avalonia.Platform.Storage.FilePickerOpenOptions {
          Title = "Select Lua script",
          AllowMultiple = false,
          FileTypeFilter = new[] {
            new Avalonia.Platform.Storage.FilePickerFileType("Lua script") { Patterns = new[] { "*.lua" } },
          },
        });
    if (files.Count > 0) {
      _selectedScriptPath = files[0].TryGetLocalPath();
      SelectedScript = files[0].Name;
      ScriptSelected = true;
      ScriptStatus = "Selected " + files[0].Name;
    }
  }

  [RelayCommand]
  private async Task RunScript() {
    if (_lua.IsRunning) {
      ScriptStatus = "Script already running";
      return;
    }
    ScriptOutput = "";
    ScriptStatus = "Running";
    var code = ScriptEditorText;
    if (!string.IsNullOrWhiteSpace(code)) {
      await _lua.RunAsync(code);
    } else if (_selectedScriptPath != null) {
      await _lua.RunFileAsync(_selectedScriptPath);
    } else {
      ScriptStatus = "No script selected";
    }
  }

  [RelayCommand]
  private void AbortScript() {
    _lua.Abort();
    ScriptStatus = "Aborting…";
  }

  [RelayCommand]
  private void EditScript() {
    if (_selectedScriptPath != null && System.IO.File.Exists(_selectedScriptPath)) {
      ScriptEditorText = System.IO.File.ReadAllText(_selectedScriptPath);
      ScriptStatus = "Editing " + SelectedScript;
    } else {
      ScriptStatus = "No script file to edit";
    }
  }

  private static async Task<string?> PickFileAsync(string title, string ext, string desc) {
    var top = (Avalonia.Application.Current?.ApplicationLifetime
               as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
    if (top == null) {
      return null;
    }
    var files = await top.StorageProvider.OpenFilePickerAsync(
        new Avalonia.Platform.Storage.FilePickerOpenOptions {
          Title = title,
          AllowMultiple = false,
          FileTypeFilter = new[] {
            new Avalonia.Platform.Storage.FilePickerFileType(desc) { Patterns = new[] { ext } },
          },
        });
    return files.Count > 0 ? files[0].TryGetLocalPath() : null;
  }

  private static async Task<string?> PickSaveAsync(string title, string ext) {
    var top = (Avalonia.Application.Current?.ApplicationLifetime
               as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
    if (top == null) {
      return null;
    }
    var file = await top.StorageProvider.SaveFilePickerAsync(
        new Avalonia.Platform.Storage.FilePickerSaveOptions {
          Title = title,
          DefaultExtension = ext,
        });
    return file?.TryGetLocalPath();
  }

  private string? _tlogPath;

  [ObservableProperty]
  private double _tlogProgress;

  [ObservableProperty]
  private string _tlogPositionText = "0.00 %";

  [ObservableProperty]
  private string _playbackSpeedText = "x 1.0";

  [ObservableProperty]
  private bool _tlogPlaying;

  private bool _seekFromUi = true;

  [RelayCommand]
  private async Task LoadTlog() {
    var path = await PickFileAsync("Open telemetry log", "*.tlog", "Telemetry log");
    if (path == null) {
      return;
    }
    try {
      await Task.Run(() => _tlog.Open(path));
      _tlogPath = path;
      LogStatus = $"Loaded {System.IO.Path.GetFileName(path)} ({_tlog.Duration:hh\\:mm\\:ss}).";
    } catch (Exception ex) {
      LogStatus = "Open failed: " + ex.Message;
    }
  }

  [RelayCommand]
  private void PlayPauseTlog() {
    if (!_tlog.IsOpen) {
      LogStatus = "Load a telemetry log first.";
      return;
    }
    if (_tlog.IsPlaying) {
      _tlog.Pause();
      TlogPlaying = false;
    } else {
      _tlog.Play();
      TlogPlaying = true;
    }
  }

  [RelayCommand]
  private void SetTlogSpeed(string factor) {
    if (double.TryParse(factor, System.Globalization.NumberStyles.Any,
            System.Globalization.CultureInfo.InvariantCulture, out var s)) {
      _tlog.Speed = s;
      PlaybackSpeedText = $"x {_tlog.Speed:0.0##}";
    }
  }

  partial void OnTlogProgressChanged(double value) {
    if (_seekFromUi && _tlog.IsOpen) {
      _tlog.Seek(value / 100.0);
    }
  }

  private void OnTlogProgress(double fraction) {
    Dispatcher.UIThread.Post(() => {
      _seekFromUi = false;
      TlogProgress = fraction * 100.0;
      _seekFromUi = true;
      TlogPositionText = $"{fraction * 100.0:0.00} %";
      if (fraction >= 1.0) {
        TlogPlaying = false;
      }
    });
  }

  private void OnTlogPacket(MAVLink.MAVLinkMessage msg) {
    var cs = _comPort.MAV?.cs;
    if (cs == null) {
      return;
    }
    switch (msg.msgid) {
      case (uint)MAVLink.MAVLINK_MSG_ID.GLOBAL_POSITION_INT
          when msg.data is MAVLink.mavlink_global_position_int_t gpi:
        if (gpi.lat != 0 || gpi.lon != 0) {
          cs.lat = gpi.lat / 1e7;
          cs.lng = gpi.lon / 1e7;
        }
        cs.alt = gpi.alt / 1000.0f;
        break;
      case (uint)MAVLink.MAVLINK_MSG_ID.ATTITUDE
          when msg.data is MAVLink.mavlink_attitude_t att:
        cs.roll = att.roll * 180f / (float)Math.PI;
        cs.pitch = att.pitch * 180f / (float)Math.PI;
        cs.yaw = att.yaw * 180f / (float)Math.PI;
        break;
      case (uint)MAVLink.MAVLINK_MSG_ID.VFR_HUD
          when msg.data is MAVLink.mavlink_vfr_hud_t hud:
        cs.groundspeed = hud.groundspeed;
        cs.airspeed = hud.airspeed;
        break;
    }
  }

  [RelayCommand]
  private async Task TlogToKml() {
    if (_tlogPath == null) {
      LogStatus = "Load a telemetry log first.";
      return;
    }
    var outPath = await PickSaveAsync("Save KML", "kml");
    if (outPath == null) {
      return;
    }
    try {
      await Task.Run(() => TlogPlayer.ExportKml(_tlogPath, outPath));
      LogStatus = "Wrote " + System.IO.Path.GetFileName(outPath);
    } catch (Exception ex) {
      LogStatus = "Export failed: " + ex.Message;
    }
  }

  private string? _binPath;

  [RelayCommand]
  private async Task ReviewLog() {
    var path = await PickFileAsync("Open dataflash log", "*.bin", "DataFlash log");
    if (path == null) {
      return;
    }
    _binPath = path;
    try {
      await Views.LogBrowseWindow.OpenWith(path);
      LogStatus = $"Opened {System.IO.Path.GetFileName(path)} in Log Browser.";
    } catch (Exception ex) {
      LogStatus = "Open failed: " + ex.Message;
    }
  }

  private async Task<string?> EnsureBinAsync() {
    if (_binPath != null) {
      return _binPath;
    }
    _binPath = await PickFileAsync("Open dataflash log", "*.bin", "DataFlash log");
    return _binPath;
  }

  [RelayCommand]
  private async Task CreateKmlGpx() {
    var bin = await EnsureBinAsync();
    if (bin == null) {
      return;
    }
    try {
      await Task.Run(() => {
        var baseName = System.IO.Path.ChangeExtension(bin, null);
        DataFlashLog.ExportKml(bin, baseName + ".kml");
        DataFlashLog.ExportGpx(bin, baseName + ".gpx");
      });
      LogStatus = "Wrote KML + GPX next to the log.";
    } catch (Exception ex) {
      LogStatus = "Export failed: " + ex.Message;
    }
  }

  [RelayCommand]
  private async Task ConvertBinToLog() {
    var bin = await EnsureBinAsync();
    if (bin == null) {
      return;
    }
    var outPath = await PickSaveAsync("Save text log", "log");
    if (outPath == null) {
      return;
    }
    try {
      await Task.Run(() => DataFlashLog.ConvertBinToLog(bin, outPath));
      LogStatus = "Wrote " + System.IO.Path.GetFileName(outPath);
    } catch (Exception ex) {
      LogStatus = "Convert failed: " + ex.Message;
    }
  }

  [RelayCommand]
  private async Task CreateMatlab() {
    var bin = await EnsureBinAsync();
    if (bin == null) {
      return;
    }
    try {
      await Task.Run(() => DataFlashLog.ExportMatlab(bin, s => Dispatcher.UIThread.Post(() => LogStatus = s)));
      LogStatus = "Matlab export complete.";
    } catch (Exception ex) {
      LogStatus = "Matlab export failed: " + ex.Message;
    }
  }

  [RelayCommand]
  private async Task AutoAnalysis() {
    var bin = await EnsureBinAsync();
    if (bin == null) {
      return;
    }
    LogStatus = "Analyzing…";
    try {
      var summary = await Task.Run(() =>
          Services.LogAnalyzer.Format(Services.LogAnalyzer.Analyze(bin)));
      LogStatus = summary;
    } catch (Exception ex) {
      LogStatus = "Analysis failed: " + ex.Message;
    }
  }

  [RelayCommand]
  private async Task GeoReferenceImages() {

    LogStatus = "Geo Reference: matching images to GPS by EXIF timestamp...";
    await Views.GeoRefWindow.OpenWith();
  }

  [ObservableProperty]
  private double _tilt;

  [ObservableProperty]
  private double _pan;

  [ObservableProperty]
  private double _roll2;

  private long _lastMountSend;

  [Obsolete]
  partial void OnTiltChanged(double value) => NudgeMount();

  [Obsolete]
  partial void OnPanChanged(double value) => NudgeMount();

  [Obsolete]
  partial void OnRoll2Changed(double value) => NudgeMount();

  [Obsolete]
  private void NudgeMount() {
    if (_suppressMountNudge || !Connected) {
      return;
    }
    long now = Environment.TickCount64;
    if (now - _lastMountSend < 100) {
      return;
    }
    _lastMountSend = now;
    _ = PointMount();
  }

  [RelayCommand]
  [Obsolete]
  private async Task PointMount() {
    if (!Connected) {
      return;
    }
    double t = Tilt, p = Pan, r = Roll2;
    try {
      await Task.Run(() => _comPort.setMountControl(t, r, p, false));
      Log($"Mount tilt {t} pan {p} roll {r}");
    } catch (Exception ex) {
      Log($"Mount command failed: {ex.Message}");
    }
  }

  [RelayCommand]
  [Obsolete]
  private async Task ResetPosition() {
    _suppressMountNudge = true;
    try {
      Tilt = 0;
      Pan = 0;
      Roll2 = 0;
    } finally {
      _suppressMountNudge = false;
    }
    if (!Connected) {
      return;
    }

    try {
      await Task.Run(() => _comPort.setMountControl(0, 0, 0, false));
      Log("Mount reset to neutral");
    } catch (Exception ex) {
      Log($"Mount reset failed: {ex.Message}");
    }
  }

  [ObservableProperty]
  private string _logStatus = "";

  [RelayCommand]
  [Obsolete]
  private void DownloadDataflashLog() {
    if (!Connected) {
      LogStatus = "Not connected.";
      return;
    }
    var owner = (Avalonia.Application.Current?.ApplicationLifetime
                 as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
    var win = new Views.LogDownloadWindow();
    if (owner != null) {
      win.Show(owner);
    } else {
      win.Show();
    }
    LogStatus = "Opened DataFlash Log Download window.";
  }

  private bool Connected => _comPort.BaseStream?.IsOpen == true;

  [RelayCommand]
  [Obsolete]
  private async Task ToggleArm() {
    if (!Connected) {
      Log("Not connected.");
      return;
    }
    bool target = !Armed;
    if (!target) {
      var cs = _comPort.MAV?.cs;
      float altM = CurrentState.multiplieralt > 0 ? CurrentState.multiplieralt : 1f;
      float spdM = CurrentState.multiplierspeed > 0 ? CurrentState.multiplierspeed : 1f;
      bool airborne = cs != null
          && ((double.IsFinite(cs.alt) && cs.alt / altM > 2.0)
              || (double.IsFinite(cs.groundspeed) && cs.groundspeed / spdM > 2.0)
              || (double.IsFinite(cs.airspeed) && cs.airspeed / spdM > 4.0));
      bool confirm = await Services.Dialogs.Confirm(
          airborne ? "Confirm In-Flight Disarm" : "Confirm Disarm",
          airborne
              ? "WARNING: Vehicle appears to be AIRBORNE. Disarming may cut motor power! Disarm anyway?"
              : "Disarm the vehicle now?");
      if (!confirm) {
        return;
      }
    }
    try {
      bool ok = await AppState.RunMavCommandAsync(() => _comPort.doARM(target, false));
      Log($"{(target ? "Arm" : "Disarm")}: {(ok ? "ok" : "rejected")}");
    } catch (Exception ex) {
      Log($"{(target ? "Arm" : "Disarm")} failed: {ex.Message}");
    }
  }

  [RelayCommand]
  [Obsolete]
  private async Task SetMode() {
    if (!Connected) {
      Log("Not connected.");
      return;
    }
    var m = SelectedMode;
    if (_comPort.MAV?.cs?.failsafe == true) {
      bool proceed = await Services.Dialogs.Confirm(
          "Vehicle in Failsafe",
          $"The vehicle is currently in FAILSAFE. Still change flight mode to {m}?");
      if (!proceed) {
        return;
      }
    }
    try {
      await AppState.RunMavCommandAsync(() => _comPort.setMode(m));
      Log($"Set mode {m}");
    } catch (Exception ex) {
      Log($"Set mode {m} failed: {ex.Message}");
    }
  }

  private string ResolveModeName(string target) =>
      Modes.FirstOrDefault(m => string.Equals(m, target, StringComparison.OrdinalIgnoreCase)) ?? target;

  [RelayCommand]
  [Obsolete]
  private Task QuickAuto() {
    SelectedMode = ResolveModeName("AUTO");
    return SetMode();
  }

  [RelayCommand]
  [Obsolete]
  private Task QuickLoiter() {
    SelectedMode = ResolveModeName("LOITER");
    return SetMode();
  }

  [RelayCommand]
  [Obsolete]
  private Task QuickRtl() {
    SelectedMode = ResolveModeName("RTL");
    return SetMode();
  }

  public ObservableCollection<string> Actions { get; } =
      new()
      {
            "Loiter_Unlim",
            "Return_To_Launch",
            "Preflight_Calibration",
            "Mission_Start",
            "Preflight_Reboot_Shutdown",
            "Trigger_Camera",
            "Battery_Reset",
            "Toggle_Safety_Switch",
            "Do_Parachute",
            "Engine_Start",
            "Engine_Stop",
            "Terminate_Flight",
      };

  [ObservableProperty]
  private string _selectedAction = "Return_To_Launch";

  public ObservableCollection<int> WpNumbers { get; } =
      new(System.Linq.Enumerable.Range(0, 31));

  [ObservableProperty]
  private int _setWpIndex;

  [ObservableProperty]
  private double _homeAlt;

  [ObservableProperty]
  private double _changeSpeedValue;

  [ObservableProperty]
  private double _changeAltValue = 100;

  [ObservableProperty]
  private double _loiterRadValue;

  [RelayCommand]
  [Obsolete]
  private async Task ChangeSpeed() {
    if (!Connected) {
      Log("Not connected.");
      return;
    }
    double v = ChangeSpeedValue;
    float mult = MissionPlanner.CurrentState.multiplierspeed > 0
        ? MissionPlanner.CurrentState.multiplierspeed
        : 1f;
    float speedMs = (float)(v / mult);
    try {
      bool ok = await AppState.RunMavCommandAsync(() =>
          _comPort.doCommand(_comPort.MAV.sysid, _comPort.MAV.compid, MAVLink.MAV_CMD.DO_CHANGE_SPEED,
              0, speedMs, 0, 0, 0, 0, 0));
      Log(ok ? $"Change speed {v} ({speedMs:0.1} m/s)" : $"Change speed {v} rejected");
    } catch (Exception ex) {
      Log($"Change speed failed: {ex.Message}");
    }
  }

  [RelayCommand]
  [Obsolete]
  private async Task ChangeAlt() {
    if (!Connected) {
      Log("Not connected.");
      return;
    }
    int newalt = (int)ChangeAltValue;
    try {
      float mult = MissionPlanner.CurrentState.multiplieralt > 0
          ? MissionPlanner.CurrentState.multiplieralt
          : 1f;
      await AppState.RunMavCommandAsync(() =>
          _comPort.setNewWPAlt(new MissionPlanner.Utilities.Locationwp {
            alt = newalt / mult,
          }));
      Log($"Change alt {newalt} {AltUnit}");
    } catch (Exception ex) {
      Log($"Change alt failed: {ex.Message}");
    }
  }

  [RelayCommand]
  [Obsolete]
  private async Task SetLoiterRad() {
    if (!Connected) {
      Log("Not connected.");
      return;
    }
    int newrad = (int)LoiterRadValue;
    try {
      float mult = MissionPlanner.CurrentState.multiplierdist > 0
          ? MissionPlanner.CurrentState.multiplierdist
          : 1f;
      await AppState.RunMavCommandAsync(() =>
          _comPort.setParam(new[] { "LOITER_RAD", "WP_LOITER_RAD" },
              newrad / mult));
      Log($"Set loiter rad {newrad} {DistanceUnit}");
    } catch (Exception ex) {
      Log($"Set loiter rad failed: {ex.Message}");
    }
  }

  public ObservableCollection<string> MountModes { get; } =
      new() { "Retract", "Neutral", "MavLink Targeting", "RC Targeting", "GPS Point" };

  [ObservableProperty]
  private string _selectedMountMode = "Retract";

  [RelayCommand]
  [Obsolete]
  private async Task SetMount() {
    if (!Connected) {
      Log("Not connected.");
      return;
    }
    int mode = MountModes.IndexOf(SelectedMountMode);
    try {
      await AppState.RunMavCommandAsync(() =>
          _comPort.doCommand(_comPort.MAV.sysid, _comPort.MAV.compid, MAVLink.MAV_CMD.DO_MOUNT_CONFIGURE,
              mode, 0, 0, 0, 0, 0, 0));
      Log($"Set mount mode {SelectedMountMode}");
    } catch (Exception ex) {
      Log($"Set mount failed: {ex.Message}");
    }
  }

  [RelayCommand]
  [Obsolete]
  private async Task RestartMission() {
    if (!Connected) {
      Log("Not connected.");
      return;
    }
    try {
      await AppState.RunMavCommandAsync(() => {
        _comPort.setWPCurrent(_comPort.MAV.sysid, _comPort.MAV.compid, 0);
        _comPort.doCommand(_comPort.MAV.sysid, _comPort.MAV.compid, MAVLink.MAV_CMD.MISSION_START,
            0, 0, 0, 0, 0, 0, 0);
      });
      Log("Restart mission");
    } catch (Exception ex) {
      Log($"Restart mission failed: {ex.Message}");
    }
  }

  [RelayCommand]
  [Obsolete]
  private async Task ResumeMission() {
    if (!Connected) {
      Log("Not connected.");
      return;
    }
    if (!await Services.Dialogs.MessageShowAgain("Resume Mission",
        "Warning: this will reprogram your mission, arm and issue a takeoff command (copter).",
        "resumemission")) {
      return;
    }
    var cs = _comPort.MAV.cs;
    int last = cs.lastautowp == -1 ? 1 : cs.lastautowp;
    var s = await Services.Dialogs.InputBox("Resume at", "Resume mission at waypoint #", last.ToString());
    if (!int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int lastwpno)
        || lastwpno < 1) {
      return;
    }
    Log("Resuming mission…");
    try {
      float altMult = CurrentState.multiplieralt > 0 ? CurrentState.multiplieralt : 1f;
      await AppState.RunMavCommandAsync(() => {
        var lastwpdata = _comPort.getWP((ushort)lastwpno);
        var cmds = new System.Collections.Generic.List<MissionPlanner.Utilities.Locationwp>();
        var wpcount = _comPort.getWPCount();
        for (ushort a = 0; a < wpcount; a++) {
          var wp = _comPort.getWP(a);
          if (a < lastwpno && a != 0) {
            if (wp.id != (ushort)MAVLink.MAV_CMD.TAKEOFF && wp.id < (ushort)MAVLink.MAV_CMD.LAST) {
              continue;
            }
            if (wp.id > (ushort)MAVLink.MAV_CMD.DO_LAST) {
              continue;
            }
          }
          cmds.Add(wp);
        }
        ushort wpno = 0;
        _comPort.setWPTotal((ushort)cmds.Count);
        foreach (var loc in cmds) {
          if (_comPort.setWP(loc, wpno, (MAVLink.MAV_FRAME)loc.frame)
              != MAVLink.MAV_MISSION_RESULT.MAV_MISSION_ACCEPTED) {
            return;
          }
          wpno++;
        }
        _comPort.setWPACK();
        _comPort.setWPCurrent(_comPort.MAV.sysid, _comPort.MAV.compid, 1);

        if (cs.firmware == MissionPlanner.ArduPilot.Firmwares.ArduCopter2) {
          if (!SpinUntil(() => {
            if (!Connected) {
              return true;
            }
            _comPort.setMode("GUIDED");
            return string.Equals(cs.mode, "Guided", StringComparison.OrdinalIgnoreCase);
          })) {
            return;
          }
          if (!Connected || !SpinUntil(() => {
            if (!Connected) {
              return true;
            }
            _comPort.doARM(true);
            return cs.armed;
          })) {
            return;
          }
          if (!Connected || !SpinUntil(() => {
            if (!Connected) {
              return true;
            }
            _comPort.doCommand(_comPort.MAV.sysid, _comPort.MAV.compid, MAVLink.MAV_CMD.TAKEOFF,
                0, 0, 0, 0, 0, 0, lastwpdata.alt);
            return double.IsFinite(cs.alt) && (cs.alt / altMult) >= lastwpdata.alt - 2;
          })) {
            return;
          }
        }
        if (Connected) {
          _comPort.setMode("AUTO");
        }
      });
      Log("Resume mission complete");
    } catch (Exception ex) {
      Log($"Resume mission failed: {ex.Message}");
    }
  }

  private static bool SpinUntil(Func<bool> tryStep) {
    for (int i = 0; i < 30; i++) {
      if (tryStep()) {
        return true;
      }
      System.Threading.Thread.Sleep(1000);
    }
    return false;
  }

  [RelayCommand]
  private void RawSensorView() {
    var top = (Avalonia.Application.Current?.ApplicationLifetime
               as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
    var win = new Views.RawSensorWindow();
    if (top != null) {
      win.Show(top);
    } else {
      win.Show();
    }
  }

  [RelayCommand]
  private void Joystick() => Log("Joystick mapping is under Setup > Joystick.");

  [RelayCommand]
  private async Task ShowMessage() {
    if (!Connected) {
      return;
    }
    var txt = await Services.Dialogs.InputBox("Enter Message", "Enter Message to be logged");
    if (string.IsNullOrEmpty(txt)) {
      return;
    }
    try {
      await Task.Run(() => _comPort.send_text(5, txt));
    } catch {
      await Services.Dialogs.Alert("Error", "No response from vehicle.");
    }
  }

  [ObservableProperty]
  private bool _autoPan;

  public event System.Action? TrackClearRequested;

  [RelayCommand]
  private void ClearTrack() {
    TrackClearRequested?.Invoke();
    Log("Track cleared.");
  }

  [ObservableProperty]
  private double _cursorLat;

  [ObservableProperty]
  private double _cursorLng;

  public const double TuningWindowSeconds = 30.0;

  [ObservableProperty]
  private bool _tuning;

  private readonly System.Collections.Generic.HashSet<string> _tuningFields = new();
  private long _tuningStart = Environment.TickCount64;

  public event Action<double, System.Collections.Generic.IReadOnlyDictionary<string, double>>? TuningSampled;

  public event Action? TuningFieldsChanged;

  private void InitTuningFields() {
    foreach (var f in new[] { "roll", "pitch", "nav_roll", "nav_pitch" }) {
      if (_statusProps.Any(p => p.Name == f)) {
        _tuningFields.Add(f);
      }
    }
  }

  partial void OnTuningChanged(bool value) {
    if (value) {
      _tuningStart = Environment.TickCount64;
    }
  }

  public System.Collections.Generic.List<(string name, string desc)> TuningFieldList() => QuickFieldList();

  public bool IsTuningField(string name) => _tuningFields.Contains(name);

  public void SetTuningFields(System.Collections.Generic.IEnumerable<string> names) {
    _tuningFields.Clear();
    foreach (var n in names) {
      _tuningFields.Add(n);
    }
    _tuningStart = Environment.TickCount64;
    TuningFieldsChanged?.Invoke();
  }

  private void SampleTuning(MissionPlanner.CurrentState cs) {
    if (!Tuning || _tuningFields.Count == 0 || TuningSampled == null) {
      return;
    }
    double t = (Environment.TickCount64 - _tuningStart) / 1000.0;
    var sample = new System.Collections.Generic.Dictionary<string, double>();
    foreach (var name in _tuningFields) {
      if (!_statusPropMap.TryGetValue(name, out var pi)) {
        continue;
      }
      try {
        if (pi.GetValue(cs) is IConvertible c) {
          double v = Convert.ToDouble(c, CultureInfo.InvariantCulture);
          if (double.IsFinite(v)) {
            sample[name] = v;
          }
        }
      } catch {
      }
    }
    if (sample.Count > 0) {
      TuningSampled.Invoke(t, sample);
    }
  }

  private byte Sysid => _comPort.MAV.sysid;
  private byte Compid => _comPort.MAV.compid;

  private static byte FrameByte(string frame) => frame switch {
    "Absolute" => (byte)MAVLink.MAV_FRAME.GLOBAL,
    "Terrain" => (byte)MAVLink.MAV_FRAME.GLOBAL_TERRAIN_ALT,
    _ => (byte)MAVLink.MAV_FRAME.GLOBAL_RELATIVE_ALT,
  };

  [Obsolete]
  private async Task GuidedGoto(double lat, double lng, double alt, string frame) {
    float mult = MissionPlanner.CurrentState.multiplieralt > 0
        ? MissionPlanner.CurrentState.multiplieralt
        : 1f;
    float altM = (float)(alt / mult);
    var wp = new MissionPlanner.Utilities.Locationwp {
      id = (ushort)MAVLink.MAV_CMD.WAYPOINT,
      lat = lat,
      lng = lng,
      alt = altM,
      frame = FrameByte(frame),
    };
    try {
      await AppState.RunMavCommandAsync(() => _comPort.setGuidedModeWP(wp));
      GuidedTargetUpdated?.Invoke(lat, lng);
      Log($"Fly to {lat:0.000000},{lng:0.000000} @ {alt} {MissionPlanner.CurrentState.AltUnit} ({frame})");
    } catch (Exception ex) {
      Log($"Fly to failed: {ex.Message}");
    }
  }

  [Obsolete]
  public async Task FlyToHere(double lat, double lng) {
    if (!Connected) {
      return;
    }
    var r = await Services.Dialogs.AltInputBox("Fly To Here", 50, "Relative");
    if (r != null) {
      await GuidedGoto(lat, lng, r.Value.Alt, r.Value.Frame);
    }
  }

  [Obsolete]
  public async Task FlyToCoords() {
    if (!Connected) {
      return;
    }
    var s = await Services.Dialogs.InputBox("Fly To Coords", "Enter lat;lng;alt");
    var p = s?.Split(';');
    if (p is not { Length: >= 3 }
        || !double.TryParse(p[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var lat)
        || !double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var lng)
        || !double.TryParse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var alt)) {
      return;
    }
    await GuidedGoto(lat, lng, alt, "Relative");
  }

  [Obsolete]
  public async Task PointCameraHere(double lat, double lng) {
    if (!Connected) {
      return;
    }
    var s = await Services.Dialogs.InputBox("Point Camera Here", "Enter Target Alt (relative to home)", "0");
    if (!float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var alt)) {
      return;
    }
    float mult = MissionPlanner.CurrentState.multiplieralt > 0
        ? MissionPlanner.CurrentState.multiplieralt
        : 1f;
    try {
      await AppState.RunMavCommandAsync(() => _comPort.doCommandInt(Sysid, Compid, MAVLink.MAV_CMD.DO_SET_ROI,
          0, 0, 0, 0, (int)(lat * 1e7), (int)(lng * 1e7), alt / mult,
          frame: MAVLink.MAV_FRAME.GLOBAL_RELATIVE_ALT));
      Log($"Camera ROI -> {lat:0.000000},{lng:0.000000}");
    } catch (Exception ex) {
      Log($"Camera ROI failed: {ex.Message}");
    }
  }

  [Obsolete]
  public async Task TriggerCameraNow() {
    if (!Connected) {
      return;
    }
    try {
      await AppState.RunMavCommandAsync(() => _comPort.setDigicamControl(true));
      Log("Camera triggered");
    } catch (Exception ex) {
      Log($"Trigger camera failed: {ex.Message}");
    }
  }

  public async Task SetHomeHere(double lat, double lng) {
    if (!Connected) {
      return;
    }
    if (!await Services.Dialogs.Confirm("Set Home", "Set home to the clicked location?")) {
      return;
    }

    try {
      await AppState.RunMavCommandAsync(() => _comPort.doCommandInt(Sysid, Compid, MAVLink.MAV_CMD.DO_SET_HOME,
          0, 0, 0, 0, (int)(lat * 1e7), (int)(lng * 1e7), 0,
          frame: MAVLink.MAV_FRAME.GLOBAL));
      Log($"Home set -> {lat:0.000000},{lng:0.000000}");
    } catch (Exception ex) {
      Log($"Set home failed: {ex.Message}");
    }
  }

  [Obsolete]
  public async Task SetEkfOriginHere(double lat, double lng) {
    if (!Connected) {
      return;
    }
    try {
      var s = await Task.Run(() => MissionPlanner.Utilities.srtm.getAltitude(lat, lng));
      float alt = s.currenttype == MissionPlanner.Utilities.srtm.tiletype.valid
          ? (float)s.alt
          : _comPort.MAV.cs.altasl / CurrentState.multiplieralt;
      var go = new MAVLink.mavlink_set_gps_global_origin_t {
        latitude = (int)(lat * 1e7),
        longitude = (int)(lng * 1e7),
        altitude = (int)(alt * 1000),
        target_system = Sysid,
      };
      await AppState.RunMavCommandAsync(() => _comPort.sendPacket(go, Sysid, Compid));
      Log($"EKF origin set -> {lat:0.000000},{lng:0.000000}");
    } catch (Exception ex) {
      Log($"Set EKF origin failed: {ex.Message}");
    }
  }

  [Obsolete]
  public async Task TakeOffHere() {
    if (!Connected) {
      return;
    }
    var s = await Services.Dialogs.InputBox(
        "Takeoff", $"Enter Takeoff Alt ({MissionPlanner.CurrentState.AltUnit})", "5");
    if (!float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var alt) || alt <= 0) {
      return;
    }
    if (!await Services.Dialogs.Confirm(
        "Confirm Takeoff",
        $"Switch to GUIDED and command takeoff to {alt} {MissionPlanner.CurrentState.AltUnit}?")) {
      return;
    }
    float mult = MissionPlanner.CurrentState.multiplieralt > 0
        ? MissionPlanner.CurrentState.multiplieralt
        : 1f;
    try {
      await AppState.RunMavCommandAsync(() => {
        _comPort.setMode("GUIDED");
        _comPort.doCommand(Sysid, Compid, MAVLink.MAV_CMD.TAKEOFF, 0, 0, 0, 0, 0, 0, alt / mult);
      });
      Log($"Takeoff to {alt} {MissionPlanner.CurrentState.AltUnit}");
    } catch (Exception ex) {
      Log($"Takeoff failed: {ex.Message}");
    }
  }

  public async Task JumpToTag() {
    if (!Connected) {
      return;
    }
    var s = await Services.Dialogs.InputBox("Jump To Tag", "Tag Id (0-65535)");
    if (!ushort.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var tag)) {
      return;
    }
    try {
      await AppState.RunMavCommandAsync(() => _comPort.doCommand(Sysid, Compid, MAVLink.MAV_CMD.DO_JUMP_TAG,
          tag, 0, 0, 0, 0, 0, 0));
      Log($"Jump to tag {tag}");
    } catch (Exception ex) {
      Log($"Jump to tag failed: {ex.Message}");
    }
  }

  [RelayCommand]
  [Obsolete]
  private async Task DoAction() {
    if (!Connected) {
      Log("Not connected.");
      return;
    }
    var a = SelectedAction;
    if (a is "Terminate_Flight" or "Do_Parachute" or "Preflight_Reboot_Shutdown" or "Engine_Stop") {
      bool ok = await Services.Dialogs.Confirm("Confirm Action", $"Send '{a}' to vehicle?");
      if (!ok) {
        return;
      }
    }
    try {
      await AppState.RunMavCommandAsync(() => RunAction(a));
      Log($"Action {a} sent");
    } catch (Exception ex) {
      Log($"Action {a} failed: {ex.Message}");
    }
  }

  [Obsolete]
  private void RunAction(string a) {
    byte s = _comPort.MAV.sysid;
    byte c = _comPort.MAV.compid;
    switch (a) {
      case "Loiter_Unlim":
        _comPort.setMode("Loiter");
        break;
      case "Return_To_Launch":
        _comPort.setMode("RTL");
        break;
      case "Preflight_Calibration":
        _comPort.doCommand(s, c, MAVLink.MAV_CMD.PREFLIGHT_CALIBRATION, 1, 1, 0, 0, 0, 0, 0);
        break;
      case "Mission_Start":
        _comPort.doCommand(s, c, MAVLink.MAV_CMD.MISSION_START, 0, 0, 0, 0, 0, 0, 0);
        break;
      case "Preflight_Reboot_Shutdown":
        _comPort.doCommand(s, c, MAVLink.MAV_CMD.PREFLIGHT_REBOOT_SHUTDOWN, 1, 0, 0, 0, 0, 0, 0);
        break;
      case "Trigger_Camera":
        _comPort.doCommand(s, c, MAVLink.MAV_CMD.DO_DIGICAM_CONTROL, 0, 0, 0, 0, 1, 0, 0);
        break;
      case "Battery_Reset":
        _comPort.doCommand(s, c, MAVLink.MAV_CMD.BATTERY_RESET, 255, 100, 0, 0, 0, 0, 0);
        break;
      case "Toggle_Safety_Switch":
        _comPort.setMode(s, c, new MAVLink.mavlink_set_mode_t {
          base_mode = (byte)MAVLink.MAV_MODE_FLAG.SAFETY_ARMED,
          custom_mode = _comPort.MAV.cs.safetyactive ? 1u : 0u,
        }, 0);
        break;
      case "Do_Parachute":
        _comPort.doCommand(s, c, MAVLink.MAV_CMD.DO_PARACHUTE, 2, 0, 0, 0, 0, 0, 0);
        break;
      case "Engine_Start":
        _comPort.doCommand(s, c, MAVLink.MAV_CMD.DO_ENGINE_CONTROL, 1, 0, 0, 0, 0, 0, 0);
        break;
      case "Engine_Stop":
        _comPort.doCommand(s, c, MAVLink.MAV_CMD.DO_ENGINE_CONTROL, 0, 0, 0, 0, 0, 0, 0);
        break;
      case "Terminate_Flight":
        _comPort.doCommand(s, c, MAVLink.MAV_CMD.DO_FLIGHTTERMINATION, 1, 0, 0, 0, 0, 0, 0);
        break;
    }
  }

  [RelayCommand]
  private async Task SetWp() {
    if (!Connected) {
      Log("Not connected.");
      return;
    }
    ushort idx = (ushort)SetWpIndex;
    try {
      await AppState.RunMavCommandAsync(() => _comPort.setWPCurrent(_comPort.MAV.sysid, _comPort.MAV.compid, idx));
      Log($"Set current WP {idx}");
    } catch (Exception ex) {
      Log($"Set WP {idx} failed: {ex.Message}");
    }
  }

  [RelayCommand]
  private void SetHome() {
    if (!Connected) {
      Log("Not connected.");
      return;
    }
    var cs = _comPort.MAV.cs;
    cs.altoffsethome = cs.altoffsethome != 0 ? 0 : -(float)(cs.HomeAlt / CurrentState.multiplieralt);
    Log(cs.altoffsethome != 0 ? "Home-alt offset on" : "Home-alt offset off");
  }

  [RelayCommand]
  [Obsolete]
  private async Task AbortLand() {
    if (!Connected) {
      Log("Not connected.");
      return;
    }
    try {
      await AppState.RunMavCommandAsync(() =>
          _comPort.doCommand(_comPort.MAV.sysid, _comPort.MAV.compid, MAVLink.MAV_CMD.DO_GO_AROUND,
              0, 0, 0, 0, 0, 0, 0));
      Log("Abort landing (go-around) sent");
    } catch (Exception ex) {
      Log($"Abort landing failed: {ex.Message}");
    }
  }

  [ObservableProperty]
  private int _servoNumber = 1;

  [ObservableProperty]
  private int _servoPwm = 1500;

  private readonly bool[] _relayState = new bool[16];

  [RelayCommand]
  [Obsolete]
  private async Task SetServo() {
    if (!Connected) {
      Log("Not connected.");
      return;
    }
    int n = ServoNumber;
    int pwm = ServoPwm;
    try {
      await AppState.RunMavCommandAsync(() =>
          _comPort.doCommand(_comPort.MAV.sysid, _comPort.MAV.compid, MAVLink.MAV_CMD.DO_SET_SERVO,
              n, pwm, 0, 0, 0, 0, 0));
      Log($"Servo {n} -> {pwm} us");
    } catch (Exception ex) {
      Log($"Set servo {n} failed: {ex.Message}");
    }
  }

  [RelayCommand]
  [Obsolete]
  private async Task SetRelay(string spec) {
    if (!Connected || spec == null) {
      return;
    }
    var parts = spec.Split(':');
    if (parts.Length != 2 || !int.TryParse(parts[0], out int idx)
        || idx < 0 || idx >= _relayState.Length) {
      return;
    }
    bool on = parts[1] switch {
      "low" => false,
      "high" => true,
      _ => !_relayState[idx],
    };
    _relayState[idx] = on;
    try {
      await AppState.RunMavCommandAsync(() =>
          _comPort.doCommand(_comPort.MAV.sysid, _comPort.MAV.compid, MAVLink.MAV_CMD.DO_SET_RELAY,
              idx, on ? 1 : 0, 0, 0, 0, 0, 0));
      Log($"Relay {idx} {(on ? "ON" : "OFF")}");
    } catch (Exception ex) {
      Log($"Relay {idx} failed: {ex.Message}");
    }
  }

  [ObservableProperty]
  private double _gimbalPitch;

  [ObservableProperty]
  private double _gimbalYaw;

  [RelayCommand]
  [Obsolete]
  private async Task PointGimbal() {
    if (!Connected) {
      Log("Not connected.");
      return;
    }
    double pitch = GimbalPitch;
    double yaw = GimbalYaw;
    try {
      await AppState.RunMavCommandAsync(() =>
          _comPort.doCommand(_comPort.MAV.sysid, _comPort.MAV.compid, MAVLink.MAV_CMD.DO_MOUNT_CONTROL,
              (float)pitch, 0, (float)yaw, 0, 0, 0, 2));
      Log($"Gimbal pitch {pitch} yaw {yaw}");
    } catch (Exception ex) {
      Log($"Gimbal control failed: {ex.Message}");
    }
  }

  [RelayCommand]
  [Obsolete]
  private async Task TriggerCamera() {
    if (!Connected) {
      Log("Not connected.");
      return;
    }
    try {
      await AppState.RunMavCommandAsync(() =>
          _comPort.doCommand(_comPort.MAV.sysid, _comPort.MAV.compid, MAVLink.MAV_CMD.DO_DIGICAM_CONTROL,
              0, 0, 0, 0, 1, 0, 0));
      Log("Camera trigger sent");
    } catch (Exception ex) {
      Log($"Camera trigger failed: {ex.Message}");
    }
  }

  private void Log(string m) {
    string entry = $"{DateTime.Now:HH:mm:ss}  [GCS] {m}";
    _gcsLogLines.Add(entry);
    if (_gcsLogLines.Count > 100) {
      _gcsLogLines.RemoveRange(0, _gcsLogLines.Count - 100);
    }
    string next = Messages + m + "\n";
    const int maxLen = 32 * 1024;
    if (next.Length > maxLen) {
      next = next.Substring(next.Length - maxLen);
    }
    Messages = next;
    if (m.Contains("failed", StringComparison.OrdinalIgnoreCase)
        || m.Contains("rejected", StringComparison.OrdinalIgnoreCase)
        || m.Contains("Not connected", StringComparison.OrdinalIgnoreCase)) {
      _gcsHudAlert = m;
      _gcsHudAlertUntilTick = Environment.TickCount64 + 5000;
      HudMessage = m;
    }
    RebuildStatusText();
  }

  private void RebuildStatusText() {
    if (_gcsLogLines.Count == 0) {
      StatusText = _vehicleMessagesText;
      return;
    }
    string gcsText = string.Join("\n", _gcsLogLines);
    StatusText = string.IsNullOrEmpty(_vehicleMessagesText)
        ? gcsText
        : _vehicleMessagesText + "\n" + gcsText;
  }

  [ObservableProperty]
  private bool _hudShowIcons = true;

  [ObservableProperty]
  private bool _hudRussian;

  [ObservableProperty]
  private int _hudBatteryCells;

  [ObservableProperty]
  private bool _hudGroundBrown;

  [ObservableProperty]
  private int _hudColumn;

  [ObservableProperty]
  private int _mapColumn = 2;

  [ObservableProperty]
  private double _navBearing;

  [ObservableProperty]
  private string _hudCustomText = "";

  [ObservableProperty]
  private bool _hudHeading = true;

  [ObservableProperty]
  private bool _hudSpeed = true;

  [ObservableProperty]
  private bool _hudAlt = true;

  [ObservableProperty]
  private bool _hudConnection = true;

  [ObservableProperty]
  private bool _hudXTrack = true;

  [ObservableProperty]
  private bool _hudRollPitch = true;

  [ObservableProperty]
  private bool _hudGps = true;

  [ObservableProperty]
  private bool _hudBattery = true;

  [ObservableProperty]
  private bool _hudBattery2 = true;

  [ObservableProperty]
  private bool _hudEkf = true;

  [ObservableProperty]
  private bool _hudVibe = true;

  [ObservableProperty]
  private bool _hudPrearm = true;

  [ObservableProperty]
  private bool _hudAoa = true;

  private readonly System.Collections.Generic.HashSet<string> _hudUserFields = new();

  [RelayCommand]
  private void ToggleHudIcons() => HudShowIcons = !HudShowIcons;

  [RelayCommand]
  private void ToggleRussianHud() => HudRussian = !HudRussian;

  [RelayCommand]
  private void SwapHudMap() => (HudColumn, MapColumn) = (MapColumn, HudColumn);

  private MissionPlannerAvalonia.Controls.VideoControl? _video;
  private Views.VideoPopupWindow? _videoWindow;

  private Views.VideoPopupWindow EnsureVideoWindow() {
    var top = (Avalonia.Application.Current?.ApplicationLifetime
               as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
    if (_videoWindow == null) {

      _video = new MissionPlannerAvalonia.Controls.VideoControl();
      _videoWindow = new Views.VideoPopupWindow(_video);
      _videoWindow.Closed += (_, _) => {
        var v = _video;
        _video = null;
        _videoWindow = null;
        v?.Dispose();
      };
      if (top != null) {
        _videoWindow.Show(top);
      } else {
        _videoWindow.Show();
      }
    } else {
      _videoWindow.Activate();
    }
    return _videoWindow;
  }

  private static async Task<string?> PromptTextAsync(string title, string label, string initial) {
    var top = (Avalonia.Application.Current?.ApplicationLifetime
               as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
    if (top == null) {
      return null;
    }
    var box = new Avalonia.Controls.TextBox { Text = initial, MinWidth = 360 };
    var ok = new Avalonia.Controls.Button {
      Content = "OK",
      HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
    };
    var dlg = new Avalonia.Controls.Window {
      Title = title,
      Width = 420,
      Height = 150,
      WindowStartupLocation = Avalonia.Controls.WindowStartupLocation.CenterOwner,
      Content = new Avalonia.Controls.StackPanel {
        Margin = new Avalonia.Thickness(10),
        Spacing = 8,
        Children = {
          new Avalonia.Controls.TextBlock { Text = label },
          box,
          ok,
        },
      },
    };
    ok.Click += (_, _) => dlg.Close(box.Text);
    return await dlg.ShowDialog<string?>(top);
  }

  [RelayCommand]
  private async Task SetVideoSource(string preset) {
    var win = EnsureVideoWindow();
    if (!win.Video.IsAvailable) {
      Log(win.Video.Status);
      win.UpdateStatus();
      return;
    }
    string initial = preset switch {
      "mjpeg" => "http://192.168.0.1:8080/?action=stream",
      "gstreamer" => "rtsp://192.168.144.25:8554/main.264",
      "herelink" => "rtsp://192.168.43.1:8554/fpv_stream",
      "camera" => "v4l2:///dev/video0",
      _ => "",
    };
    var mrl = await PromptTextAsync("Video source", "Stream URL / MRL:", initial);
    if (string.IsNullOrWhiteSpace(mrl)) {
      return;
    }
    win.Video.Play(mrl);
    win.UpdateStatus();
    Log(win.Video.Status);
  }

  [RelayCommand]
  private async Task RecordVideo() {
    var win = EnsureVideoWindow();
    var outPath = await PickSaveAsync("Record video to", "ts");
    if (outPath == null) {
      return;
    }
    win.Video.TryRecord(outPath);
    win.UpdateStatus();
    Log(win.Video.Status);
  }

  [RelayCommand]
  private void StopVideo() {
    if (_videoWindow == null) {
      return;
    }
    _videoWindow.Video.Stop();
    _videoWindow.UpdateStatus();
    Log(_videoWindow.Video.Status);
  }

  [RelayCommand]
  private void SetAspectRatio() =>
      Log("Set Aspect Ratio: VideoControl stretches to fit the popup; no fixed aspect override.");

  [RelayCommand]
  private async Task HudUserItems() {
    var top = (Avalonia.Application.Current?.ApplicationLifetime
               as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
    if (top == null) {
      return;
    }
    var panel = new Avalonia.Controls.WrapPanel {
      Orientation = Avalonia.Layout.Orientation.Vertical,
      MaxHeight = 520,
    };
    foreach (var p in _statusProps) {
      if (!IsNumber(p.PropertyType)) {
        continue;
      }
      var cb = new Avalonia.Controls.CheckBox {
        Content = p.Name,
        IsChecked = _hudUserFields.Contains(p.Name),
        Width = 180,
        FontSize = 11,
      };
      var name = p.Name;
      cb.IsCheckedChanged += (_, _) => {
        if (cb.IsChecked == true) {
          _hudUserFields.Add(name);
        } else {
          _hudUserFields.Remove(name);
        }
      };
      panel.Children.Add(cb);
    }
    var dlg = new Avalonia.Controls.Window {
      Title = "HUD User Items",
      Width = 900,
      Height = 600,
      WindowStartupLocation = Avalonia.Controls.WindowStartupLocation.CenterOwner,
      Content = new Avalonia.Controls.ScrollViewer {
        HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        Content = panel,
      },
    };
    await dlg.ShowDialog(top);
  }

  private static bool IsNumber(Type t) {
    t = Nullable.GetUnderlyingType(t) ?? t;
    return t == typeof(float) || t == typeof(double) || t == typeof(int) || t == typeof(uint)
        || t == typeof(short) || t == typeof(ushort) || t == typeof(long) || t == typeof(ulong)
        || t == typeof(byte) || t == typeof(sbyte) || t == typeof(decimal);
  }

  [RelayCommand]
  private async Task SetBatteryCells() {
    var top = (Avalonia.Application.Current?.ApplicationLifetime
               as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
    if (top == null) {
      return;
    }
    var box = new Avalonia.Controls.NumericUpDown {
      Minimum = 0,
      Maximum = 14,
      Value = HudBatteryCells,
      Width = 120,
    };
    var ok = new Avalonia.Controls.Button {
      Content = "OK",
      HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
    };
    var dlg = new Avalonia.Controls.Window {
      Title = "Battery Cell Count",
      Width = 220,
      Height = 140,
      WindowStartupLocation = Avalonia.Controls.WindowStartupLocation.CenterOwner,
      Content = new Avalonia.Controls.StackPanel {
        Margin = new Avalonia.Thickness(10),
        Spacing = 8,
        Children = {
          new Avalonia.Controls.TextBlock { Text = "Cells (0 = auto):" },
          box,
          ok,
        },
      },
    };
    ok.Click += (_, _) => dlg.Close(true);
    var res = await dlg.ShowDialog<bool>(top);
    if (res) {
      HudBatteryCells = (int)(box.Value ?? 0);
    }
  }

  [ObservableProperty]
  private int _squawk = 1200;

  [ObservableProperty]
  private string _flightId = "";

  [ObservableProperty]
  private bool _modeA;

  [ObservableProperty]
  private bool _modeC;

  [ObservableProperty]
  private bool _modeS;

  [ObservableProperty]
  private bool _modeEs;

  [ObservableProperty]
  private string _transponderStatus = "Not connected";

  private void SendTransponder(byte extraState) {
    if (!Connected) {
      TransponderStatus = "Not connected";
      return;
    }
    byte state = (byte)(extraState
        | (ModeA ? 16 : 0)
        | (ModeC ? 32 : 0)
        | (ModeS ? 64 : 0)
        | (ModeEs ? 128 : 0));
    var id = System.Text.Encoding.ASCII.GetBytes((FlightId ?? "").PadRight(8).Substring(0, 8));
    ushort squawk = (ushort)Math.Clamp(Squawk, 0, ushort.MaxValue);
    _ = Task.Run(() => {
      try {
        _comPort.uAvionixADSBControl(int.MaxValue, squawk, state, 0, id, 0);
      } catch {
      }
    });
  }

  [RelayCommand]
  private async Task ConnectTransponder() {
    if (!Connected) {
      TransponderStatus = "Not connected";
      return;
    }
    TransponderStatus = "Connecting…";
    try {
      await AppState.RunMavCommandAsync(() =>
          _comPort.doCommand(_comPort.MAV.sysid, _comPort.MAV.compid, MAVLink.MAV_CMD.SET_MESSAGE_INTERVAL,
              (float)MAVLink.MAVLINK_MSG_ID.UAVIONIX_ADSB_OUT_STATUS, 1000000.0f, 0, 0, 0, 0, 0));
      TransponderStatus = "Requested transponder status stream";
    } catch (Exception ex) {
      TransponderStatus = "Connect failed: " + ex.Message;
    }
  }

  [RelayCommand]
  private void TransponderStandby() {
    ModeA = ModeC = ModeS = ModeEs = false;
    SendTransponder(0);
    TransponderStatus = "STBY";
  }

  [RelayCommand]
  private void TransponderOn() {
    ModeA = true;
    ModeC = false;
    ModeS = true;
    ModeEs = true;
    SendTransponder(0);
    TransponderStatus = "ON";
  }

  [RelayCommand]
  private void TransponderAlt() {
    ModeA = ModeC = ModeS = ModeEs = true;
    SendTransponder(0);
    TransponderStatus = "ALT";
  }

  [RelayCommand]
  private void TransponderIdent() {
    SendTransponder(8);
    TransponderStatus = "IDENT";
  }

  partial void OnSquawkChanged(int value) => SendTransponder(0);

  public void Dispose() {
    if (_disposed) {
      return;
    }
    _disposed = true;
    _timer.Stop();
    AppState.PlannerSettingChanged -= OnPlannerSettingChanged;
    _tlog.Packet -= OnTlogPacket;
    _tlog.Progress -= OnTlogProgress;
    _lua.Output -= OnLuaOutput;
    _lua.Abort();
    try {
      _tlog.Close();
    } catch {
    }
    try {
      _video?.Dispose();
      _videoWindow?.Close();
    } catch {
    }
  }

}

public partial class QuickItem : ObservableObject {
  public QuickItem(string field, string color) {
    _field = field;
    Color = color;
    Brush = Avalonia.Media.Color.TryParse(color, out var parsed)
        ? new Avalonia.Media.SolidColorBrush(parsed)
        : Avalonia.Media.Brushes.White;
  }

  [ObservableProperty]
  private string _field;

  [ObservableProperty]
  private string _desc = "";

  [ObservableProperty]
  private double _number;

  public string Color { get; }

  public Avalonia.Media.IBrush Brush { get; }
}

public record AuxRow(int Channel, ParamField Field);

public class RelayChannel {
  public RelayChannel(int index) {
    Index = index;
  }

  public int Index { get; }
  public string Label => $"Relay {Index + 1}";
}

public partial class ServoOut : ObservableObject {
  public ServoOut(int number) {
    Number = number;
  }

  public int Number { get; }

  [ObservableProperty]
  private int _value;
}

public partial class StatusItem : ObservableObject {
  public StatusItem(string name) {
    Name = name;
  }

  public string Name { get; }

  [ObservableProperty]
  private string _value = "";
}

public partial class CheckItem : ObservableObject {
  public CheckItem(string name, bool manual = false) {
    Name = name;
    Manual = manual;
  }

  [ObservableProperty]
  private string _name;

  public bool Manual { get; }

  [ObservableProperty]
  private string _value = "";

  [ObservableProperty]
  private bool _ok;

  public void Set(string value, bool ok) {
    Value = value;
    Ok = ok;
  }
}

public partial class ServoChannel : ObservableObject {
  public ServoChannel(int number) {
    Number = number;
  }

  public int Number { get; }

  [ObservableProperty]
  private int _min = 1100;

  [ObservableProperty]
  private int _max = 1900;

  public bool Toggled { get; set; }
}
