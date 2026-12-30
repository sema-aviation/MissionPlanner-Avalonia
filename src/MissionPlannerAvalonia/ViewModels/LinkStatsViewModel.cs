using System;
using System.Globalization;
using System.Threading;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using MissionPlanner;

namespace MissionPlannerAvalonia.ViewModels;

public partial class LinkStatsViewModel : ViewModelBase, IDisposable {
  private readonly MAVLinkInterface _mav = AppState.comPort;
  private readonly DispatcherTimer _timer;

  private long _rxBytes;
  private long _txBytes;
  private long _packetsLost;
  private long _packetsReceived;

  private readonly IDisposable? _rxSub;
  private readonly IDisposable? _txSub;
  private readonly IDisposable? _lostSub;
  private readonly IDisposable? _recvSub;

  private DateTime? _connectedSince;

  [ObservableProperty]
  private string _rxRate = "0 B/s";

  [ObservableProperty]
  private string _txRate = "0 B/s";

  [ObservableProperty]
  private string _packetCount = "0";

  [ObservableProperty]
  private string _packetsLostText = "0";

  [ObservableProperty]
  private string _linkQuality = "—";

  [ObservableProperty]
  private string _timeConnected = "00:00:00";

  [ObservableProperty]
  private string _status = "";

  public LinkStatsViewModel() {

    _rxSub = _mav.BytesReceived.Subscribe(new ActionObserver(n => Interlocked.Add(ref _rxBytes, n)));
    _txSub = _mav.BytesSent.Subscribe(new ActionObserver(n => Interlocked.Add(ref _txBytes, n)));
    _lostSub = _mav.WhenPacketLost.Subscribe(new ActionObserver(n => Interlocked.Add(ref _packetsLost, n)));
    _recvSub = _mav.WhenPacketReceived.Subscribe(new ActionObserver(n => Interlocked.Add(ref _packetsReceived, n)));

    _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
    _timer.Tick += (_, _) => {
      try {
        Tick();
      } catch {
      }
    };
    _timer.Start();
    Tick();
  }

  private void Tick() {

    long rx = Interlocked.Exchange(ref _rxBytes, 0);
    long tx = Interlocked.Exchange(ref _txBytes, 0);
    RxRate = Format(rx);
    TxRate = Format(tx);

    PacketCount = _mav.packetcount.ToString(CultureInfo.InvariantCulture);

    long lost = Interlocked.Read(ref _packetsLost);
    long recv = Interlocked.Read(ref _packetsReceived);
    PacketsLostText = lost.ToString(CultureInfo.InvariantCulture);

    long total = lost + recv;
    LinkQuality = total > 0
        ? (100.0 * recv / total).ToString("0.0", CultureInfo.InvariantCulture) + " %"
        : "—";

    bool connected = _mav.BaseStream?.IsOpen == true;
    Status = connected ? "Connected" : "Disconnected";
    if (connected) {
      _connectedSince ??= DateTime.UtcNow;
      TimeConnected = (DateTime.UtcNow - _connectedSince.Value).ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);
    } else {
      _connectedSince = null;
      TimeConnected = "00:00:00";
    }
  }

  private static string Format(long bytesPerSec) {
    if (bytesPerSec >= 1024 * 1024) {
      return (bytesPerSec / 1024.0 / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " MB/s";
    }
    if (bytesPerSec >= 1024) {
      return (bytesPerSec / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " KB/s";
    }
    return bytesPerSec.ToString(CultureInfo.InvariantCulture) + " B/s";
  }

  public void Dispose() {
    _timer.Stop();
    _rxSub?.Dispose();
    _txSub?.Dispose();
    _lostSub?.Dispose();
    _recvSub?.Dispose();
  }

  private sealed class ActionObserver : IObserver<int> {
    private readonly Action<int> _onNext;
    public ActionObserver(Action<int> onNext) => _onNext = onNext;
    public void OnNext(int value) => _onNext(value);
    public void OnError(Exception error) { }
    public void OnCompleted() { }
  }
}
