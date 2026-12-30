using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using Avalonia.Threading;
using MissionPlanner;
using MissionPlanner.Comms;
using MissionPlanner.Utilities;

namespace MissionPlannerAvalonia;

public static class AppState {
  public static MAVLinkInterface comPort { get; } = new MAVLinkInterface();

  public static Services.MavLinkTransportRelease TransportRelease { get; } = new();

  public static event Action? ConnectionChanged;

  public static void RaiseConnectionChanged() => ConnectionChanged?.Invoke();

  public static bool IsConnected {
    get {
      try {
        return comPort.BaseStream?.IsOpen == true;
      } catch {
        return false;
      }
    }
  }

  public static ConcurrentDictionary<string, string> CommsSettings { get; } = new();

  public static Services.ProgressReporter? ActiveConnectReporter { get; set; }

  static AppState() {
    Services.AppPaths.Initialize();

    MAVLinkInterface.CreateIProgressReporterDialogue +=
        _ => new Services.ForwardingProgressReporter(ActiveConnectReporter);

    global::System.CustomMessageBox.ShowEvent += OnUpstreamMessageBox;

    CommsBase.Settings += (name, value, set) => {
      if (set) {
        string val = value ?? "";
        CommsSettings[name] = val;
        try {
          Settings.Instance[name] = val;
        } catch {
        }
        return val;
      }
      if (CommsSettings.TryGetValue(name, out var v)) {
        return v;
      }
      try {
        var persisted = Settings.Instance[name];
        if (persisted != null) {
          CommsSettings[name] = persisted;
          return persisted;
        }
      } catch {
      }
      return "";
    };

    CommsBase.InputBoxShow += (string title, string prompt, ref string text) =>
        inputboxreturn.NotSet;

    try {
      var gcsId = Settings.Instance.GetInt32("MAVLink_gcssysid", 255);
      if (gcsId is >= 1 and <= 255) {
        MAVLinkInterface.gcssysid = (byte)gcsId;
      }
    } catch {
    }

    ApplyUnits();
  }

  private static global::System.CustomMessageBox.DialogResult OnUpstreamMessageBox(
      string text,
      string caption,
      global::System.CustomMessageBox.MessageBoxButtons buttons,
      global::System.CustomMessageBox.MessageBoxIcon icon,
      string yes,
      string no) {
    try {
      if (Services.Dialogs.Owner == null) {
        Trace.WriteLine($"[UpstreamMessageBox] {caption}: {text}");
        return global::System.CustomMessageBox.DialogResult.OK;
      }

      if (Dispatcher.UIThread.CheckAccess()) {
        _ = Services.Dialogs.Alert(
            string.IsNullOrWhiteSpace(caption) ? "Mission Planner" : caption,
            text ?? "");
        return global::System.CustomMessageBox.DialogResult.OK;
      }

      if (buttons == global::System.CustomMessageBox.MessageBoxButtons.YesNo) {
        bool ok = Dispatcher.UIThread
            .InvokeAsync(() => Services.Dialogs.Confirm(
                string.IsNullOrWhiteSpace(caption) ? "Mission Planner" : caption,
                text ?? ""))
            .GetAwaiter()
            .GetResult();
        return ok
            ? global::System.CustomMessageBox.DialogResult.Yes
            : global::System.CustomMessageBox.DialogResult.No;
      }

      Dispatcher.UIThread.Post(() =>
          _ = Services.Dialogs.Alert(
              string.IsNullOrWhiteSpace(caption) ? "Mission Planner" : caption,
              text ?? ""));
      return global::System.CustomMessageBox.DialogResult.OK;
    } catch {
      return global::System.CustomMessageBox.DialogResult.OK;
    }
  }

  public static void ApplyUnits() {
    try {
      var s = Settings.Instance;

      if (s["distunits"] != null && Enum.TryParse<distances>(s["distunits"], out var d)
          && d == distances.Feet) {
        CurrentState.multiplierdist = 3.2808399f;
        CurrentState.DistanceUnit = "ft";
      } else {
        CurrentState.multiplierdist = 1;
        CurrentState.DistanceUnit = "m";
      }

      if (s["altunits"] != null && Enum.TryParse<altitudes>(s["altunits"], out var a)
          && a == altitudes.Feet) {
        CurrentState.multiplieralt = 3.2808399f;
        CurrentState.AltUnit = "ft";
      } else {
        CurrentState.multiplieralt = 1;
        CurrentState.AltUnit = "m";
      }

      if (s["speedunits"] != null && Enum.TryParse<speeds>(s["speedunits"], out var sp)) {
        switch (sp) {
          case speeds.fps:
            CurrentState.multiplierspeed = 3.2808399f;
            CurrentState.SpeedUnit = "fps";
            break;
          case speeds.kph:
            CurrentState.multiplierspeed = 3.6f;
            CurrentState.SpeedUnit = "kph";
            break;
          case speeds.mph:
            CurrentState.multiplierspeed = 2.23693629f;
            CurrentState.SpeedUnit = "mph";
            break;
          case speeds.knots:
            CurrentState.multiplierspeed = 1.94384449f;
            CurrentState.SpeedUnit = "kts";
            break;
          default:
            CurrentState.multiplierspeed = 1;
            CurrentState.SpeedUnit = "m/s";
            break;
        }
      } else {
        CurrentState.multiplierspeed = 1;
        CurrentState.SpeedUnit = "m/s";
      }
    } catch {
    }
  }
}
