using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DroneCAN;
using MissionPlanner.Utilities;

namespace MissionPlannerAvalonia.ViewModels;

public partial class DroneCANParamsViewModel : ViewModelBase, IDisposable {
  private readonly DroneCanBridge _bridge = new();
  private byte? _node;

  private readonly List<DroneCanParamRow> _all = new();

  public ObservableCollection<DroneCanParamRow> Params { get; } = new();

  public string[] BusOptions { get; } = { "MAVLink CAN1", "MAVLink CAN2" };

  [ObservableProperty]
  private int _selectedBusIndex;

  [ObservableProperty]
  private int _nodeId;

  [ObservableProperty]
  private bool _isConnected;

  [ObservableProperty]
  private bool _isBusy;

  [ObservableProperty]
  private string _status = "Pick a node ID and Connect, then Get Parameters.";

  [ObservableProperty]
  private string _search = "";

  [ObservableProperty]
  private bool _showModifiedOnly;

  public string ConnectLabel => IsConnected ? "Disconnect" : "Connect";

  partial void OnIsConnectedChanged(bool value) => OnPropertyChanged(nameof(ConnectLabel));

  partial void OnSearchChanged(string value) => ApplyFilter();

  partial void OnShowModifiedOnlyChanged(bool value) => ApplyFilter();

  [RelayCommand]
  private void ToggleConnect() {
    if (IsConnected) {
      _bridge.Stop();
      IsConnected = false;
      Status = "Disconnected.";
      return;
    }

    byte bus = (byte)(SelectedBusIndex == 1 ? 2 : 1);
    if (!_bridge.Start(bus)) {
      Status = "Not connected — open the MAVLink link first.";
      return;
    }

    IsConnected = true;
    Status = $"Connected on MAVLink CAN{bus}. Set node ID and Get Parameters.";
  }

  public async Task InitForNodeAsync(byte node) {
    NodeId = node;
    byte bus = (byte)(SelectedBusIndex == 1 ? 2 : 1);
    if (!_bridge.Start(bus)) {
      Status = "Not connected — open the MAVLink link first.";
      return;
    }

    IsConnected = true;
    await GetParameters();
  }

  [RelayCommand]
  private async Task GetParameters() {
    var can = _bridge.Can;
    if (can == null) {
      Status = "Connect first.";
      return;
    }

    if (NodeId is < 1 or > 127) {
      Status = "Node ID must be between 1 and 127.";
      return;
    }

    var node = (byte)NodeId;
    _node = node;
    IsBusy = true;
    Status = $"Requesting parameters from node {node}…";

    List<DroneCAN.DroneCAN.uavcan_protocol_param_GetSet_res> list = new();
    try {
      await Task.Run(() => list = can.GetParameters(node));
    } catch (Exception ex) {
      Status = "Error getting parameters: " + ex.Message;
      IsBusy = false;
      return;
    }

    var favs = Settings.Instance.GetList("fav_params").ToHashSet();

    _all.Clear();
    foreach (var p in list) {
      var name = Encoding.ASCII.GetString(p.name, 0, p.name_len);
      if (string.IsNullOrEmpty(name)) {
        continue;
      }

      _all.Add(new DroneCanParamRow {
        Name = name,
        Value = Convert.ToString(p.value.GetValue(), CultureInfo.InvariantCulture) ?? "",
        OriginalValue = Convert.ToString(p.value.GetValue(), CultureInfo.InvariantCulture) ?? "",
        Min = Convert.ToString(p.min_value.GetValue(), CultureInfo.InvariantCulture) ?? "",
        Max = Convert.ToString(p.max_value.GetValue(), CultureInfo.InvariantCulture) ?? "",
        Default = Convert.ToString(p.default_value.GetValue(), CultureInfo.InvariantCulture) ?? "",
        IsFav = favs.Contains(name),
      });
    }

    _all.Sort((a, b) => a.IsFav != b.IsFav
        ? b.IsFav.CompareTo(a.IsFav)
        : string.CompareOrdinal(a.Name, b.Name));

    ApplyFilter();
    Status = $"Loaded {_all.Count} parameters from node {node}.";
    IsBusy = false;
  }

