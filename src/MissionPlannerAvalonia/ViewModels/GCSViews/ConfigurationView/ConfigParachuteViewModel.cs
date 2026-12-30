using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;

namespace MissionPlannerAvalonia.ViewModels.GCSViews.ConfigurationView;

public partial class ConfigParachuteViewModel : ParamPageBase {
  private bool _suppressServo;

  public ObservableCollection<string> ServoOptions { get; } = new();

  [ObservableProperty]
  private string? _selectedServo;

  [ObservableProperty]
  private string _servoStatus = "";

  public ConfigParachuteViewModel() {
    Title = "Parachute";
    Intro = "Configure parachute release. Ensure props are removed before testing.";
    BuildServoOptions();
    Setup();
    DetectServo();
  }

  private void BuildServoOptions() {
    ServoOptions.Clear();
    bool usesServo = comPort.MAV.param.ContainsKey("SERVO1_MIN")
        || comPort.MAV.param.ContainsKey("SERVO1_FUNCTION");
    string prefix = usesServo ? "SERVO" : "RC";
    int start = usesServo ? 1 : 9;
    int end = usesServo ? 16 : 14;
    for (int i = start; i <= end; i++) {
      ServoOptions.Add(prefix + i);
    }
  }

  protected override void OnRefreshed() {
    Fields.Clear();
    BuildServoOptions();
    Setup();
    DetectServo();
  }

  private void Setup() {
    F("CHUTE_ENABLED", "combo");

    var type = F("CHUTE_TYPE", "combo");
    type.Options.Clear();
    type.Options.Add(new ParamOption(0, "First Relay"));
    type.Options.Add(new ParamOption(1, "Second Relay"));
    type.Options.Add(new ParamOption(2, "Third Relay"));
    type.Options.Add(new ParamOption(3, "Fourth Relay"));
    type.Options.Add(new ParamOption(10, "Servo"));
    type.Reload();

    F("CHUTE_SERVO_ON");
    F("CHUTE_SERVO_OFF");
    F("CHUTE_ALT_MIN");
    F("CHUTE_DELAY_MS");
    F("CHUTE_CRT_SINK");
  }

  private void DetectServo() {
    _suppressServo = true;
    SelectedServo = null;
    try {
      foreach (var item in new List<string>(comPort.MAV.param.Keys)) {
        if (item.EndsWith("_FUNCTION", StringComparison.Ordinal)) {
          double v = comPort.MAV.param[item].Value;
          if (double.IsFinite(v) && (int)Math.Round(v) == 27) {
            var name = item.Replace("_FUNCTION", "");
            if (ServoOptions.Contains(name)) {
              SelectedServo = name;
            }
            break;
          }
        }
      }
    } catch {
    }
    _suppressServo = false;
  }

  [System.Obsolete]
  partial void OnSelectedServoChanged(string? value) {
    if (_suppressServo || value == null) {
      return;
    }
    _ = AssignServoAsync(value);
  }

  [System.Obsolete]
  private async Task AssignServoAsync(string servo) {
    if (comPort.BaseStream?.IsOpen != true) {
      ServoStatus = "offline";
      return;
    }
    try {
      var options = new List<string>(ServoOptions);
      bool ok = await AppState.RunMavCommandAsync(() => {
        foreach (var item in options) {
          if (item == servo) {
            continue;
          }
          var key = item + "_FUNCTION";
          if (comPort.MAV.param.ContainsKey(key)) {
            double cur = comPort.MAV.param[key].Value;
            if (double.IsFinite(cur) && (int)Math.Round(cur) == 27) {
              comPort.setParam(key, 0);
            }
          }
        }
        return comPort.setParam(servo + "_FUNCTION", 27);
      });
      ServoStatus = ok ? "✓" : "write failed";
    } catch (Exception ex) {
      ServoStatus = ex.Message;
    }
  }
}
