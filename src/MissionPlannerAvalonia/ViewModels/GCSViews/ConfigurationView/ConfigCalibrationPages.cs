using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MissionPlanner;
using MissionPlanner.Utilities;
using MissionPlannerAvalonia.Services;

namespace MissionPlannerAvalonia.ViewModels.GCSViews.ConfigurationView;

public partial class ConfigAccelCalibrationViewModel : ViewModelBase, IBackstageLifecycle, IDisposable {
  private readonly MAVLinkInterface _comPort = AppState.comPort;
  private bool _inCalibrate;
  private bool _starting;
  private MAVLink.ACCELCAL_VEHICLE_POS _pos;
  private int _sub1 = -1;
  private int _sub2 = -1;

  public string Title => "Accelerometer Calibration";

  public string Instructions =>
      "Full calibration: press Calibrate Accel, then place the vehicle in each orientation as "
      + "prompted (level, on its LEFT side, on its RIGHT side, nose DOWN, nose UP, on its BACK), "
      + "pressing Click when Done after each. Calibrate Level trims the level position only. "
      + "Simple Accel performs a single-position calibration.";

  [ObservableProperty]
  private string _accelButtonText = "Calibrate Accel";

  [ObservableProperty]
  private bool _accelButtonEnabled = true;

  [ObservableProperty]
  private string _levelButtonText = "Calibrate Level";

  [ObservableProperty]
  private string _simpleButtonText = "Simple Accel Cal";

  [ObservableProperty]
  private string _userMessage = "";

  public bool IsConnected => _comPort.BaseStream?.IsOpen == true;

  public void OnActivated() {
    if (!_inCalibrate) {
      AccelButtonEnabled = true;
      AccelButtonText = "Calibrate Accel";
      LevelButtonText = "Calibrate Level";
      SimpleButtonText = "Simple Accel Cal";
    }
  }

  public void OnDeactivated() => StopCalibration();

  [RelayCommand]
  private async Task CalibrateAccel() {
    if (_starting) {
      return;
    }

    if (_inCalibrate) {
      if (_pos == 0) {
        return;
      }
      try {
        var pos = _pos;
        await AppState.RunMavCommandAsync(() => _comPort.sendPacket(
            new MAVLink.mavlink_command_long_t {
              param1 = (float)pos,
              command = (ushort)MAVLink.MAV_CMD.ACCELCAL_VEHICLE_POS,
            },
            _comPort.sysidcurrent,
            _comPort.compidcurrent));
      } catch {
        await Dialogs.Alert("Error", "Command Failed");
      }

      return;
    }

    if (!IsConnected) {
      await Dialogs.Alert("Error", "Not connected — connect a vehicle first.");
      return;
    }

    UserMessage = "";
    _pos = 0;
    _starting = true;
    try {
      _sub1 = _comPort.SubscribeToPacketType(
          MAVLink.MAVLINK_MSG_ID.STATUSTEXT,
          ReceivedPacket,
          (byte)_comPort.sysidcurrent,
          (byte)_comPort.compidcurrent);
      _sub2 = _comPort.SubscribeToPacketType(
          MAVLink.MAVLINK_MSG_ID.COMMAND_LONG,
          ReceivedPacket,
          (byte)_comPort.sysidcurrent,
          (byte)_comPort.compidcurrent);

      bool ok = await AppState.RunMavCommandAsync(() => _comPort.doCommand(
          (byte)_comPort.sysidcurrent,
          (byte)_comPort.compidcurrent,
          MAVLink.MAV_CMD.PREFLIGHT_CALIBRATION,
          0, 0, 0, 0, 1, 0, 0));
      if (!ok) {
        StopCalibration();
        await Dialogs.Alert("Error", "Command Failed");
        return;
      }

      _inCalibrate = true;
      AccelButtonText = "Click when Done";
    } catch (Exception) {
      StopCalibration();
      await Dialogs.Alert("Error", "Failed to start accelerometer calibration");
    } finally {
      _starting = false;
    }
  }

  private bool ReceivedPacket(MAVLink.MAVLinkMessage arg) {
    try {
      if (arg.msgid == (uint)MAVLink.MAVLINK_MSG_ID.STATUSTEXT) {
        var message = Encoding.ASCII.GetString(arg.ToStructure<MAVLink.mavlink_statustext_t>().text)
            .TrimEnd('\0');
        UpdateUserMessage(message);

        if (message.Contains("calibration successful", StringComparison.OrdinalIgnoreCase)
            || message.Contains("calibration failed", StringComparison.OrdinalIgnoreCase)) {
          Dispatcher.UIThread.Post(() => {
            AccelButtonText = "Done";
            AccelButtonEnabled = false;
            StopCalibration();
          });
        }
      }

      if (arg.msgid == (uint)MAVLink.MAVLINK_MSG_ID.COMMAND_LONG) {
        var message = arg.ToStructure<MAVLink.mavlink_command_long_t>();
        if (message.command == (ushort)MAVLink.MAV_CMD.ACCELCAL_VEHICLE_POS) {
          _pos = (MAVLink.ACCELCAL_VEHICLE_POS)message.param1;
          UpdateUserMessage("Please place vehicle " + _pos);
        }
      }
    } catch {
    }

    return true;
  }

