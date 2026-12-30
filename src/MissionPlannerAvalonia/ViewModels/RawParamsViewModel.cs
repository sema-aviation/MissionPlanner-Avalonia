using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MissionPlanner;
using MissionPlanner.Utilities;

namespace MissionPlannerAvalonia.ViewModels;

public partial class RawParamsViewModel : ViewModelBase, IDisposable {
  private static readonly HashSet<string> _protectedFileParams = new(StringComparer.OrdinalIgnoreCase) {
    "SYSID_SW_MREV",
    "WP_TOTAL",
    "CMD_TOTAL",
    "FENCE_TOTAL",
    "SYS_NUM_RESETS",
    "ARSPD_OFFSET",
    "GND_ABS_PRESS",
    "GND_TEMP",
    "CMD_INDEX",
    "LOG_LASTFILE",
    "FORMAT_VERSION",
  };

  private readonly MAVLinkInterface _comPort = AppState.comPort;
  private readonly DispatcherTimer _searchDebounce;
  private readonly List<ParamRow> _all = new();
  private bool _disposed;

  [ObservableProperty]
  private ObservableCollection<ParamRow> _params = new();

  public ObservableCollection<string> Categories { get; } = new() { "All" };

  [ObservableProperty]
  private string _selectedCategory = "All";

  [ObservableProperty]
  private string _searchText = "";

  [ObservableProperty]
  private bool _showModifiedOnly;

  [ObservableProperty]
  private bool _showNonDefaultOnly;

  [ObservableProperty]
  private bool _hasDefaults;

  [ObservableProperty]
  private string _status = "Not connected. Use Load from file / Load Demo to preview, or connect a vehicle.";

  public bool IsConnected => _comPort.BaseStream?.IsOpen == true;
  public bool IsOffline => !IsConnected;

  public RawParamsViewModel() {
    _searchDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
    _searchDebounce.Tick += (_, _) => {
      try {
        _searchDebounce.Stop();
        ApplyFilter();
      } catch {
      }
    };
    AppState.ConnectionChanged += OnConnectionChanged;
    if (IsConnected && _comPort.MAV.param.Count > 0) {
      _ = LoadFromMavAsync();
    } else if (!IsConnected && System.IO.File.Exists(CacheFilePath)) {
      _ = LoadSnapshotFileAsync(CacheFilePath);
    }
  }

  private void OnConnectionChanged() {
    if (_disposed) {
      return;
    }
    Dispatcher.UIThread.Post(() => {
      if (_disposed) {
        return;
      }
      OnPropertyChanged(nameof(IsConnected));
      OnPropertyChanged(nameof(IsOffline));
      if (IsConnected && _comPort.MAV.param.Count > 0) {
        _ = LoadFromMavAsync();
      }
    });
  }

  partial void OnSearchTextChanged(string value) {
    _searchDebounce.Stop();
    _searchDebounce.Start();
  }

  partial void OnSelectedCategoryChanged(string value) => ApplyFilter();

  partial void OnShowModifiedOnlyChanged(bool value) => ApplyFilter();

  partial void OnShowNonDefaultOnlyChanged(bool value) => ApplyFilter();

  [RelayCommand]
  private async Task Refresh() {
    if (!IsConnected) {
      await Services.Dialogs.Alert("Refresh parameters", "Not connected — cannot fetch params.");
      return;
    }

    try {
      await AppState.RunMavCommandAsync(() => {
        try {
          _comPort.getParamListMavftp(_comPort.MAV.sysid, _comPort.MAV.compid);
        } catch {
          _comPort.getParamList();
        }
      });
      await LoadFromMavAsync();
      Status = $"Loaded {_all.Count} parameters.";
      await Services.Dialogs.Alert("Refresh parameters", $"Loaded {_all.Count} parameters.");
    } catch (Exception ex) {
      await Services.Dialogs.Alert("Refresh failed", ex.Message);
    }
  }

