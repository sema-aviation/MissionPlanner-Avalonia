using System;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MissionPlanner;
using MissionPlanner.Comms;

namespace MissionPlannerAvalonia.ViewModels.GCSViews.ConfigurationView;

public partial class ConfigTerminalViewModel : ViewModelBase, IBackstageLifecycle, IDisposable {
  private readonly MAVLinkInterface _comPort = AppState.comPort;
  private readonly DispatcherTimer _timer;
  private bool _active;

  [ObservableProperty]
  private string _output = "";

  [ObservableProperty]
  private string _input = "";

  [ObservableProperty]
  private string _status = "Terminal is idle. Click 'Enable Terminal' to pause MAVLink polling and talk raw serial.";

  [ObservableProperty]
  private bool _terminalActive;

  public string ToggleLabel => TerminalActive ? "Disable Terminal (Resume MAVLink)" : "Enable Terminal (Pause MAVLink)";

  partial void OnTerminalActiveChanged(bool value) => OnPropertyChanged(nameof(ToggleLabel));

  public bool IsConnected => _comPort.BaseStream?.IsOpen == true;

  public ConfigTerminalViewModel() {
    _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
    _timer.Tick += (_, _) => Pump();
  }

  public void OnActivated() {
    _active = true;
    if (TerminalActive) {
      _timer.Start();
    }
  }

  public void OnDeactivated() {
    _active = false;
    DisableTerminal();
  }

  [RelayCommand]
  private void ToggleTerminal() {
    if (TerminalActive) {
      DisableTerminal();
      return;
    }
    if (!IsConnected) {
      Status = "Not connected — open the serial/MAVLink link first.";
      return;
    }
    _comPort.giveComport = true;
    TerminalActive = true;
    Status = "Terminal ACTIVE (MAVLink polling paused).";
    _timer.Start();
  }

  private void DisableTerminal() {
    _timer.Stop();
    if (TerminalActive) {
      TerminalActive = false;
      _comPort.giveComport = false;
      Status = "Terminal disabled — MAVLink polling resumed.";
    }
  }

  private void Pump() {
    if (!_active || !TerminalActive || !_comPort.giveComport) {
      return;
    }
    ICommsSerial port = _comPort.BaseStream;
    if (port == null || !port.IsOpen) {
      return;
    }

    try {
      if (port.BytesToRead > 0) {
        string data = port.ReadExisting();
        if (!string.IsNullOrEmpty(data)) {
          Append(data);
        }
      }
    } catch {
    }
  }

  private void Append(string data) {
    data = data.TrimEnd('\r');
    data = data.Replace("\0", " ");

    string text = Output + data;
    int back = text.IndexOf('\b');
    while (back >= 0) {
      text = text.Remove(back == 0 ? 0 : back - 1, back == 0 ? 1 : 2);
      back = text.IndexOf('\b');
    }

    const int max = 64 * 1024;
    if (text.Length > max) {
      text = text.Substring(text.Length - max);
    }

    Output = text;
  }

  [RelayCommand]
  private async System.Threading.Tasks.Task Send() {
    if (!TerminalActive || !_comPort.giveComport) {
      Status = "Click 'Enable Terminal' first so raw text does not corrupt MAVLink telemetry.";
      return;
    }
    ICommsSerial port = _comPort.BaseStream;
    if (port == null || !port.IsOpen) {
      Status = "Not connected — open the serial/MAVLink link first.";
      return;
    }

    string line = Input ?? "";
    Input = "";
    try {
      await System.Threading.Tasks.Task.Run(() => {
        if (line == "+++") {
          port.Write(line);
        } else {
          port.Write(line + "\r");
        }
      });

      Append("\n" + line + "\n");
      Status = "Sent.";
    } catch {
      Status = "Error writing to com port.";
    }
  }

  [RelayCommand]
  private void Clear() {
    Output = "";
  }

  public void Dispose() => DisableTerminal();
}