  private void UpdateUserMessage(string message) {
    if (message.Contains("place vehicle", StringComparison.OrdinalIgnoreCase)
        || message.Contains("calibration", StringComparison.OrdinalIgnoreCase)) {
      Dispatcher.UIThread.Post(() => UserMessage = message);
    }
  }

  [RelayCommand]
  private async Task CalibrateLevel() {
    if (!IsConnected) {
      await Dialogs.Alert("Error", "Not connected — connect a vehicle first.");
      return;
    }

    try {
      bool ok = await AppState.RunMavCommandAsync(() => _comPort.doCommand(
          (byte)_comPort.sysidcurrent,
          (byte)_comPort.compidcurrent,
          MAVLink.MAV_CMD.PREFLIGHT_CALIBRATION,
          0, 0, 0, 0, 2, 0, 0));
      if (ok) {
        LevelButtonText = "Completed";
      } else {
        await Dialogs.Alert("Error", "Command Failed");
      }
    } catch (Exception) {
      await Dialogs.Alert("Error", "Failed to level");
    }
  }

  [RelayCommand]
  private async Task SimpleAccel() {
    if (!IsConnected) {
      await Dialogs.Alert("Error", "Not connected — connect a vehicle first.");
      return;
    }

    try {
      bool ok = await AppState.RunMavCommandAsync(() => _comPort.doCommand(
          (byte)_comPort.sysidcurrent,
          (byte)_comPort.compidcurrent,
          MAVLink.MAV_CMD.PREFLIGHT_CALIBRATION,
          0, 0, 0, 0, 4, 0, 0));
      if (ok) {
        SimpleButtonText = "Completed";
      } else {
        await Dialogs.Alert("Error", "Command Failed");
      }
    } catch (Exception) {
      await Dialogs.Alert("Error", "Failed to simple accelerometer calibration");
    }
  }

  private void StopCalibration() {
    _inCalibrate = false;
    _starting = false;
    if (_sub1 != -1) {
      _comPort.UnSubscribeToPacketType(_sub1);
      _sub1 = -1;
    }
    if (_sub2 != -1) {
      _comPort.UnSubscribeToPacketType(_sub2);
      _sub2 = -1;
    }
  }

  public void Deactivate() => StopCalibration();

  public void Dispose() => StopCalibration();
}

public partial class ConfigCompassViewModel : ParamPageBase, IBackstageLifecycle, IDisposable {
  private int _sub1 = -1;
  private int _sub2 = -1;
  private bool _rebootRequired;
  private bool _rebootPrompted;
  private readonly HashSet<byte> _seenCompasses = new();
  private readonly Dictionary<byte, MAVLink.mavlink_mag_cal_report_t> _calReports = new();

  public ParamField FieldFitness { get; }

  public ConfigCompassViewModel() {
    Title = "Compass Priority";
    Intro = "Compass configuration and onboard magnetometer calibration.";

    F(PickParam("COMPASS_EXTERNAL", "COMPASS1_EXTERN"), "combo");
    F(PickParam("COMPASS_EXTERN2", "COMPASS2_EXTERN"), "combo");
    F(PickParam("COMPASS_EXTERN3", "COMPASS3_EXTERN"), "combo");

    F(PickParam("COMPASS_ORIENT", "COMPASS1_ORIENT"), "combo");
    F(PickParam("COMPASS_ORIENT2", "COMPASS2_ORIENT"), "combo");
    F(PickParam("COMPASS_ORIENT3", "COMPASS3_ORIENT"), "combo");

    F("COMPASS_PRIMARY", "combo");
    F("COMPASS_AUTODEC", "bool");
    FieldFitness = new ParamField("COMPASS_CAL_FIT", "combo");

    ReloadDeclination();
    LoadCompassFlags();
    BuildCompassList();
  }

  private string PickParam(string primary, string fallback) {
    try {
      return comPort.MAV.param.ContainsKey(primary) || !comPort.MAV.param.ContainsKey(fallback)
          ? primary
          : fallback;
    } catch {
      return primary;
    }
  }

  public void OnActivated() {
    ReloadDeclination();
    LoadCompassFlags();
    BuildCompassList();
    FieldFitness.Reload();
    foreach (var f in Fields) {
      f.Reload();
    }
  }

  public void OnDeactivated() => StopCal();

  public ObservableCollection<CompassPrioRow> Compasses { get; } = new();

  [ObservableProperty]
  private bool _useCompass1;

  [ObservableProperty]
  private bool _useCompass2;

  [ObservableProperty]
  private bool _useCompass3;

  [ObservableProperty]
  private bool _learnOffsets;

  [ObservableProperty]
  private string _compassStatus = "";

  private bool _loadingFlags;

  partial void OnUseCompass1Changed(bool value) =>
      WriteFlag(new[] { "COMPASS_USE", "COMPASS1_USE" }, value);

  partial void OnUseCompass2Changed(bool value) =>
      WriteFlag(new[] { "COMPASS_USE2", "COMPASS2_USE" }, value);

  partial void OnUseCompass3Changed(bool value) =>
      WriteFlag(new[] { "COMPASS_USE3", "COMPASS3_USE" }, value);

  partial void OnLearnOffsetsChanged(bool value) =>
      WriteFlag(new[] { "COMPASS_LEARN" }, value);