  [RelayCommand]
  [Obsolete]
  private async Task Write() {
    var dirty = _all.Where(r => r.IsDirty).ToList();
    if (dirty.Count == 0) {
      await Services.Dialogs.Alert("Write parameters", "No changes to write.");
      return;
    }

    var pending = new List<(ParamRow row, double val)>();
    var warnings = new List<string>();
    var summary = new System.Text.StringBuilder();
    foreach (var r in dirty) {
      if (r.IsReadOnly) {
        await Services.Dialogs.Alert("Read-only parameter",
            $"{r.Name} is marked ReadOnly in metadata and will not be written.");
        return;
      }
      if (!TryEval(r.ValueText, out var v)) {
        await Services.Dialogs.Alert("Invalid value",
            $"\"{r.ValueText}\" is not a valid value for {r.Name}.");
        return;
      }
      if (r.HasRange && (v < r.Min || v > r.Max)) {
        warnings.Add($"{r.Name}={v.ToString(CultureInfo.InvariantCulture)} (range {r.Min}..{r.Max})");
      }
      pending.Add((r, v));
    }

    // Write *_ENABLE parameters first (matching upstream SortENABLE()).
    pending.Sort((a, b) => {
      bool ae = a.row.Name.EndsWith("_ENABLE", StringComparison.OrdinalIgnoreCase);
      bool be = b.row.Name.EndsWith("_ENABLE", StringComparison.OrdinalIgnoreCase);
      if (ae != be) {
        return ae ? -1 : 1;
      }
      return string.Compare(a.row.Name, b.row.Name, StringComparison.OrdinalIgnoreCase);
    });

    foreach (var (row, val) in pending.Take(25)) {
      summary.AppendLine(
          $"{row.Name}: {row.CurrentValue.ToString(CultureInfo.InvariantCulture)} -> {val.ToString(CultureInfo.InvariantCulture)}");
    }
    if (pending.Count > 25) {
      summary.AppendLine($"… and {pending.Count - 25} more");
    }
    if (warnings.Count > 0) {
      summary.AppendLine();
      summary.AppendLine("WARNING — out of metadata range:");
      foreach (var w in warnings.Take(10)) {
        summary.AppendLine("  " + w);
      }
    }

    bool confirmed = await Services.Dialogs.Confirm(
        $"Write {pending.Count} parameter(s)?",
        summary.ToString().TrimEnd());
    if (!confirmed) {
      return;
    }

    if (!IsConnected) {
      foreach (var (row, val) in pending) {
        if (_comPort.MAV.param.ContainsKey(row.Name)) {
          _comPort.MAV.param[row.Name].Value = val;
        }
        row.SetCurrent(val);
      }
      Status = $"Staged {pending.Count} offline change(s).";
      await Services.Dialogs.Alert("Write parameters",
          $"Not connected — staged {pending.Count} change(s) into the in-memory list.");
      return;
    }

    int ok = 0;
    bool reboot = false;
    var fw = _comPort.MAV.cs.firmware.ToString();
    try {
      foreach (var (row, val) in pending) {
        var name = row.Name;
        bool wrote = await AppState.RunMavCommandAsync(() => _comPort.setParam(name, val, true));
        if (wrote) {
          row.SetCurrent(val);
          ok++;
          try {
            reboot |= ParameterMetaDataRepository.GetParameterRebootRequired(name, fw);
          } catch {
          }
        }
      }
    } catch (Exception ex) {
      ApplyFilter();
      Status = $"Write failed after {ok}/{pending.Count}.";
      await Services.Dialogs.Alert("Write failed",
          $"Wrote {ok}/{pending.Count} before error: {ex.Message}");
      return;
    }

    ApplyFilter();
    Status = $"Wrote {ok}/{pending.Count} parameter(s).";
    if (ok == pending.Count) {
      await Services.Dialogs.Alert("Write parameters",
          $"Wrote {ok} parameter(s)."
          + (reboot ? "\n\nA reboot is required for some changes to take effect." : ""));
    } else {
      await Services.Dialogs.Alert("Write parameters",
          $"Wrote {ok} of {pending.Count}. The rest were not acknowledged — try again.");
    }
  }

