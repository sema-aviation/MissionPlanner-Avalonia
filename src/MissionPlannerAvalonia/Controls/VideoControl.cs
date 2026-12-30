using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using LibVLCSharp.Avalonia;
using LibVLCSharp.Shared;

namespace MissionPlannerAvalonia.Controls;

public class VideoControl : UserControl, IDisposable {
  private readonly VideoView _videoView;
  private readonly object _vlcLock = new();
  private LibVLCSharp.Shared.LibVLC? _libVlc;
  private MediaPlayer? _mediaPlayer;
  private bool _isAvailable;
  private bool _disposed;
  private string _status = "video not started";
  private string? _currentMrl;

  public VideoControl() {
    _videoView = new VideoView();
    Content = _videoView;
    InitializeCore();
  }

  public bool IsAvailable => _isAvailable;

  public string Status => _status;

  public void Play(string mrl) {
    if (string.IsNullOrWhiteSpace(mrl)) {
      _status = "no source set";
      return;
    }

    lock (_vlcLock) {
      if (_disposed || !_isAvailable || _libVlc is null || _mediaPlayer is null) {
        return;
      }

      try {
        using var media = new Media(_libVlc, mrl, FromType.FromLocation);
        _mediaPlayer.Play(media);
        _currentMrl = mrl;
        _status = $"playing: {mrl}";
      } catch (Exception ex) {
        _status = $"play failed: {ex.Message}";
      }
    }
  }

  public void Stop() {
    if (_disposed || !_isAvailable) {
      return;
    }

    _status = "stopped";
    _ = Task.Run(() => {
      lock (_vlcLock) {
        if (_disposed || _mediaPlayer is null) {
          return;
        }
        try {
          _mediaPlayer.Stop();
        } catch {
        }
      }
    });
  }

  public bool TryRecord(string outPath) {
    if (string.IsNullOrWhiteSpace(outPath) || string.IsNullOrWhiteSpace(_currentMrl)) {
      _status = "record unavailable: no active source";
      return false;
    }

    lock (_vlcLock) {
      if (_disposed || !_isAvailable || _libVlc is null || _mediaPlayer is null) {
        return false;
      }

      try {
        var escaped = outPath.Replace("\\", "\\\\").Replace("'", "\\'");
        var sout = $":sout=#duplicate{{dst=display,dst=std{{access=file,mux=ts,dst='{escaped}'}}}}";
        using var media = new Media(_libVlc, _currentMrl, FromType.FromLocation);
        media.AddOption(sout);
        media.AddOption(":sout-keep");
        _mediaPlayer.Play(media);
        _status = $"recording: {outPath}";
        return true;
      } catch (Exception ex) {
        _status = $"record failed: {ex.Message}";
        return false;
      }
    }
  }

  public void Snapshot(string outPath) {
    lock (_vlcLock) {
      if (_disposed || !_isAvailable || _mediaPlayer is null) {
        return;
      }

      try {
        _mediaPlayer.TakeSnapshot(0, outPath, 0, 0);
        _status = $"snapshot: {outPath}";
      } catch (Exception ex) {
        _status = $"snapshot failed: {ex.Message}";
      }
    }
  }

  private void InitializeCore() {
    try {
      LibVLCSharp.Shared.Core.Initialize();
      _libVlc = new LibVLCSharp.Shared.LibVLC();
      _mediaPlayer = new MediaPlayer(_libVlc);
      _videoView.MediaPlayer = _mediaPlayer;
      _isAvailable = true;
      _status = "video ready";
    } catch (Exception ex) {
      _isAvailable = false;
      _status = $"video unavailable: libvlc not found ({ex.Message})";
    }
  }

  public void Dispose() {
    if (_disposed) {
      return;
    }
    _disposed = true;
    _isAvailable = false;
    _videoView.MediaPlayer = null;
    _ = Task.Run(() => {
      lock (_vlcLock) {
        var mp = _mediaPlayer;
        var vlc = _libVlc;
        _mediaPlayer = null;
        _libVlc = null;
        try {
          mp?.Stop();
        } catch {
        }
        try {
          mp?.Dispose();
        } catch {
        }
        try {
          vlc?.Dispose();
        } catch {
        }
      }
    });
  }
}
