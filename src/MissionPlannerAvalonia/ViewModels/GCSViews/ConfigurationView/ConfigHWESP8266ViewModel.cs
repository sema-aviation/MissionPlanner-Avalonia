using System;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MissionPlanner;

namespace MissionPlannerAvalonia.ViewModels.GCSViews.ConfigurationView;

public partial class ConfigHWESP8266ViewModel : ViewModelBase, IBackstageLifecycle {
  private const byte _udpBridge = (byte)MAVLink.MAV_COMPONENT.MAV_COMP_ID_UDP_BRIDGE;

  private readonly MAVLinkInterface _comPort = AppState.comPort;

  [ObservableProperty]
  private string _ssid = "";

  [ObservableProperty]
  private string _password = "";

  [ObservableProperty]
  private string _baud = "115200";

  [ObservableProperty]
  private string _channel = "11";

  [ObservableProperty]
  private bool _staMode;

  [ObservableProperty]
  private string _ipSta = "192.168.4.1";

  [ObservableProperty]
  private string _gatewaySta = "192.168.4.1";

  [ObservableProperty]
  private string _subnetSta = "255.255.255.0";

  [ObservableProperty]
  private string _details = "";

  [ObservableProperty]
  private string _status = "";

  [ObservableProperty]
  private bool _isLoaded;

  public string[] ChannelOptions { get; } = {
    "1", "2", "3", "4", "5", "6", "7", "8", "9", "10", "11", "12", "13",
  };

  public string[] BaudOptions { get; } = {
    "9600", "19200", "38400", "57600", "115200", "230400", "460800", "921600",
  };

  public bool IsConnected => _comPort.BaseStream?.IsOpen == true;

  public ConfigHWESP8266ViewModel() {
    Status = IsConnected ? "Ready." : "Not connected.";
  }

  public void OnActivated() {
    if (IsConnected) {
      _ = ActivateSafeAsync();
    } else {
      Status = "Not connected.";
    }
  }

  public void OnDeactivated() { }

  private async Task ActivateSafeAsync() {
    try {
      await Activate();
    } catch (Exception ex) {
      await Dispatcher.UIThread.InvokeAsync(() => Status = "ESP8266 query failed: " + ex.Message);
    }
  }

  private async Task Activate() {
    if (!IsConnected) {
      await Dispatcher.UIThread.InvokeAsync(() => Status = "Not connected.");
      return;
    }

    await AppState.RunMavCommandAsync(() => _comPort.sendPacket(new MAVLink.mavlink_param_request_list_t() {
      target_system = 0,
      target_component = _udpBridge,
    }, _comPort.sysidcurrent, _udpBridge));

    await Task.Delay(2000);

    byte sysid = _comPort.MAV.sysid;
    MAVState? mav;
    try {
      mav = _comPort.MAVlist[sysid, _udpBridge];
    } catch {
      mav = null;
    }

    if (mav == null || !mav.param.ContainsKey("WIFI_SSID1")) {
      await Dispatcher.UIThread.InvokeAsync(() => {
        IsLoaded = false;
        Status = "No ESP8266 / UDP-bridge component responded.";
      });
      return;
    }

    string ssid = UnpackString(mav.param, "WIFI_SSID");
    string password = UnpackString(mav.param, "WIFI_PASSWORD");
    string baud = SafeParam(mav.param, "UART_BAUDRATE", "115200");
    string channel = SafeParam(mav.param, "WIFI_CHANNEL", "11");

    string debugEnabled = SafeParam(mav.param, "DEBUG_ENABLED", "0");
    string wifiMode = SafeParam(mav.param, "WIFI_MODE", "0");
    string wifiIpAddress = UnpackIp(mav.param, "WIFI_IPADDRESS");
    string wifiUdpHport = SafeParam(mav.param, "WIFI_UDP_HPORT", "0");
    string wifiUdpCport = SafeParam(mav.param, "WIFI_UDP_CPORT", "0");

    string ipSta = UnpackIp(mav.param, "WIFI_IPSTA");
    string gatewaySta = UnpackIp(mav.param, "WIFI_GATEWAYSTA");
    string subnetSta = UnpackIp(mav.param, "WIFI_SUBNET_STA");

    string details = string.Format(
      CultureInfo.InvariantCulture,
      "DEBUG_ENABLED {0},\n" +
      "WIFI_MODE {1},\n" +
      "WIFI_IPADDRESS {2},\n" +
      "WIFI_UDP_HPORT {3},\n" +
      "WIFI_UDP_CPORT {4},\n" +
      "WIFI_IPSTA {5},\n" +
      "WIFI_GATEWAYSTA {6},\n" +
      "WIFI_SUBNET_STA {7}\n",
      debugEnabled, wifiMode, wifiIpAddress, wifiUdpHport, wifiUdpCport,
      ipSta, gatewaySta, subnetSta);

    await Dispatcher.UIThread.InvokeAsync(() => {
      Ssid = ssid;
      Password = password;
      Baud = baud;
      Channel = channel;
      IpSta = ipSta;
      GatewaySta = gatewaySta;
      SubnetSta = subnetSta;
      StaMode = wifiMode != "0";
      Details = details;
      IsLoaded = true;
      Status = "";
    });
  }

