using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MissionPlanner;
using MissionPlanner.Utilities;

namespace MissionPlannerAvalonia.ViewModels.GCSViews.ConfigurationView;

public partial class ConfigHWCANViewModel : ViewModelBase, IBackstageLifecycle {
  private readonly MAVLinkInterface _comPort = AppState.comPort;
  private bool _suppress;

  public ObservableCollection<ParamOption> CanEnableOptions { get; } = new();

  [ObservableProperty]
  private ParamOption? _selectedCanEnable;

  [ObservableProperty]
  private bool _factoryResetArmed;

  [ObservableProperty]
  private string _status = "";

  public bool IsConnected => _comPort.BaseStream?.IsOpen == true;

  public ConfigHWCANViewModel() {
    Activate();
  }

  public void OnActivated() => Activate();

  public void OnDeactivated() { }

  public void Activate() {
    _suppress = true;
    CanEnableOptions.Clear();
    var fw = _comPort.MAV.cs.firmware.ToString();
    foreach (var kv in SafeOptions("BRD_CAN_ENABLE", fw)) {
      CanEnableOptions.Add(new ParamOption(kv.Key, kv.Value));
    }
    if (_comPort.MAV.param.ContainsKey("BRD_CAN_ENABLE")) {
      var val = (int)Math.Round(_comPort.MAV.param["BRD_CAN_ENABLE"].Value);
      SelectedCanEnable = CanEnableOptions.FirstOrDefault(o => o.Value == val);
    }
    _suppress = false;
  }

  partial void OnSelectedCanEnableChanged(ParamOption? value) {
    if (_suppress || value == null) {
      return;
    }
    if (!IsConnected) {
      Status = "offline";
      return;
    }
    int val = value.Value;
    _ = SetCanEnableAsync(val);
  }

  private async System.Threading.Tasks.Task SetCanEnableAsync(int val) {
    try {
      await AppState.RunMavCommandAsync(() =>
          _comPort.setParam((byte)_comPort.sysidcurrent, (byte)_comPort.compidcurrent, "BRD_CAN_ENABLE", val));
      Status = "BRD_CAN_ENABLE = " + val;
    } catch {
      Status = "Set BRD_CAN_ENABLE failed.";
    }
  }

  partial void OnFactoryResetArmedChanged(bool value) {
    FactoryResetCommand.NotifyCanExecuteChanged();
  }

  [RelayCommand]
  private System.Threading.Tasks.Task StartEnumeration() =>
      DoCommandAsync(MAVLink.MAV_CMD.PREFLIGHT_UAVCAN, 1, 0, "Start Enumeration");

  [RelayCommand]
  private System.Threading.Tasks.Task StopEnumeration() =>
      DoCommandAsync(MAVLink.MAV_CMD.PREFLIGHT_UAVCAN, 0, 0, "Stop Enumeration");

  [RelayCommand]
  private System.Threading.Tasks.Task SaveConfig() =>
      DoCommandAsync(MAVLink.MAV_CMD.PREFLIGHT_STORAGE, 1, 0, "Save All Config");

  [RelayCommand(CanExecute = nameof(FactoryResetArmed))]
  private async System.Threading.Tasks.Task FactoryReset() {
    if (!IsConnected) {
      Status = "Not connected — open a link first.";
      return;
    }
    if (!await Services.Dialogs.Confirm(
        "Reset All Parameters",
        "Reset all autopilot parameters to factory defaults?")) {
      return;
    }
    await DoCommandAsync(MAVLink.MAV_CMD.PREFLIGHT_STORAGE, 2, 0, "Reset config");
  }

  private async System.Threading.Tasks.Task DoCommandAsync(
      MAVLink.MAV_CMD cmd, float p1, float p2, string label) {
    if (!IsConnected) {
      Status = "Not connected — open a link first.";
      return;
    }
    try {
      bool ok = await AppState.RunMavCommandAsync(() =>
          _comPort.doCommand((byte)_comPort.sysidcurrent, (byte)_comPort.compidcurrent, cmd, p1, p2, 0, 0, 0, 0, 0, false));
      Status = ok ? label + " succeeded." : label + " rejected.";
    } catch (Exception ex) {
      Status = label + " failed: " + ex.Message;
    }
  }

  private static List<KeyValuePair<int, string>> SafeOptions(string name, string fw) {
    try {
      return ParameterMetaDataRepository.GetParameterOptionsInt(name, fw) ?? new();
    } catch {
      return new();
    }
  }
}