  private async void WriteFlag(string[] names, bool value) {
    if (_loadingFlags || !IsConnected) {
      return;
    }

    var p = comPort.MAV.param[names];
    if (p == null) {
      return;
    }

    try {
      await AppState.RunMavCommandAsync(() => comPort.setParam(
          (byte)comPort.sysidcurrent, (byte)comPort.compidcurrent, p.Name, value ? 1 : 0));
    } catch {
    }
  }

  private void LoadCompassFlags() {
    var p = comPort.MAV?.param;
    if (p == null) {
      return;
    }

    _loadingFlags = true;
    UseCompass1 = p[new[] { "COMPASS_USE", "COMPASS1_USE" }]?.Value > 0;
    UseCompass2 = p[new[] { "COMPASS_USE2", "COMPASS2_USE" }]?.Value > 0;
    UseCompass3 = p[new[] { "COMPASS_USE3", "COMPASS3_USE" }]?.Value > 0;
    LearnOffsets = p[new[] { "COMPASS_LEARN" }]?.Value > 0;
    _loadingFlags = false;
  }

  private void BuildCompassList() {
    Compasses.Clear();

    var param = comPort.MAV?.param;
    if (param == null) {
      return;
    }

    var orientOptions = OrientOptions(param);

    var list = param
        .Where(a => a.Name.StartsWith("COMPASS") && a.Name.Contains("DEV_ID") && a.Value != 0)
        .OrderBy(a => a.Name)
        .Select(a => new CompassDevice(a.Name, (uint)a.Value, param))
        .ToList();

    var prio = param
        .Where(a => a.Name.StartsWith("COMPASS_PRIO") && a.Value != 0)
        .OrderBy(a => a.Name)
        .Select(a => new CompassDevice(a.Name, (uint)a.Value, param))
        .ToList();

    bool anyMissing = false;
    foreach (var p in prio) {
      if (p.DevID == 0 || list.Any(b => b.DevID == p.DevID)) {
        p.Missing = false;
      } else {
        p.Missing = true;
        anyMissing = true;
      }
    }

    list = list.Where(a => !prio.Any(b => b.DevID == a.DevID)).ToList();
    list.InsertRange(0, prio);

    int i = 1;
    foreach (var d in list) {
      Compasses.Add(new CompassPrioRow {
        Priority = i++,
        DevID = d.DevID,
        BusType = d.BusType,
        Bus = d.Bus,
        Address = d.Address,
        DevType = d.DevType,
        Missing = d.Missing,
        External = d.External,
        Orientation = FormatOrient(d.OrientValue, orientOptions),
      });
    }

    CompassStatus = anyMissing
        ? "Your compass configuration has changed, please review the missing compass."
        : "";
  }

  private static List<KeyValuePair<int, string>>? OrientOptions(MAVLink.MAVLinkParamList param) {
    try {
      var op = param[new[] { "COMPASS_ORIENT", "COMPASS1_ORIENT" }];
      if (op == null) {
        return null;
      }

      return ParameterMetaDataRepository.GetParameterOptionsInt(
          op.Name, AppState.comPort.MAV.cs.firmware.ToString());
    } catch {
      return null;
    }
  }

  private static string FormatOrient(int? value, List<KeyValuePair<int, string>>? options) {
    if (value == null) {
      return "";
    }

    var hit = options?.FirstOrDefault(o => o.Key == value.Value);
    return hit is { Value: { } text } && text.Length > 0 ? text : value.Value.ToString();
  }

  [RelayCommand]
  private async Task MoveUp(CompassPrioRow? row) {
    if (row == null) {
      return;
    }

    int idx = Compasses.IndexOf(row);
    if (idx <= 0) {
      return;
    }

    Compasses.Move(idx, idx - 1);
    Renumber();
    await UpdateFirst3();
  }

  [RelayCommand]
  private async Task MoveDown(CompassPrioRow? row) {
    if (row == null) {
      return;
    }

    int idx = Compasses.IndexOf(row);
    if (idx < 0 || idx >= Compasses.Count - 1) {
      return;
    }

    Compasses.Move(idx, idx + 1);
    Renumber();
    await UpdateFirst3();
  }

  [RelayCommand]
  private async Task RemoveMissing() {
    for (int i = Compasses.Count - 1; i >= 0; i--) {
      if (Compasses[i].Missing) {
        Compasses.RemoveAt(i);
      }
    }

    Renumber();
    await UpdateFirst3();
  }

  [RelayCommand]
  private async Task Reboot() {
    if (!IsConnected) {
      return;
    }

    if (!await Dialogs.Confirm("Reboot", "Reboot?")) {
      return;
    }

    try {
      await AppState.RunMavCommandAsync(() => comPort.doCommand(
          (byte)comPort.sysidcurrent,
          (byte)comPort.compidcurrent,
          MAVLink.MAV_CMD.PREFLIGHT_REBOOT_SHUTDOWN,
          1, 0, 0, 0, 0, 0, 0));
      _rebootRequired = false;
    } catch (Exception) {
      await Dialogs.Alert("Error", Strings.ErrorCommunicating);
    }
  }

  private void Renumber() {
    for (int i = 0; i < Compasses.Count; i++) {
      Compasses[i].Priority = i + 1;
    }
  }

