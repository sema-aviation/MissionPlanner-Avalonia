using System;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace MissionPlannerAvalonia.ViewModels;

public partial class MainWindowViewModel : ViewModelBase, IDisposable {
  private readonly GCSViews.ConfigurationView.ConfigParamLoadingViewModel _sharedParamLoading = new();

  public ConnectionViewModel Connection { get; } = new();

  public FlightDataViewModel FlightData { get; } = new();
  public FlightPlannerViewModel FlightPlanner { get; } = new();
  public SetupViewModel Setup { get; }
  [Obsolete]
  public ConfigViewModel Config { get; }
  public SimulationViewModel Simulation { get; }
  public HelpViewModel Help { get; } = new();

  [ObservableProperty]
  private ViewModelBase _currentScreen;

  [ObservableProperty]
  private string _activeTab = "DATA";

  private readonly Action _onRequestFlightData;
  private bool _disposed;

  [Obsolete]
  public MainWindowViewModel() {
    Setup = new SetupViewModel(_sharedParamLoading);
    Config = new ConfigViewModel(_sharedParamLoading);
    Simulation = new SimulationViewModel(Connection);
    _currentScreen = FlightData;
    FlightData.IsActive = true;

    _onRequestFlightData = () => Dispatcher.UIThread.Post(() => Navigate("DATA"));
    Simulation.RequestFlightData += _onRequestFlightData;
  }

  [RelayCommand]
  private void Navigate(string target) {
    ActiveTab = target;
    var next = target switch {
      "DATA" => (ViewModelBase)FlightData,
      "PLAN" => FlightPlanner,
      "SETUP" => Setup,
      "CONFIG" => Config,
      "SIMULATION" => Simulation,
      "HELP" => Help,
      _ => CurrentScreen,
    };
    if (ReferenceEquals(next, CurrentScreen)) {
      return;
    }
    FlightData.IsActive = ReferenceEquals(next, FlightData);
    Setup.SetScreenActive(ReferenceEquals(next, Setup));
    Config.SetScreenActive(ReferenceEquals(next, Config));
    CurrentScreen = next;
  }

  [RelayCommand]
  private void OpenArduPilotSite() =>
      Services.Dialogs.OpenUrl("https://ardupilot.org/?utm_source=Menu&utm_campaign=MP");

  [RelayCommand]
  private async Task GetParams() {
    if (!AppState.IsConnected) {
      return;
    }
    try {
      await AppState.RunMavCommandAsync(() => AppState.comPort.getParamList());
      Setup.RefreshVisibility();
      Config.RefreshVisibility();
    } catch (Exception ex) {
      await Services.Dialogs.Alert("Parameters", "Failed to fetch parameters: " + ex.Message);
    }
  }

  [RelayCommand]
  private async Task SaveToEeprom() {
    if (!AppState.IsConnected) {
      return;
    }
    try {
      bool ok = await AppState.RunMavCommandAsync(() =>
          AppState.comPort.doCommand(AppState.comPort.MAV.sysid, AppState.comPort.MAV.compid,
              MAVLink.MAV_CMD.PREFLIGHT_STORAGE, 1, 0, 0, 0, 0, 0, 0));
      if (!ok) {
        await Services.Dialogs.Alert("Save to EEPROM", "Autopilot rejected PREFLIGHT_STORAGE command.");
      }
    } catch (Exception ex) {
      await Services.Dialogs.Alert("Save to EEPROM", "Command failed: " + ex.Message);
    }
  }

  public void Dispose() {
    if (_disposed) {
      return;
    }
    _disposed = true;
    Simulation.RequestFlightData -= _onRequestFlightData;
    Simulation.Dispose();
    FlightData.Dispose();
    FlightPlanner.Dispose();
    Setup.Dispose();
    Config.Dispose();
    _sharedParamLoading.Dispose();
    Connection.Dispose();
  }
}
