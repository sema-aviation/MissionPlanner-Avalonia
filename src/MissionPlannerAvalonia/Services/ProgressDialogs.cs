using System;
using System.Diagnostics;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using MissionPlanner.Utilities;

namespace MissionPlannerAvalonia.Services;

public class LoadingBox : Window {
  private readonly TextBlock _label;

  public LoadingBox(string title, string prompt) {
    Title = title;
    Width = 300;
    SizeToContent = SizeToContent.Height;
    CanResize = false;
    WindowStartupLocation = WindowStartupLocation.CenterOwner;
    Background = new SolidColorBrush(Color.Parse("#262728"));
    _label = new TextBlock {
      Text = prompt,
      Foreground = Brushes.WhiteSmoke,
      Margin = new Thickness(20),
      HorizontalAlignment = HorizontalAlignment.Center,
    };
    Content = _label;
  }

  public void SetText(string text) => Dispatcher.UIThread.Post(() => _label.Text = text);

  public void Show2() {
    var owner = Dialogs.Owner;
    if (owner != null) {
      Show(owner);
    } else {
      Show();
    }
  }
}

public class ProgressReporter : Window {
  private readonly ProgressBar _bar = new() { Maximum = 100, Height = 18, Margin = new Thickness(0, 8, 0, 8) };
  private readonly TextBlock _status = new() { Foreground = Brushes.WhiteSmoke };
  private readonly CancellationTokenSource _cts = new();
  private bool _completed;
  private bool _disposed;

  public CancellationToken Token => _cts.Token;
  public bool CancelRequested => _cts.IsCancellationRequested;
  public string? LastError { get; set; }

  public ProgressReporter(string title) {
    Title = title;
    Width = 360;
    SizeToContent = SizeToContent.Height;
    CanResize = false;
    WindowStartupLocation = WindowStartupLocation.CenterOwner;
    Background = new SolidColorBrush(Color.Parse("#262728"));
    var cancel = new Button {
      Content = "Cancel",
      MinWidth = 80,
      HorizontalAlignment = HorizontalAlignment.Right,
    };
    cancel.Click += (_, _) => RequestCancel();
    Content = new StackPanel {
      Margin = new Thickness(16),
      Children = { _status, _bar, cancel },
    };

    Closing += (_, _) => {
      if (!_completed) {
        RequestCancel();
      }
    };
    Closed += (_, _) => {
      _disposed = true;
      try {
        _cts.Dispose();
      } catch {
      }
    };
  }

  public void MarkCompleted() => _completed = true;

  private void RequestCancel() {
    if (_disposed) {
      return;
    }
    try {
      if (!_cts.IsCancellationRequested) {
        _cts.Cancel();
      }
    } catch (ObjectDisposedException) {
    }
  }

  public void Set(double percent, string status) {
    void Apply() {
      if (_disposed) {
        return;
      }
      _bar.Value = double.IsFinite(percent) ? Math.Clamp(percent, 0, 100) : 0;
      _status.Text = status ?? "";
    }
    if (Dispatcher.UIThread.CheckAccess()) {
      Apply();
    } else {
      Dispatcher.UIThread.Post(Apply);
    }
  }

  public void Show2() {
    var owner = Dialogs.Owner;
    if (owner != null) {
      Show(owner);
    } else {
      Show();
    }

    Activate();
  }
}

public class ForwardingProgressReporter : IProgressReporterDialogue {
  private readonly ProgressReporter? _target;
  private CancellationTokenRegistration _cancelReg;

  public ProgressWorkerEventArgs doWorkArgs { get; set; } = new();
  public event DoWorkEventHandler? DoWork;

  public ForwardingProgressReporter(ProgressReporter? target) {
    _target = target;
    if (_target != null) {
      try {
        _cancelReg = _target.Token.Register(() => doWorkArgs.CancelRequested = true);
      } catch (ObjectDisposedException) {
        doWorkArgs.CancelRequested = true;
      }
    }
  }

  public void RunBackgroundOperationAsync() {
    try {
      DoWork?.Invoke(this);
    } catch (Exception e) {
      doWorkArgs.ErrorMessage = e.Message;
    }
    if (!string.IsNullOrWhiteSpace(doWorkArgs.ErrorMessage) && _target != null) {
      _target.LastError = doWorkArgs.ErrorMessage;
    }
  }

  public void UpdateProgressAndStatus(int progress, string status) =>
      _target?.Set(progress < 0 ? 0 : progress, status);

  public void BeginInvoke(Delegate method) =>
      Dispatcher.UIThread.Post(() => {
        try {
          method?.DynamicInvoke();
        } catch (Exception ex) {
          Trace.WriteLine($"[ProgressReporter.BeginInvoke] {ex}");
        }
      });

  public void Dispose() {
    try {
      _cancelReg.Dispose();
    } catch {
    }
  }
}