  private async Task UpdateFirst3() {
    if (!IsConnected) {
      return;
    }

    bool p1 = await SetParamSafe("COMPASS_PRIO1_ID", Compasses.Count >= 1 ? Compasses[0].DevID : 0);
    bool p2 = await SetParamSafe("COMPASS_PRIO2_ID", Compasses.Count >= 2 ? Compasses[1].DevID : 0);
    bool p3 = await SetParamSafe("COMPASS_PRIO3_ID", Compasses.Count >= 3 ? Compasses[2].DevID : 0);

    if ((Compasses.Count >= 1 && !p1) || (Compasses.Count >= 2 && !p2)
        || (Compasses.Count >= 3 && !p3)) {
      await Dialogs.Alert("Error", Strings.ErrorSettingParameter);
    }

    _rebootRequired = true;
    MagResult = "Compass priority updated. A reboot is required for it to take effect.";
    BuildCompassList();
  }

  [ObservableProperty]
  private double _prog1;

  [ObservableProperty]
  private double _prog2;

  [ObservableProperty]
  private double _prog3;

  [ObservableProperty]
  private string _magResult = "";

  [ObservableProperty]
  private bool _calRunning;

  [ObservableProperty]
  private double _declinationDeg;

  [ObservableProperty]
  private double _largeVehicleHeading;

  [RelayCommand]
  private async Task StartMagCal() {
    if (!IsConnected) {
      await Dialogs.Alert("Error", "Connect to a vehicle first.");
      return;
    }

    if (_rebootRequired) {
      if (await Dialogs.Confirm("Reboot", "Reboot required, reboot now?")) {
        try {
          await AppState.RunMavCommandAsync(() => comPort.doCommand(
              (byte)comPort.sysidcurrent,
              (byte)comPort.compidcurrent,
              MAVLink.MAV_CMD.PREFLIGHT_REBOOT_SHUTDOWN,
              1, 0, 0, 0, 0, 0, 0));
          _rebootRequired = false;
        } catch (Exception) {
          await Dialogs.Alert("Error", Strings.ErrorCommunicating);
        }
        return;
      }

      return;
    }

    try {
      bool started = await AppState.RunMavCommandAsync(() => comPort.doCommand(
          (byte)comPort.sysidcurrent,
          (byte)comPort.compidcurrent,
          MAVLink.MAV_CMD.DO_START_MAG_CAL,
          0, 1, 1, 0, 0, 0, 0));
      if (!started) {
        await Dialogs.Alert("Error", "Autopilot rejected MAG CAL command (check armed/compass status).");
        return;
      }
    } catch (Exception ex) {
      await Dialogs.Alert(
          "Error",
          "Failed to start MAG CAL, check the autopilot is still responding.\n" + ex);
      return;
    }

    Prog1 = 0;
    Prog2 = 0;
    Prog3 = 0;
    MagResult = "";
    _rebootPrompted = false;
    _seenCompasses.Clear();
    _calReports.Clear();

    if (_sub1 == -1) {
      _sub1 = comPort.SubscribeToPacketType(
          MAVLink.MAVLINK_MSG_ID.MAG_CAL_PROGRESS,
          ReceivedPacket,
          (byte)comPort.sysidcurrent,
          (byte)comPort.compidcurrent);
    }
    if (_sub2 == -1) {
      _sub2 = comPort.SubscribeToPacketType(
          MAVLink.MAVLINK_MSG_ID.MAG_CAL_REPORT,
          ReceivedPacket,
          (byte)comPort.sysidcurrent,
          (byte)comPort.compidcurrent);
    }

    CalRunning = true;
  }

  [RelayCommand]
  private async Task AcceptMagCal() {
    if (!IsConnected) {
      return;
    }

    try {
      await AppState.RunMavCommandAsync(() => comPort.doCommand(
          (byte)comPort.sysidcurrent,
          (byte)comPort.compidcurrent,
          MAVLink.MAV_CMD.DO_ACCEPT_MAG_CAL,
          0, 0, 1, 0, 0, 0, 0));
    } catch (Exception ex) {
      MagResult = ex.Message;
    }

    StopCal();
  }

  [RelayCommand]
  private async Task CancelMagCal() {
    if (!IsConnected) {
      return;
    }

    try {
      await AppState.RunMavCommandAsync(() => comPort.doCommand(
          (byte)comPort.sysidcurrent,
          (byte)comPort.compidcurrent,
          MAVLink.MAV_CMD.DO_CANCEL_MAG_CAL,
          0, 0, 1, 0, 0, 0, 0));
    } catch (Exception ex) {
      MagResult = ex.Message;
    }

    StopCal();
  }

  [RelayCommand]
  private async Task LargeVehicleMagCal() {
    if (!IsConnected) {
      await Dialogs.Alert("Error", "Connect to a vehicle first.");
      return;
    }

    var entered = await Dialogs.InputBox(
        "MagCal Yaw",
        "Enter current heading in degrees\nNOTE: gps lock is required. Heading is true, not magnetic",
        LargeVehicleHeading.ToString(System.Globalization.CultureInfo.InvariantCulture));
    if (entered == null
        || !double.TryParse(entered, System.Globalization.NumberStyles.Any,
            System.Globalization.CultureInfo.InvariantCulture, out double value)
        || !double.IsFinite(value)) {
      return;
    }

    LargeVehicleHeading = value;
    try {
      bool ok = await AppState.RunMavCommandAsync(() => comPort.doCommand(
          comPort.MAV.sysid,
          comPort.MAV.compid,
          MAVLink.MAV_CMD.FIXED_MAG_CAL_YAW,
          (float)value, 0, 0, 0, 0, 0, 0));
      if (ok) {
        await Dialogs.Alert(Strings.Completed, Strings.Completed);
      } else {
        await Dialogs.Alert("Error", Strings.CommandFailed);
      }
    } catch (Exception) {
      await Dialogs.Alert("Error", Strings.CommandFailed);
    }
  }