  [RelayCommand]
  [Obsolete]
  private async Task ResetToDefault() {
    if (!IsConnected) {
      await Services.Dialogs.Alert("Reset to Default", "Not connected — cannot reset parameters.");
      return;
    }
    bool confirm = await Services.Dialogs.Confirm(
        "Reset All Parameters to Default?",
        "WARNING: This resets ALL autopilot parameters (including calibrations and failsafes) to factory defaults and reboots the vehicle. Continue?");
    if (!confirm) {
      return;
    }
    try {
      await AppState.RunMavCommandAsync(() => {
        if (_comPort.MAV.param.ContainsKey("FORMAT_VERSION")) {
          _comPort.setParam("FORMAT_VERSION", 0, true);
        } else if (_comPort.MAV.param.ContainsKey("SYSID_SW_MREV")) {
          _comPort.setParam("SYSID_SW_MREV", 0, true);
        }
        _comPort.doCommand(_comPort.MAV.sysid, _comPort.MAV.compid,
            MAVLink.MAV_CMD.PREFLIGHT_REBOOT_SHUTDOWN, 1, 0, 0, 0, 0, 0, 0);
      });
      Status = "Reset-to-default and reboot command sent.";
      await Services.Dialogs.Alert("Reset to Default",
          "Factory reset and reboot sent. Reconnect after the autopilot restarts.");
    } catch (Exception ex) {
      await Services.Dialogs.Alert("Reset failed", ex.Message);
    }
  }

  [RelayCommand]
  private async Task Commit() {
    if (!IsConnected) {
      await Services.Dialogs.Alert("Commit to flash", "Not connected — cannot commit to flash.");
      return;
    }
    try {
      await AppState.RunMavCommandAsync(() => _comPort.doCommand(
          _comPort.MAV.sysid, _comPort.MAV.compid, MAVLink.MAV_CMD.PREFLIGHT_STORAGE,
          1, 0, 0, 0, 0, 0, 0));
      Status = "Commit-to-flash sent.";
      await Services.Dialogs.Alert("Commit to flash", "Commit-to-flash command sent.");
    } catch (Exception ex) {
      await Services.Dialogs.Alert("Commit failed", ex.Message);
    }
  }

  [RelayCommand]
  private void LoadDemo() {
    LoadFrom(
        new[]
        {
                MakeRow("ARMING_CHECK", 1, 1),
                MakeRow("BATT_CAPACITY", 5000, 3300),
                MakeRow("FENCE_ENABLE", 0, 0),
                MakeRow("RTL_ALT", 3000, 1500),
                MakeRow("WPNAV_SPEED", 500, 1000),
                MakeRow("ATC_RAT_RLL_P", 0.135, 0.135),
        }
    );
    Status = $"Loaded {_all.Count} demo parameters (edit a value → Write).";
  }

  public void LoadParamFile(string path) => MergeFromFile(path, compareOnly: false);

  public void CompareParamFile(string path) => MergeFromFile(path, compareOnly: true);

  public void SaveParamFile(string path) {
    var table = new Hashtable();
    foreach (var r in _all) {
      table[r.Name] = r.CurrentValue;
    }
    try {
      ParamFile.SaveParamFile(path, table);
      _ = Services.Dialogs.Alert("Save parameters",
          $"Saved {table.Count} parameters to {System.IO.Path.GetFileName(path)}.");
    } catch (Exception ex) {
      _ = Services.Dialogs.Alert("Save failed", ex.Message);
    }
  }

  public static string CacheFilePath {
    get {
      var dir = Services.AppPaths.CacheRoot;
      System.IO.Directory.CreateDirectory(dir);
      return System.IO.Path.Combine(dir, "last_params.param");
    }
  }

  public static void SaveSnapshot(MAVLinkInterface comPort) {
    try {
      if (comPort?.MAV?.param == null || comPort.MAV.param.Count == 0) {
        return;
      }
      var table = new Hashtable();
      foreach (var p in comPort.MAV.param.ToArray()) {
        table[p.Name] = p.Value;
      }
      ParamFile.SaveParamFile(CacheFilePath, table);
    } catch {

    }
  }

  private async Task LoadSnapshotFileAsync(string path) {
    try {
      var fw = _comPort.MAV.cs.firmware.ToString();
      var favs = Settings.Instance.GetList("fav_params").ToHashSet();
      var rows = await Task.Run(() => {
        var fileParams = ParamFile.loadParamFile(path);
        return fileParams.OrderBy(k => k.Key)
            .Select(p => BuildRow(p.Key, p.Value, null, fw, favs))
            .ToList();
      });
      if (_disposed || rows.Count == 0) {
        return;
      }
      LoadFrom(rows);
      Dispatcher.UIThread.Post(() =>
          Status = $"Offline: {_all.Count} parameters from the last connected session. Connect to edit/write.");
    } catch (Exception ex) {
      Dispatcher.UIThread.Post(() => Status = "Snapshot load failed: " + ex.Message);
    }
  }