  private static string SafeParam(MAVLink.MAVLinkParamList param, string name, string fallback) =>
      param.ContainsKey(name) ? param[name].ToString() : fallback;

  private static string UnpackString(MAVLink.MAVLinkParamList param, string prefix) {
    var sb = new StringBuilder();
    for (int i = 1; i <= 4; i++) {
      var key = prefix + i.ToString(CultureInfo.InvariantCulture);
      if (param.ContainsKey(key) && param[key].data != null) {
        sb.Append(Encoding.ASCII.GetString(param[key].data));
      }
    }
    return sb.ToString().TrimEnd('\0');
  }

  private static string UnpackIp(MAVLink.MAVLinkParamList param, string name) {
    if (!param.ContainsKey(name)) {
      return "0.0.0.0";
    }
    return new IPAddress(BitConverter.GetBytes((int)param[name])).ToString();
  }

  private static bool TryParseIpv4(string text, out uint value) {
    value = 0;
    if (!IPAddress.TryParse(text?.Trim(), out var ip)
        || ip.AddressFamily != AddressFamily.InterNetwork) {
      return false;
    }
    var bytes = ip.GetAddressBytes();
    if (bytes.Length != 4) {
      return false;
    }
    value = BitConverter.ToUInt32(bytes, 0);
    return true;
  }

  private static byte[] StringToByteArray(string input, int start, int length) {
    var ans = Encoding.ASCII.GetBytes(input ?? "");
    Array.Resize(ref ans, start + length);
    byte[] dst = new byte[length];
    Array.ConstrainedCopy(ans, start, dst, 0, length);
    return dst;
  }

  private void SetU32(string name, string source, int start) {
    _comPort.setParam((byte)_comPort.sysidcurrent, _udpBridge, name,
      BitConverter.ToUInt32(StringToByteArray(source, start, 4), 0));
  }