  [RelayCommand]
  private async Task WriteDeclination() {
    if (!IsConnected || !double.IsFinite(DeclinationDeg)) {
      return;
    }

    double rad = DeclinationDeg * Math.PI / 180.0;
    bool ok = await SetParamSafe("COMPASS_DEC", rad);
    MagResult = ok ? "Declination written." : "Failed to write declination.";
  }

  private async Task<bool> SetParamSafe(string name, double value) {
    if (!IsConnected || !comPort.MAV.param.ContainsKey(name)) {
      return false;
    }

    try {
      return await AppState.RunMavCommandAsync(() => comPort.setParam(
          (byte)comPort.sysidcurrent, (byte)comPort.compidcurrent, name, value));
    } catch {
      return false;
    }
  }

  private bool ReceivedPacket(MAVLink.MAVLinkMessage packet) {
    try {
      if (packet.msgid == (uint)MAVLink.MAVLINK_MSG_ID.MAG_CAL_PROGRESS
          && packet.data is MAVLink.mavlink_mag_cal_progress_t prog) {
        Dispatcher.UIThread.Post(() => {
          _seenCompasses.Add(prog.compass_id);
          if (prog.compass_id == 0) {
            Prog1 = prog.completion_pct;
          } else if (prog.compass_id == 1) {
            Prog2 = prog.completion_pct;
          } else if (prog.compass_id == 2) {
            Prog3 = prog.completion_pct;
          }
        });
      } else if (packet.msgid == (uint)MAVLink.MAVLINK_MSG_ID.MAG_CAL_REPORT
          && packet.data is MAVLink.mavlink_mag_cal_report_t rep) {
        if (rep.compass_id == 0 && rep.ofs_x == 0 && rep.cal_status == 0) {
          return true;
        }

        Dispatcher.UIThread.Post(() => {
          _seenCompasses.Add(rep.compass_id);
          _calReports[rep.compass_id] = rep;

          if (rep.compass_id == 0) {
            Prog1 = 100;
          } else if (rep.compass_id == 1) {
            Prog2 = 100;
          } else if (rep.compass_id == 2) {
            Prog3 = 100;
          }

          var sb = new StringBuilder();
          foreach (var kv in _calReports.OrderBy(k => k.Key)) {
            var r = kv.Value;
            sb.AppendLine(
                $"id:{r.compass_id} x:{r.ofs_x:0.0} y:{r.ofs_y:0.0} z:{r.ofs_z:0.0} "
                + $"fit:{r.fitness:0.0} {(MAVLink.MAG_CAL_STATUS)r.cal_status}");
          }

          int expected = Math.Max(_seenCompasses.Count,
              (UseCompass1 ? 1 : 0) + (UseCompass2 ? 1 : 0) + (UseCompass3 ? 1 : 0));
          bool allDone = _calReports.Count >= Math.Max(1, expected);
          bool anySaved = _calReports.Values.Any(r => r.autosaved == 1);

          if (allDone && anySaved) {
            sb.AppendLine("All compasses calibrated and saved. Please reboot the autopilot.");
          }
          MagResult = sb.ToString().TrimEnd();

          if (allDone && anySaved && !_rebootPrompted) {
            _rebootPrompted = true;
            _rebootRequired = true;
            StopCal();
            _ = Dialogs.Alert("Mag Cal", "Compass calibration finished. Please reboot the autopilot.");
          }
        });
      }
    } catch {
    }

    return true;
  }

  private void ReloadDeclination() {
    if (comPort.MAV.param.ContainsKey("COMPASS_DEC")) {
      DeclinationDeg = comPort.MAV.param["COMPASS_DEC"].Value * 180.0 / Math.PI;
    }
  }

  protected override void OnRefreshed() {
    ReloadDeclination();
    LoadCompassFlags();
    BuildCompassList();
    if (!string.IsNullOrEmpty(CompassStatus)) {
      _ = Dialogs.Alert(
          Strings.ERROR,
          "Your compass configuration has changed, please review the missing compass");
    }
  }

  private void StopCal() {
    CalRunning = false;
    if (_sub1 != -1) {
      comPort.UnSubscribeToPacketType(_sub1);
      _sub1 = -1;
    }
    if (_sub2 != -1) {
      comPort.UnSubscribeToPacketType(_sub2);
      _sub2 = -1;
    }
  }

  public void Deactivate() => StopCal();

  public void Dispose() => StopCal();
}

public partial class CompassPrioRow : ObservableObject {
  [ObservableProperty]
  private int _priority;

  public int DevID { get; init; }
  public string BusType { get; init; } = "";
  public int Bus { get; init; }
  public int Address { get; init; }
  public string DevType { get; init; } = "";
  public bool Missing { get; init; }
  public bool External { get; init; }
  public string Orientation { get; init; } = "";
}

internal sealed class CompassDevice {
  private readonly Device.DeviceStructure _devid;

