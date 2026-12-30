using System;
using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MissionPlanner;
using MissionPlanner.Utilities;

namespace MissionPlannerAvalonia.ViewModels;

public partial class ConnectionOptionsViewModel : ViewModelBase {

  private const string _baudKey = "baudrate";
  private const string _heartbeatKey = "CHK_GCSheartbeat";

  public ObservableCollection<int> Bauds { get; } =
      new() { 9600, 19200, 38400, 57600, 115200, 230400, 460800, 921600 };

  [ObservableProperty]
  private int _selectedBaud;

  [ObservableProperty]
  private bool _sendGcsHeartbeat;

  [ObservableProperty]
  private int _gcsSysid;

  [ObservableProperty]
  private string _status = "";

  public ConnectionOptionsViewModel() {
    SelectedBaud = Settings.Instance.GetInt32(_baudKey, 115200);
    SendGcsHeartbeat = Settings.Instance.GetBoolean(_heartbeatKey, true);
    GcsSysid = AppState.ReadGcsSysId();
  }

  [RelayCommand]
  private void Apply() {
    try {
      Settings.Instance[_baudKey] = SelectedBaud.ToString(CultureInfo.InvariantCulture);
      Settings.Instance[_heartbeatKey] = SendGcsHeartbeat.ToString();
      GcsSysid = AppState.SetGcsSysId(GcsSysid);
      Settings.Instance.Save();
      Status = "Saved.";
    } catch (Exception ex) {
      Status = "Save failed: " + ex.Message;
    }
  }
}
