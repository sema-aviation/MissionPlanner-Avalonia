using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MissionPlanner;
using MissionPlanner.Utilities;
using AvPixelFormat = Avalonia.Platform.PixelFormat;
using SdBitmap = System.Drawing.Bitmap;
using SdPixelFormat = System.Drawing.Imaging.PixelFormat;

namespace MissionPlannerAvalonia.ViewModels.GCSViews.ConfigurationView;

public partial class ConfigPX4FlowViewModel : ViewModelBase, IBackstageLifecycle, IDisposable {
  private readonly MAVLinkInterface _comPort = AppState.comPort;
  private OpticalFlow? _flow;
  private bool _focusmode;
  private volatile bool _disposed;

  [ObservableProperty]
  private WriteableBitmap? _image;

  [ObservableProperty]
  private string _status = "Waiting for PX4Flow image stream…";

  [ObservableProperty]
  private string _focusLabel = "Focus";

  public bool IsConnected => _comPort.BaseStream?.IsOpen == true || _comPort.logreadmode;

  public ConfigPX4FlowViewModel() {
    if (!OperatingSystem.IsWindows()) {
      Status = "PX4Flow live image preview requires GDI+ (Windows only).";
      return;
    }
    if (!IsConnected) {
      Status = "Not connected — connect to a PX4Flow sensor to view its image.";
      return;
    }

    StartFlow();
  }

  public void OnActivated() {
    if (_disposed || _flow != null || !OperatingSystem.IsWindows() || !IsConnected) {
      return;
    }
    StartFlow();
  }

  public void OnDeactivated() {
    StopFlow();
  }

  private void StartFlow() {
    try {
      _flow = new OpticalFlow(_comPort, (byte)_comPort.sysidcurrent, (byte)_comPort.compidcurrent);
      _flow.newImage += OnNewImage;
    } catch (Exception ex) {
      Status = "PX4Flow start failed: " + ex.Message;
    }
  }

  private void StopFlow() {
    var flow = _flow;
    _flow = null;
    if (flow != null) {
      flow.newImage -= OnNewImage;
      _ = Task.Run(() => {
        try {
          flow.CalibrationMode(false);
          flow.Close();
        } catch {
        }
      });
    }
  }

  private void OnNewImage(object? sender, OpticalFlow.ImageEventHandle e) {
    if (_disposed) {
      return;
    }
    try {
      int width = e.Image.Width;
      int height = e.Image.Height;
      var wb = Convert(e.Image);
      if (wb == null) {
        return;
      }

      Dispatcher.UIThread.Post(() => {
        if (_disposed) {
          wb.Dispose();
          return;
        }
        var prev = Image;
        Image = wb;
        prev?.Dispose();
        Status = $"Receiving image ({width}x{height}).";
      });
    } catch (Exception ex) {
      if (!_disposed) {
        Dispatcher.UIThread.Post(() => Status = "PX4Flow image error: " + ex.Message);
      }
    }
  }

  private static WriteableBitmap? Convert(Image source) {
    if (!OperatingSystem.IsWindows() || source is not SdBitmap bmp) {
      return null;
    }

    int w = bmp.Width, h = bmp.Height;
    if (w <= 0 || h <= 0) {
      return null;
    }

    using var rgb = new SdBitmap(w, h, SdPixelFormat.Format32bppArgb);
    using (var g = Graphics.FromImage(rgb)) {
      g.DrawImage(bmp, 0, 0, w, h);
    }

    var data = rgb.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly,
      SdPixelFormat.Format32bppArgb);
    byte[] managed = new byte[data.Stride * h];
    try {
      Marshal.Copy(data.Scan0, managed, 0, managed.Length);
    } finally {
      rgb.UnlockBits(data);
    }

    var wb = new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96),
      AvPixelFormat.Bgra8888, AlphaFormat.Premul);
    using var fb = wb.Lock();
    int copyBytes = Math.Min(data.Stride, fb.RowBytes);
    for (int y = 0; y < h; y++) {
      Marshal.Copy(managed, y * data.Stride, fb.Address + y * fb.RowBytes, copyBytes);
    }

    return wb;
  }

  [RelayCommand]
  private async Task ToggleFocus() {
    var flow = _flow;
    if (flow == null) {
      return;
    }

    _focusmode = !_focusmode;
    bool mode = _focusmode;
    FocusLabel = mode ? "Video" : "Focus";
    try {
      await Task.Run(() => flow.CalibrationMode(mode));
    } catch (Exception ex) {
      Status = "Calibration mode failed: " + ex.Message;
    }
  }

  public void Dispose() {
    _disposed = true;
    StopFlow();
    var img = Image;
    Image = null;
    img?.Dispose();
  }
}