  public CompassDevice(string paramName, uint id, MAVLink.MAVLinkParamList param) {
    ParamName = paramName;
    _devid = new Device.DeviceStructure(paramName, id);

    var id1 = param[new[] { "COMPASS_DEV_ID", "COMPASS1_DEV_ID" }];
    var id2 = param[new[] { "COMPASS_DEV_ID2", "COMPASS2_DEV_ID" }];
    var id3 = param[new[] { "COMPASS_DEV_ID3", "COMPASS3_DEV_ID" }];

    if (id1 != null && (uint)id1.Value == id) {
      OrientValue = (int?)param[new[] { "COMPASS_ORIENT", "COMPASS1_ORIENT" }]?.Value;
      External = param[new[] { "COMPASS_EXTERNAL", "COMPASS1_EXTERN" }]?.Value > 0;
    }
    if (id2 != null && (uint)id2.Value == id) {
      OrientValue = (int?)param[new[] { "COMPASS_ORIENT2", "COMPASS2_ORIENT" }]?.Value;
      External = param[new[] { "COMPASS_EXTERN2", "COMPASS2_EXTERN" }]?.Value > 0;
    }
    if (id3 != null && (uint)id3.Value == id) {
      OrientValue = (int?)param[new[] { "COMPASS_ORIENT3", "COMPASS3_ORIENT" }]?.Value;
      External = param[new[] { "COMPASS_EXTERN3", "COMPASS3_EXTERN" }]?.Value > 0;
    }
  }

  public string ParamName { get; }
  public int DevID => (int)_devid.devid;
  public string BusType => _devid.bus_type.ToString().Replace("BUS_TYPE_", "");
  public int Bus => (int)_devid.bus;
  public int Address => (int)_devid.address;
  public bool External { get; }
  public bool Missing { get; set; }
  public int? OrientValue { get; }

  public string DevType {
    get {
      if (_devid.bus_type == Device.BusType.BUS_TYPE_UAVCAN) {
        return "SENSOR_ID#" + _devid.devtype;
      }

      if (ParamName.Contains("COMP")) {
        return _devid.devtypecompass.ToString().Replace("DEVTYPE_", "");
      }

      if (ParamName.Contains("BARO")) {
        return _devid.devtypebaro.ToString().Replace("DEVTYPE_", "");
      }

      if (ParamName.Contains("ASP")) {
        return _devid.devtypeairspd.ToString().Replace("DEVTYPE_", "");
      }

      return _devid.devtypeimu.ToString().Replace("DEVTYPE_", "");
    }
  }
}

public partial class ConfigESCCalibrationViewModel : ParamPageBase, IBackstageLifecycle {
  public ConfigESCCalibrationViewModel() {
    Title = "ESC Calibration (AC3.3+)";
    Intro = "Configure motor PWM output and run the all-at-once ESC calibration.";

    F("MOT_PWM_TYPE", "combo");
    F("MOT_PWM_MIN");
    F("MOT_PWM_MAX");
    F("MOT_SPIN_ARM");
    F("MOT_SPIN_MIN");
    F("MOT_SPIN_MAX");
  }

  public void OnActivated() {
    CalButtonText = "Calibrate ESCs";
    foreach (var f in Fields) {
      f.Reload();
    }
  }

  public void OnDeactivated() { }

  public string Instructions =>
      "DANGER: REMOVE ALL PROPELLERS FIRST.\n"
      + "1. Press Calibrate ESCs (sets ESC_CALIBRATION = 3). Requires AC 3.3+.\n"
      + "2. Disconnect the battery and USB.\n"
      + "3. Re-connect the battery — the autopilot enters the ESC calibration sequence and passes "
      + "the throttle range through to the ESCs.\n"
      + "4. Listen for the ESC confirmation tones, then disconnect and reconnect power normally.";

  [ObservableProperty]
  private string _calButtonText = "Calibrate ESCs";

  [ObservableProperty]
  private string _status = "";

  [RelayCommand]
  private async Task CalibrateEsc() {
    if (!IsConnected) {
      Status = "Connect to a vehicle first.";
      return;
    }

    bool okConfirm = await Dialogs.Confirm(
        "ESC Calibration — DANGER",
        "Ensure ALL PROPELLERS ARE REMOVED before setting ESC_CALIBRATION = 3. Continue?");
    if (!okConfirm) {
      return;
    }

    try {
      bool ok = await AppState.RunMavCommandAsync(() => comPort.setParam(
          (byte)comPort.sysidcurrent, (byte)comPort.compidcurrent, "ESC_CALIBRATION", 3));
      if (!ok) {
        Status = "Set param error. Please ensure your version is AC 3.3+.";
        return;
      }

      CalButtonText = "Done";
      Status = "ESC_CALIBRATION set. Now power-cycle the vehicle to run the sequence.";
    } catch {
      Status = "Set param error. Please ensure your version is AC 3.3+.";
    }
  }
}

public partial class MotorTestItem : ObservableObject {
  public MotorTestItem(int testOrder, string label, string rotation) {
    TestOrder = testOrder;
    Label = label;
    Rotation = rotation;
  }

  public int TestOrder { get; }
  public string Label { get; }
  public string Rotation { get; }
}