  [RelayCommand]
  private async Task Save() {
    if (!IsConnected) {
      Status = "Not connected.";
      return;
    }

    if (!int.TryParse(Channel, NumberStyles.Integer, CultureInfo.InvariantCulture, out int ch)
        || !int.TryParse(Baud, NumberStyles.Integer, CultureInfo.InvariantCulture, out int baud)
        || !TryParseIpv4(IpSta, out uint ipSta)
        || !TryParseIpv4(GatewaySta, out uint gwSta)
        || !TryParseIpv4(SubnetSta, out uint subSta)) {
      Status = "Invalid channel, baud rate, or IPv4 address.";
      return;
    }

    bool confirmed = await Services.Dialogs.Confirm(
        "Save and Reboot ESP8266?",
        "Write WiFi settings to the ESP8266 bridge and reboot it? Active WiFi telemetry will temporarily disconnect.");
    if (!confirmed) {
      return;
    }

    Status = "Saving…";
    bool pass = await AppState.RunMavCommandAsync(() => {
      try {
        _comPort.setParam((byte)_comPort.sysidcurrent, _udpBridge, "WIFI_CHANNEL", ch);
        _comPort.setParam((byte)_comPort.sysidcurrent, _udpBridge, "UART_BAUDRATE", baud);

        SetU32("WIFI_SSID1", Ssid, 0);
        SetU32("WIFI_SSID2", Ssid, 4);
        SetU32("WIFI_SSID3", Ssid, 8);
        SetU32("WIFI_SSID4", Ssid, 12);

        SetU32("WIFI_PASSWORD1", Password, 0);
        SetU32("WIFI_PASSWORD2", Password, 4);
        SetU32("WIFI_PASSWORD3", Password, 8);
        SetU32("WIFI_PASSWORD4", Password, 12);

        SetU32("WIFI_SSIDSTA1", Ssid, 0);
        SetU32("WIFI_SSIDSTA2", Ssid, 4);
        SetU32("WIFI_SSIDSTA3", Ssid, 8);
        SetU32("WIFI_SSIDSTA4", Ssid, 12);

        SetU32("WIFI_PWDSTA1", Password, 0);
        SetU32("WIFI_PWDSTA2", Password, 4);
        SetU32("WIFI_PWDSTA3", Password, 8);
        SetU32("WIFI_PWDSTA4", Password, 12);

        _comPort.setParam((byte)_comPort.sysidcurrent, _udpBridge, "WIFI_IPSTA", ipSta);
        _comPort.setParam((byte)_comPort.sysidcurrent, _udpBridge, "WIFI_GATEWAYSTA", gwSta);
        _comPort.setParam((byte)_comPort.sysidcurrent, _udpBridge, "WIFI_SUBNET_STA", subSta);

        _comPort.setParam((byte)_comPort.sysidcurrent, _udpBridge, "WIFI_MODE", StaMode ? 1 : 0);

        bool ok = _comPort.doCommand((byte)_comPort.sysidcurrent, _udpBridge,
          MAVLink.MAV_CMD.PREFLIGHT_STORAGE, 1, 0, 0, 0, 0, 0, 0);
        ok = ok & _comPort.doCommand((byte)_comPort.sysidcurrent, _udpBridge,
          MAVLink.MAV_CMD.PREFLIGHT_REBOOT_SHUTDOWN, 0, 1, 0, 0, 0, 0, 0);
        return ok;
      } catch {
        return false;
      }
    });

    Status = pass ? "Programmed OK." : "Error setting parameter.";
  }

  [RelayCommand]
  private async Task ResetDefaults() {
    if (!IsConnected) {
      Status = "Not connected.";
      return;
    }

    bool confirmed = await Services.Dialogs.Confirm(
        "Reset ESP8266 to Defaults?",
        "Erase all ESP8266 WiFi settings and restore factory defaults?");
    if (!confirmed) {
      return;
    }

    Status = "Resetting to defaults…";
    bool pass = await AppState.RunMavCommandAsync(() => {
      try {
        if (!_comPort.doCommand((byte)_comPort.sysidcurrent, _udpBridge,
          MAVLink.MAV_CMD.PREFLIGHT_STORAGE, 2, 0, 0, 0, 0, 0, 0)) {
          return false;
        }
        return _comPort.doCommand((byte)_comPort.sysidcurrent, _udpBridge,
          MAVLink.MAV_CMD.PREFLIGHT_STORAGE, 1, 0, 0, 0, 0, 0, 0);
      } catch {
        return false;
      }
    });

    if (pass) {
      await ActivateSafeAsync();
      Status = "Programmed OK.";
    } else {
      Status = "Error setting parameter.";
    }
  }
}
