using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using MissionPlanner;
using MissionPlanner.Comms;
using MissionPlanner.Utilities;

namespace MissionPlannerAvalonia;

public static class AppState {
  public const string GcsSysIdSettingKey = "MAVLink_gcssysid";

  public static MAVLinkInterface comPort { get; } = new MAVLinkInterface();

  public static Services.MavLinkTransportRelease TransportRelease { get; } = new();

  /// <summary>
  /// Serializes ad-hoc parameter/command writes (e.g. ParamField, ConfigMount) so concurrent
  /// background tasks do not collide on upstream MAVLinkInterface.giveComport.
  /// </summary>
  public static SemaphoreSlim MavCommandLock { get; } = new(1, 1);

  public static async Task RunMavCommandAsync(Action action, CancellationToken ct = default) {
    await MavCommandLock.WaitAsync(ct).ConfigureAwait(false);
    try {
      await Task.Run(action, ct).ConfigureAwait(false);
    } finally {
      MavCommandLock.Release();
    }
  }

  public static async Task<T> RunMavCommandAsync<T>(Func<T> func, CancellationToken ct = default) {
    await MavCommandLock.WaitAsync(ct).ConfigureAwait(false);
    try {
      return await Task.Run(func, ct).ConfigureAwait(false);
    } finally {
      MavCommandLock.Release();
    }
  }

  public static async Task RunMavCommandAsync(Func<Task> func, CancellationToken ct = default) {
    await MavCommandLock.WaitAsync(ct).ConfigureAwait(false);
    try {
      await Task.Run(func, ct).ConfigureAwait(false);
    } finally {
      MavCommandLock.Release();
    }
  }

  public static async Task<T> RunMavCommandAsync<T>(
      Func<Task<T>> func, CancellationToken ct = default) {
    await MavCommandLock.WaitAsync(ct).ConfigureAwait(false);
    try {
      return await Task.Run(func, ct).ConfigureAwait(false);
    } finally {
      MavCommandLock.Release();
    }
  }

  public static event Action? ConnectionChanged;

  public static void RaiseConnectionChanged() => ConnectionChanged?.Invoke();

  public static event Action<string>? PlannerSettingChanged;

  public static void NotifyPlannerSettingChanged(string key) => PlannerSettingChanged?.Invoke(key);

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

    // Wire cross-platform Speech adapter to upstream MAVLinkInterface and CurrentState.
    try {
      Services.Speech.Enabled = Settings.Instance.GetBoolean("speechenable", false);
    } catch {
    }
    MAVLinkInterface.Speech = Services.Speech.Adapter;
    CurrentState.Speech = Services.Speech.Adapter;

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
      int gcsId = ReadGcsSysId();
      if (gcsId is >= 1 and <= 255) {
        MAVLinkInterface.gcssysid = (byte)gcsId;
      }
    } catch {
    }

    ApplyUnits();
  }

  public static int ReadGcsSysId() {
    var s = Settings.Instance;
    if (!string.IsNullOrWhiteSpace(s[GcsSysIdSettingKey])
        && int.TryParse(s[GcsSysIdSettingKey], out int canonical)
        && canonical is >= 1 and <= 255) {
      return canonical;
    }
    foreach (var legacy in new[] { "GCS_sysid", "gcsid" }) {
      if (!string.IsNullOrWhiteSpace(s[legacy])
          && int.TryParse(s[legacy], out int migrated)
          && migrated is >= 1 and <= 255) {
        s[GcsSysIdSettingKey] = migrated.ToString();
        return migrated;
      }
    }
    return 255;
  }

  public static int SetGcsSysId(int sysid) {
    int clamped = sysid is >= 1 and <= 255 ? sysid : 255;
    MAVLinkInterface.gcssysid = (byte)clamped;
    try {
      Settings.Instance[GcsSysIdSettingKey] = clamped.ToString();
      Settings.Instance["gcsid"] = clamped.ToString();
    } catch {
    }
    return clamped;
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
        return buttons == global::System.CustomMessageBox.MessageBoxButtons.YesNo
            ? global::System.CustomMessageBox.DialogResult.No
            : global::System.CustomMessageBox.DialogResult.OK;
      }

      if (Dispatcher.UIThread.CheckAccess()) {
        // Cannot block the UI thread synchronously to await a modal confirmation;
        // fail safe (No) for YesNo prompts so destructive upstream confirmations never auto-accept.
        _ = Services.Dialogs.Alert(
            string.IsNullOrWhiteSpace(caption) ? "Mission Planner" : caption,
            text ?? "");
        return buttons == global::System.CustomMessageBox.MessageBoxButtons.YesNo
            ? global::System.CustomMessageBox.DialogResult.No
            : global::System.CustomMessageBox.DialogResult.OK;
      }

      if (buttons == global::System.CustomMessageBox.MessageBoxButtons.YesNo) {
        var confirmTask = Dispatcher.UIThread.InvokeAsync(() => Services.Dialogs.Confirm(
            string.IsNullOrWhiteSpace(caption) ? "Mission Planner" : caption,
            text ?? ""));
        // Bounded wait prevents permanent deadlock if a caller ever joins on the UI thread.
        if (confirmTask.Wait(TimeSpan.FromSeconds(60))) {
          return confirmTask.Result
              ? global::System.CustomMessageBox.DialogResult.Yes
              : global::System.CustomMessageBox.DialogResult.No;
        }
        return global::System.CustomMessageBox.DialogResult.No;
      }

      Dispatcher.UIThread.Post(() =>
          _ = Services.Dialogs.Alert(
              string.IsNullOrWhiteSpace(caption) ? "Mission Planner" : caption,
              text ?? ""));
      return global::System.CustomMessageBox.DialogResult.OK;
    } catch {
      return buttons == global::System.CustomMessageBox.MessageBoxButtons.YesNo
          ? global::System.CustomMessageBox.DialogResult.No
          : global::System.CustomMessageBox.DialogResult.OK;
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