public partial class ConfigMotorTestViewModel : ViewModelBase, IBackstageLifecycle {
  private readonly MAVLinkInterface _comPort = AppState.comPort;
  private int _motorMax;
  private bool _propsOffConfirmed;

  public ConfigMotorTestViewModel() {
    Title = "Motor Test";
    BuildMotors();
  }

  public void OnActivated() {
    _propsOffConfirmed = false;
    BuildMotors();
  }

  public void OnDeactivated() { }

  public string Title { get; }

  public string Instructions =>
      "DANGER: REMOVE ALL PROPELLERS. Verifies motor order and direction. Each test spins one "
      + "motor at the set throttle % for the set duration. Test all in sequence steps through "
      + "every motor (A, B, C…) one after another.";

  public ObservableCollection<MotorTestItem> Motors { get; } = new();

  [ObservableProperty]
  private string _frameClass = "";

  [ObservableProperty]
  private string _frameType = "";

  [ObservableProperty]
  private int _throttlePercent = 8;

  [ObservableProperty]
  private int _durationSec = 2;

  [ObservableProperty]
  private string _status = "";

  public bool IsConnected => _comPort.BaseStream?.IsOpen == true;

  private async Task<bool> ConfirmMotorSpinAsync() {
    if (_propsOffConfirmed) {
      return true;
    }
    bool ok = await Dialogs.Confirm(
        "Motor Test — DANGER",
        $"Are ALL PROPELLERS REMOVED? This will spin motor(s) at {ThrottlePercent}% throttle for {DurationSec}s.");
    if (ok) {
      _propsOffConfirmed = true;
    }
    return ok;
  }

  [RelayCommand]
  private async Task TestMotor(MotorTestItem? item) {
    if (item != null && await ConfirmMotorSpinAsync()) {
      await RunTestAsync(item.TestOrder, ThrottlePercent, DurationSec);
    }
  }

  [RelayCommand]
  private async Task TestAllSequence() {
    if (await ConfirmMotorSpinAsync()) {
      await RunTestAsync(1, ThrottlePercent, DurationSec, _motorMax);
    }
  }

  [RelayCommand]
  private async Task TestAllMotors() {
    if (!IsConnected || !await ConfirmMotorSpinAsync()) {
      return;
    }
    for (int i = 1; i <= _motorMax; i++) {
      await RunTestAsync(i, ThrottlePercent, DurationSec);
    }
  }

  [RelayCommand]
  private async Task StopAll() {
    if (!IsConnected) {
      return;
    }
    for (int i = 1; i <= _motorMax; i++) {
      await RunTestAsync(i, 0, 0);
    }
  }

  [RelayCommand]
  private async Task SetSpinArm() {
    if (!Require("MOT_SPIN_ARM")) {
      return;
    }

    if (ThrottlePercent >= 20) {
      Status = "Throttle percent above 20, too high.";
      return;
    }

    double value = (ThrottlePercent + 2) / 100.0;
    bool ok = await SetParam("MOT_SPIN_ARM", value);
    Status = ok ? $"MOT_SPIN_ARM set to {value:0.00}." : "Failed to set MOT_SPIN_ARM.";
  }

  [RelayCommand]
  private async Task SetSpinMin() {
    if (!Require("MOT_SPIN_MIN")) {
      return;
    }

    if (ThrottlePercent < 5 || ThrottlePercent > 20) {
      Status = "Throttle percent must be between 5% and 20% to set MOT_SPIN_MIN.";
      return;
    }

    double value = Math.Round(Math.Clamp((ThrottlePercent + 3) / 100.0, 0.05, 0.25), 2);
    bool ok = await SetParam("MOT_SPIN_MIN", value);
    Status = ok ? $"MOT_SPIN_MIN set to {value:0.00}." : "Failed to set MOT_SPIN_MIN.";
  }

  private async Task RunTestAsync(int motor, int speed, int time, int motorCount = 0) {
    if (!IsConnected) {
      Status = "Connect to a vehicle first.";
      return;
    }

    try {
#pragma warning disable CS0612
      bool ok = await AppState.RunMavCommandAsync(() => _comPort.doMotorTest(
          motor,
          MAVLink.MOTOR_TEST_THROTTLE_TYPE.MOTOR_TEST_THROTTLE_PERCENT,
          speed,
          time,
          motorCount));
#pragma warning restore CS0612
      Status = ok ? "" : "Command was denied by the autopilot.";
    } catch (Exception ex) {
      Status = "Failed to test motor: " + ex.Message;
    }
  }

  private bool Require(string name) {
    if (!IsConnected) {
      Status = "Connect to a vehicle first.";
      return false;
    }

    if (!_comPort.MAV.param.ContainsKey(name)) {
      Status = $"param {name} missing.";
      return false;
    }

    return true;
  }

  private async Task<bool> SetParam(string name, double value) {
    try {
      return await AppState.RunMavCommandAsync(() => _comPort.setParam(
          (byte)_comPort.sysidcurrent, (byte)_comPort.compidcurrent, name, value));
    } catch {
      return false;
    }
  }

  private void BuildMotors() {
    Motors.Clear();
    _motorMax = GetMotorMax(out var layout);

    for (int a = 1; a <= _motorMax; a++) {
      string label = "Test motor " + (char)((a - 1) + 'A');
      string rotation = "";
      if (layout != null) {
        foreach (var motor in layout) {
          if (motor.TestOrder == a) {
            label = "Test motor " + (char)((a - 1) + 'A') + "  (Motor " + motor.Number + ")";
            if (motor.Rotation != "?" && motor.Rotation.Length > 0) {
              rotation = motor.Rotation;
            }
          }
        }
      }

      Motors.Add(new MotorTestItem(a, label, rotation));
    }
  }