  [RelayCommand]
  private async Task Write() {
    var can = _bridge.Can;
    if (can == null || _node == null) {
      Status = "Connect and Get Parameters first.";
      return;
    }

    var changed = _all.Where(p => p.IsDirty).ToList();
    if (changed.Count == 0) {
      Status = "No modified parameters to write.";
      return;
    }

    IsBusy = true;
    var node = _node.Value;
    int failed = 0;
    var succeeded = new List<DroneCanParamRow>();

    try {
      await Task.Run(() => {
        foreach (var p in changed) {
          try {
            object value;
            if (double.TryParse(p.Value, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) {
              if (!double.IsFinite(d)) {
                failed++;
                continue;
              }
              value = d;
            } else {
              value = p.Value;
            }
            if (can.SetParameter(node, p.Name, value)) {
              succeeded.Add(p);
            } else {
              failed++;
            }
          } catch {
            failed++;
          }
        }

        if (succeeded.Count > 0) {
          try {
            can.SaveConfig(node);
          } catch {
          }
        }
      });

      foreach (var p in succeeded) {
        p.OriginalValue = p.Value;
      }

      Status = failed == 0
          ? $"Wrote {succeeded.Count} parameter(s) and saved to flash."
          : $"Wrote {succeeded.Count} parameter(s), {failed} failed.";
    } catch (Exception ex) {
      Status = "Write failed: " + ex.Message;
    } finally {
      IsBusy = false;
    }
  }

  [RelayCommand]
  private async Task CommitToFlash() {
    var can = _bridge.Can;
    if (can == null || _node == null) {
      Status = "Connect and Get Parameters first.";
      return;
    }

    IsBusy = true;
    var node = _node.Value;
    bool ok = false;
    await Task.Run(() => {
      try {
        ok = can.SaveConfig(node);
      } catch {
      }
    });
    Status = ok ? "Parameters committed to non-volatile memory." : "Failed to save.";
    IsBusy = false;
  }

  [RelayCommand]
  private async Task ReRequest() => await GetParameters();

  [RelayCommand]
  private async Task Erase() {
    var can = _bridge.Can;
    if (can == null || _node == null) {
      Status = "Connect and Get Parameters first.";
      return;
    }

    var node = _node.Value;
    bool confirmed = await Services.Dialogs.Confirm(
        "Erase Node Parameters?",
        $"Reset ALL parameters on DroneCAN node {node} to factory defaults?");
    if (!confirmed) {
      return;
    }

    IsBusy = true;
    bool ok = false;
    try {
      await Task.Run(() => {
        try {
          ok = can.ExecuteOpCode(node, (byte)DroneCAN.DroneCAN.uavcan_protocol_param_ExecuteOpcode_req
              .UAVCAN_PROTOCOL_PARAM_EXECUTEOPCODE_REQ_OPCODE_ERASE);
        } catch {
        }
      });
      Status = ok ? "Erased parameters to defaults (node restart may be required)." : "Failed to erase.";
    } finally {
      IsBusy = false;
    }
  }

  public void ToggleFav(DroneCanParamRow row) {
    if (row.IsFav) {
      Settings.Instance.AppendList("fav_params", row.Name);
    } else {
      var list = Settings.Instance.GetList("fav_params");
      Settings.Instance.SetList("fav_params", list.Where(s => s != row.Name));
    }

    _all.Sort((a, b) => a.IsFav != b.IsFav
        ? b.IsFav.CompareTo(a.IsFav)
        : string.CompareOrdinal(a.Name, b.Name));
    ApplyFilter();
  }

  public async Task LoadParamFileAsync(string path) {
    Dictionary<string, double> fileParams;
    try {
      fileParams = await Task.Run(() => ParamFile.loadParamFile(path));
    } catch (Exception ex) {
      Status = "Failed to load: " + ex.Message;
      return;
    }

    int loaded = 0;
    foreach (var row in _all) {
      if (fileParams.TryGetValue(row.Name, out var v) && double.IsFinite(v)) {
        row.Value = v.ToString(CultureInfo.InvariantCulture);
        loaded++;
      }
    }

    ApplyFilter();
    Status = $"Loaded {loaded} matching parameter value(s) from file (not yet written).";
  }

  public async Task SaveParamFileAsync(string path) {
    var table = new Hashtable();
    foreach (var row in _all) {
      if (double.TryParse(row.Value, NumberStyles.Any, CultureInfo.InvariantCulture, out var v)
          && double.IsFinite(v)) {
        table[row.Name] = v;
      }
    }

    try {
      await Task.Run(() => ParamFile.SaveParamFile(path, table));
      Status = $"Saved {table.Count} parameter(s) to file.";
    } catch (Exception ex) {
      Status = "Failed to save: " + ex.Message;
    }
  }

  private void ApplyFilter() {
    var search = Search?.Trim() ?? "";
    Regex? rx = null;
    if (search.Length >= 2) {
      try {
        rx = new Regex(search.Replace("*", ".*").Replace("..*", ".*"),
            RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromMilliseconds(200));
      } catch {
        rx = null;
      }
    }

    Params.Clear();
    foreach (var row in _all) {
      if (ShowModifiedOnly && !row.IsDirty) {
        continue;
      }

      try {
        if (rx != null &&
            !rx.IsMatch(row.Name) && !rx.IsMatch(row.Value) && !rx.IsMatch(row.Min) &&
            !rx.IsMatch(row.Max) && !rx.IsMatch(row.Default)) {
          continue;
        }
      } catch (RegexMatchTimeoutException) {
        continue;
      }

      Params.Add(row);
    }
  }

  public void Dispose() => _bridge.Stop();
}

public partial class DroneCanParamRow : ObservableObject {
  [ObservableProperty]
  private string _name = "";

  [ObservableProperty]
  private string _value = "";

  [ObservableProperty]
  private string _min = "";

  [ObservableProperty]
  private string _max = "";

  [ObservableProperty]
  private string _default = "";

  [ObservableProperty]
  private bool _isFav;

  public string OriginalValue { get; set; } = "";

  public bool IsDirty => !string.Equals(Value, OriginalValue, StringComparison.Ordinal);
}