  internal static bool IsProtectedParam(string name) => _protectedFileParams.Contains(name);

  private void MergeFromFile(string path, bool compareOnly) {
    Dictionary<string, double> fileParams;
    try {
      fileParams = ParamFile.loadParamFile(path);
    } catch (Exception ex) {
      _ = Services.Dialogs.Alert("Load failed", ex.Message);
      return;
    }

    int matched = 0,
        differing = 0,
        skipped = 0;
    foreach (var r in _all) {
      if (!fileParams.TryGetValue(r.Name, out var fv)) {
        continue;
      }
      if (IsProtectedParam(r.Name) || r.IsReadOnly) {
        skipped++;
        continue;
      }
      if (!double.IsFinite(fv)) {
        continue;
      }
      matched++;
      if (fv != r.CurrentValue) {
        differing++;
        r.ValueText = fv.ToString(CultureInfo.InvariantCulture);
      }
    }

    if (compareOnly) {
      ShowModifiedOnly = true;
    }
    ApplyFilter();
    string skipNote = skipped > 0 ? $" ({skipped} board/calibration param(s) skipped for safety)" : "";
    Status = $"{System.IO.Path.GetFileName(path)}: {differing} differing of {matched} matched{skipNote}.";
    _ = Services.Dialogs.Alert(compareOnly ? "Compare parameters" : "Load parameters",
        compareOnly
            ? $"{System.IO.Path.GetFileName(path)}: {differing} differing of {matched} matched{skipNote} (showing modified). Write to apply."
            : $"{System.IO.Path.GetFileName(path)}: staged {differing} change(s) of {matched} matched param(s){skipNote}. Write to apply.");
  }

  public void PersistFavs() {
    var favs = _all.Where(r => r.Fav).Select(r => r.Name).ToList();
    Settings.Instance.SetList("fav_params", favs);
  }

  private async Task LoadFromMavAsync() {
    try {
      var fw = _comPort.MAV.cs.firmware.ToString();
      var favs = Settings.Instance.GetList("fav_params").ToHashSet();
      var snapshot = _comPort.MAV.param.ToArray();
      var rows = await Task.Run(() =>
          snapshot.Select(p => BuildRow(p.Name, p.Value, p.default_value, fw, favs)).ToList());
      if (_disposed) {
        return;
      }
      LoadFrom(rows);
      Dispatcher.UIThread.Post(() => Status = $"Connected: {rows.Count} parameters loaded.");
    } catch {
    }
  }

  private ParamRow BuildRow(string name, double value, double? def, string fw, HashSet<string> favs) {
    string units = Meta(name, ParameterMetaDataConstants.Units, fw);
    string range = Meta(name, ParameterMetaDataConstants.Range, fw);
    string values = Meta(name, ParameterMetaDataConstants.Values, fw);
    string desc = Meta(name, ParameterMetaDataConstants.Description, fw);
    bool isReadOnly = string.Equals(
        Meta(name, ParameterMetaDataConstants.ReadOnly, fw),
        "True",
        StringComparison.OrdinalIgnoreCase);
    string opts = (range + "\n" + values.Replace(",", "\n")).Trim();

    double min = double.MinValue,
        max = double.MaxValue;
    bool hasRange = false;
    try {
      hasRange = ParameterMetaDataRepository.GetParameterRange(name, ref min, ref max, fw);
    } catch {
    }

    return new ParamRow(name, value, def, units, opts, desc, min, max, hasRange, isReadOnly) {
      Fav = favs.Contains(name),
    };
  }

  private ParamRow MakeRow(string name, double value, double? def) {
    var fw = _comPort.MAV.cs.firmware.ToString();
    var favs = Settings.Instance.GetList("fav_params").ToHashSet();
    return BuildRow(name, value, def, fw, favs);
  }

  private void LoadFrom(IEnumerable<ParamRow> rows) {
    void Apply() {
      _all.Clear();
      _all.AddRange(rows);
      HasDefaults = _all.Any(r => r.DefaultValue.HasValue);
      Sort();
      RebuildCategories();
      ApplyFilter();
    }
    if (Dispatcher.UIThread.CheckAccess()) {
      Apply();
    } else {
      Dispatcher.UIThread.Post(Apply);
    }
  }