  private int GetMotorMax(out List<LayoutMotor>? layout) {
    layout = null;
    int motorMax = 8;

    if (_comPort.MAV.aptype == MAVLink.MAV_TYPE.GROUND_ROVER
        || _comPort.MAV.aptype == MAVLink.MAV_TYPE.SURFACE_BOAT) {
      return 4;
    }

    bool enable = _comPort.MAV.param.ContainsKey("FRAME")
        || _comPort.MAV.param.ContainsKey("Q_FRAME_TYPE")
        || _comPort.MAV.param.ContainsKey("FRAME_TYPE");
    if (!enable) {
      return motorMax;
    }

    if (TrySetFrame("FRAME_CLASS", "FRAME_TYPE", ref layout)
        || TrySetFrame("Q_FRAME_CLASS", "Q_FRAME_TYPE", ref layout)) {
      if (layout != null && layout.Count > 0) {
        return layout.Count;
      }
    }

    var type = MAVLink.MAV_TYPE.QUADROTOR;
    if (_comPort.MAV.param.ContainsKey("Q_FRAME_CLASS")) {
      var value = (int)_comPort.MAV.param["Q_FRAME_CLASS"].Value;
      type = value switch {
        2 or 5 => MAVLink.MAV_TYPE.HEXAROTOR,
        3 or 4 => MAVLink.MAV_TYPE.OCTOROTOR,
        6 => MAVLink.MAV_TYPE.HELICOPTER,
        7 => MAVLink.MAV_TYPE.TRICOPTER,
        _ => MAVLink.MAV_TYPE.QUADROTOR,
      };
    } else if (_comPort.MAV.param.ContainsKey("FRAME")
        || _comPort.MAV.param.ContainsKey("FRAME_TYPE")) {
      type = _comPort.MAV.aptype;
    }

    motorMax = type switch {
      MAVLink.MAV_TYPE.TRICOPTER => 4,
      MAVLink.MAV_TYPE.QUADROTOR => 4,
      MAVLink.MAV_TYPE.HEXAROTOR => 6,
      MAVLink.MAV_TYPE.OCTOROTOR => 8,
      MAVLink.MAV_TYPE.HELICOPTER => 0,
      MAVLink.MAV_TYPE.DODECAROTOR => 12,
      _ => motorMax,
    };

    return motorMax;
  }

  private bool TrySetFrame(string classParam, string typeParam, ref List<LayoutMotor>? layout) {
    if (!_comPort.MAV.param.ContainsKey(classParam) || !_comPort.MAV.param.ContainsKey(typeParam)) {
      return false;
    }

    var fw = _comPort.MAV.cs.firmware.ToString();
    int frameClass = (int)_comPort.MAV.param[classParam].Value;
    int frameType = (int)_comPort.MAV.param[typeParam].Value;

    try {
      var list = ParameterMetaDataRepository.GetParameterOptionsInt(classParam, fw);
      var hit = list?.FirstOrDefault(i => i.Key == frameClass);
      if (hit is { Value: { } cv }) {
        FrameClass = "Class: " + cv;
      }
    } catch {
    }

    try {
      var list = ParameterMetaDataRepository.GetParameterOptionsInt(typeParam, fw);
      var hit = list?.FirstOrDefault(i => i.Key == frameType);
      if (hit is { Value: { } tv }) {
        FrameType = "Type: " + tv;
      }
    } catch {
    }

    layout = LookupLayout(frameClass, frameType);
    return true;
  }

  private static List<LayoutMotor>? LookupLayout(int frameClass, int frameType) {
    try {
      string? file = FindLayoutFile();
      if (file == null) {
        return null;
      }

      using var doc = JsonDocument.Parse(File.ReadAllText(file));
      var root = doc.RootElement;
      if (!root.TryGetProperty("layouts", out var layouts)) {
        return null;
      }

      foreach (var layout in layouts.EnumerateArray()) {
        if (layout.GetProperty("Class").GetInt32() == frameClass
            && layout.GetProperty("Type").GetInt32() == frameType) {
          var motors = new List<LayoutMotor>();
          foreach (var m in layout.GetProperty("motors").EnumerateArray()) {
            motors.Add(new LayoutMotor {
              Number = m.GetProperty("Number").GetInt32(),
              TestOrder = m.GetProperty("TestOrder").GetInt32(),
              Rotation = m.TryGetProperty("Rotation", out var r) ? r.GetString() ?? "?" : "?",
            });
          }

          return motors;
        }
      }
    } catch {
    }

    return null;
  }

  private static string? FindLayoutFile() {
    foreach (var dir in new[] {
        AppContext.BaseDirectory,
        Directory.GetCurrentDirectory(),
    }) {
      var p = Path.Combine(dir, "APMotorLayout.json");
      if (File.Exists(p)) {
        return p;
      }
    }

    return null;
  }

  internal class LayoutMotor {
    public int Number { get; set; }
    public int TestOrder { get; set; }
    public string Rotation { get; set; } = "?";
  }
}
