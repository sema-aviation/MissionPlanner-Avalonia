using System;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MissionPlanner;

namespace MissionPlannerAvalonia.ViewModels.GCSViews.ConfigurationView;

public partial class ConfigParamLoadingViewModel : ViewModelBase, IBackstageLifecycle, IDisposable {
  private readonly MAVLinkInterface _comPort = AppState.comPort;
  private readonly DispatcherTimer _timer;
  private bool _disposed;

  [ObservableProperty]
  private int _progressPercent;

  [ObservableProperty]
  private string _status = "Parameters are still loading. Many screens will not work until all parameters are loaded.";

  [ObservableProperty]
  private string _count = "";

  public bool GotAllParams =>
      _comPort.MAV.param.TotalReceived >= _comPort.MAV.param.TotalReported;

  public ConfigParamLoadingViewModel() {
    _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
    _timer.Tick += (_, _) => Tick();
    Tick();
  }

  public void OnActivated() {
    if (_disposed) {
      return;
    }
    Tick();
    _timer.Start();
  }

  public void OnDeactivated() {
    _timer.Stop();
  }

  private void Tick() {
    try {
      var reported = _comPort.MAV.param.TotalReported;
      var received = _comPort.MAV.param.TotalReceived;
      ProgressPercent = reported > 0 ? (int)Math.Min(100, received * 100.0 / reported) : 0;
      Count = received + " / " + reported;
      if (GotAllParams && reported > 0) {
        Status = "All parameters loaded.";
      }
    } catch {
    }
  }

  [RelayCommand]
  private async Task Retry() {
    if (!AppState.IsConnected) {
      Status = "Not connected.";
      return;
    }
    Status = "Requesting parameters…";
    try {
      await AppState.RunMavCommandAsync(() => _comPort.getParamList());
      Tick();
    } catch (Exception ex) {
      Status = "Retry failed: " + ex.Message;
    }
  }

  public void Dispose() {
    if (_disposed) {
      return;
    }
    _disposed = true;
    _timer.Stop();
  }
}