  private void Sort() {
    _all.Sort(
        (a, b) => {
          if (a.Fav != b.Fav) {
            return a.Fav ? -1 : 1;
          }
          return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        }
    );
  }

  private void RebuildCategories() {
    var prefixes = _all
        .Select(r => r.Prefix)
        .Where(p => p.Length > 0)
        .Distinct()
        .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
        .ToList();
    Categories.Clear();
    Categories.Add("All");
    foreach (var p in prefixes) {
      Categories.Add(p);
    }
    SelectedCategory = "All";
  }

  private void ApplyFilter() {
    var q = SearchText?.Trim() ?? "";
    var cat = SelectedCategory ?? "All";
    var filtered = new List<ParamRow>(_all.Count);
    foreach (var r in _all) {
      if (q.Length >= 2
          && !r.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
          && !r.Description.Contains(q, StringComparison.OrdinalIgnoreCase)
          && !r.Options.Contains(q, StringComparison.OrdinalIgnoreCase)
          && !r.Units.Contains(q, StringComparison.OrdinalIgnoreCase)) {
        continue;
      }
      if (cat != "All" && r.Prefix != cat) {
        continue;
      }
      if (ShowModifiedOnly && !r.IsDirty) {
        continue;
      }
      if (ShowNonDefaultOnly && !r.IsNonDefault) {
        continue;
      }
      filtered.Add(r);
    }
    Params = new ObservableCollection<ParamRow>(filtered);
  }

  public void Dispose() {
    if (_disposed) {
      return;
    }
    _disposed = true;
    _searchDebounce.Stop();
    AppState.ConnectionChanged -= OnConnectionChanged;
  }

  private static string Meta(string name, string key, string fw) {
    try {
      return ParameterMetaDataRepository.GetParameterMetaData(name, key, fw) ?? "";
    } catch {
      return "";
    }
  }

  private static bool TryEval(string? text, out double value) {
    value = 0;
    if (string.IsNullOrWhiteSpace(text)) {
      return false;
    }
    try {
      value = new org.mariuszgromada.math.mxparser.Expression(text).calculate();
      return !double.IsNaN(value) && !double.IsInfinity(value);
    } catch {
      return false;
    }
  }
}

public partial class ParamRow : ObservableObject {
  public ParamRow(
      string name,
      double current,
      double? def,
      string units,
      string options,
      string description,
      double min,
      double max,
      bool hasRange = false,
      bool isReadOnly = false
  ) {
    Name = name;
    _currentValue = current;
    _valueText = current.ToString(CultureInfo.InvariantCulture);
    DefaultValue = def;
    Units = units;
    Options = options;
    Description = description;
    Min = min;
    Max = max;
    HasRange = hasRange;
    IsReadOnly = isReadOnly;
    var us = name.IndexOf('_');
    Prefix = us > 0 ? name.Substring(0, us) : name;
  }

  public string Name { get; }
  public string Prefix { get; }
  public string Units { get; }
  public string Options { get; }
  public string Description { get; }
  public double Min { get; }
  public double Max { get; }
  public bool HasRange { get; }
  public bool IsReadOnly { get; }
  public double? DefaultValue { get; }

  public string DefaultText =>
      DefaultValue.HasValue ? DefaultValue.Value.ToString(CultureInfo.InvariantCulture) : "";

  [ObservableProperty]
  private double _currentValue;

  [ObservableProperty]
  private string _valueText;

  [ObservableProperty]
  private bool _fav;

  public bool IsDirty {
    get {
      if (double.TryParse(ValueText, NumberStyles.Any, CultureInfo.InvariantCulture, out var v)) {
        return v != CurrentValue;
      }
      return ValueText != CurrentValue.ToString(CultureInfo.InvariantCulture);
    }
  }

  public string DirtyFlag => IsDirty ? "●" : "";

  public bool IsNonDefault => DefaultValue.HasValue && DefaultValue.Value != CurrentValue;

  partial void OnValueTextChanged(string value) {
    OnPropertyChanged(nameof(IsDirty));
    OnPropertyChanged(nameof(DirtyFlag));
  }

  public void SetCurrent(double v) {
    CurrentValue = v;
    ValueText = v.ToString(CultureInfo.InvariantCulture);
    OnPropertyChanged(nameof(IsDirty));
    OnPropertyChanged(nameof(DirtyFlag));
    OnPropertyChanged(nameof(IsNonDefault));
  }
}
