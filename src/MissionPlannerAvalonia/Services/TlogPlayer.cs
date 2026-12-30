using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace MissionPlannerAvalonia.Services;

public class TlogPlayer {
  readonly object _locker = new();

  List<MAVLink.MAVLinkMessage> _packets = new();
  DateTime _start = DateTime.MinValue;
  DateTime _end = DateTime.MinValue;

  Thread? _thread;
  volatile bool _running;
  volatile bool _paused;
  volatile bool _stop;
  int _index;
  double _speed = 1.0;

  public event Action<MAVLink.MAVLinkMessage>? Packet;
  public event Action<double>? Progress;

  public bool IsOpen { get; private set; }

  public bool IsPlaying => _running && !_paused;

  public double Speed {
    get => _speed;
    set => _speed = Math.Clamp(value, 0.1, 10.0);
  }

  public TimeSpan Duration {
    get {
      if (!IsOpen || _packets.Count == 0) {
        return TimeSpan.Zero;
      }

      var d = _end - _start;
      return d < TimeSpan.Zero ? TimeSpan.Zero : d;
    }
  }

  public TimeSpan Position {
    get {
      if (!IsOpen || _packets.Count == 0) {
        return TimeSpan.Zero;
      }

      var i = Math.Min(_index, _packets.Count - 1);
      var t = _packets[i].rxtime - _start;
      return t < TimeSpan.Zero ? TimeSpan.Zero : t;
    }
  }

  public void Open(string tlogPath) {
    Close();

    var packets = new List<MAVLink.MAVLinkMessage>();

    using (var stream = File.Open(tlogPath, FileMode.Open, FileAccess.Read, FileShare.Read)) {
      var parse = new MAVLink.MavlinkParse(true);

      while (stream.Position < stream.Length) {
        MAVLink.MAVLinkMessage? msg;
        try {
          msg = parse.ReadPacket(stream);
        } catch (EndOfStreamException) {
          break;
        } catch {
          continue;
        }

        if (msg == null) {
          continue;
        }

        packets.Add(msg);
      }
    }

    _packets = packets;
    _index = 0;
    _stop = false;
    _paused = false;

    if (packets.Count > 0) {
      _start = packets[0].rxtime;
      _end = packets[packets.Count - 1].rxtime;
      IsOpen = true;
    }
  }

  public void Play() {
    if (!IsOpen) {
      return;
    }

    _paused = false;

    lock (_locker) {
      if (_running) {
        return;
      }

      _stop = false;
      _running = true;
      _thread = new Thread(PlaybackLoop) { IsBackground = true, Name = "TlogPlayer" };
      _thread.Start();
    }
  }

  public void Pause() {
    _paused = true;
  }

  public void Seek(double fraction) {
    var pkts = _packets;
    if (!IsOpen || pkts.Count == 0) {
      return;
    }

    fraction = Math.Clamp(fraction, 0.0, 1.0);
    var target = TimeSpan.FromSeconds(Duration.TotalSeconds * fraction);

    int lo = 0, hi = pkts.Count - 1;
    while (lo < hi) {
      int mid = (lo + hi) >> 1;
      if (pkts[mid].rxtime - _start < target) {
        lo = mid + 1;
      } else {
        hi = mid;
      }
    }

    Volatile.Write(ref _index, lo);
  }

  public void Close() {
    _stop = true;
    _paused = false;

    var t = _thread;
    if (t != null && t.IsAlive && t != Thread.CurrentThread) {
      t.Join(500);
    }

    _thread = null;
    _running = false;
    IsOpen = false;
    _index = 0;
    _packets = new List<MAVLink.MAVLinkMessage>();
  }

  void PlaybackLoop() {
    try {
      long lastProgressTick = 0;
      long paceStartWall = System.Diagnostics.Stopwatch.GetTimestamp();
      DateTime paceStartLog = _packets.Count > 0 ? _packets[Math.Min(Volatile.Read(ref _index), _packets.Count - 1)].rxtime : DateTime.MinValue;
      double paceSpeed = _speed;

      while (!_stop) {
        int idx = Volatile.Read(ref _index);
        if (idx >= _packets.Count) {
          break;
        }
        if (_paused) {
          while (_paused && !_stop) {
            Thread.Sleep(20);
          }
          if (_stop) {
            break;
          }
          idx = Volatile.Read(ref _index);
          if (idx >= _packets.Count) {
            break;
          }
          paceStartWall = System.Diagnostics.Stopwatch.GetTimestamp();
          paceStartLog = _packets[idx].rxtime;
          paceSpeed = _speed;
        }

        var msg = _packets[idx];
        Packet?.Invoke(msg);

        long nowTick = Environment.TickCount64;
        var duration = Duration.TotalSeconds;
        if (duration > 0 && nowTick - lastProgressTick >= 66) {
          lastProgressTick = nowTick;
          Progress?.Invoke(Math.Clamp((msg.rxtime - _start).TotalSeconds / duration, 0.0, 1.0));
        }

        int nextIdx = idx + 1;
        Interlocked.CompareExchange(ref _index, nextIdx, idx);
        if (nextIdx >= _packets.Count) {
          break;
        }

        if (Math.Abs(_speed - paceSpeed) > 1e-6 || Volatile.Read(ref _index) != nextIdx) {
          paceStartWall = System.Diagnostics.Stopwatch.GetTimestamp();
          paceStartLog = _packets[Math.Min(Volatile.Read(ref _index), _packets.Count - 1)].rxtime;
          paceSpeed = _speed;
          continue;
        }

        double targetWallMs = (_packets[nextIdx].rxtime - paceStartLog).TotalMilliseconds / paceSpeed;
        double elapsedWallMs = (System.Diagnostics.Stopwatch.GetTimestamp() - paceStartWall)
            * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        double sleepMs = targetWallMs - elapsedWallMs;
        if (sleepMs >= 5.0) {
          SleepChunked(sleepMs);
        }
      }

      if (!_stop && Volatile.Read(ref _index) >= _packets.Count) {
        Progress?.Invoke(1.0);
      }
    } finally {
      _running = false;
    }
  }

  void SleepChunked(double milliseconds) {
    var remaining = milliseconds;
    while (remaining > 0 && !_stop && !_paused) {
      var chunk = Math.Min(20.0, remaining);
      Thread.Sleep((int)Math.Ceiling(chunk));
      remaining -= chunk;
    }
  }

  public static void ExportKml(string tlogPath, string outKmlPath) {
    var track = new List<(double lat, double lng, double alt, DateTime time)>();

    using (var stream = File.Open(tlogPath, FileMode.Open, FileAccess.Read, FileShare.Read)) {
      var parse = new MAVLink.MavlinkParse(true);

      while (stream.Position < stream.Length) {
        MAVLink.MAVLinkMessage? msg;
        try {
          msg = parse.ReadPacket(stream);
        } catch (EndOfStreamException) {
          break;
        } catch {
          continue;
        }

        if (msg == null || msg.msgid != (uint)MAVLink.MAVLINK_MSG_ID.GLOBAL_POSITION_INT) {
          continue;
        }

        if (msg.data is not MAVLink.mavlink_global_position_int_t gpi) {
          continue;
        }

        var lat = gpi.lat / 1e7;
        var lng = gpi.lon / 1e7;
        var alt = gpi.alt / 1000.0;

        if (lat == 0 && lng == 0) {
          continue;
        }

        track.Add((lat, lng, alt, msg.rxtime));
      }
    }

    DataFlashLog.WriteKmlTrack(track, outKmlPath);
  }
}
