using System;
using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using MissionPlannerAvalonia.ViewModels.GCSViews.ConfigurationView;

namespace MissionPlannerAvalonia.Views.GCSViews.ConfigurationView;

public partial class ConfigScriptReplView : UserControl {
  private readonly ScrollViewer? _scroll;
  private ConfigScriptReplViewModel? _wiredVm;

  public ConfigScriptReplView() {
    AvaloniaXamlLoader.Load(this);
    _scroll = this.FindControl<ScrollViewer>("OutputScroll");
    DataContextChanged += OnDataContextChanged;
    DetachedFromVisualTree += (_, _) => Unwire();
  }

  private void OnDataContextChanged(object? sender, EventArgs e) {
    Unwire();
    if (DataContext is ConfigScriptReplViewModel vm) {
      _wiredVm = vm;
      _wiredVm.PropertyChanged += OnVmPropertyChanged;
    }
  }

  private void Unwire() {
    if (_wiredVm != null) {
      _wiredVm.PropertyChanged -= OnVmPropertyChanged;
      _wiredVm = null;
    }
  }

  private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e) {
    if (e.PropertyName == nameof(ConfigScriptReplViewModel.Output)
        && _wiredVm?.AutoScroll == true && _scroll != null) {
      Dispatcher.UIThread.Post(() => _scroll.ScrollToEnd(), DispatcherPriority.Background);
    }
  }
}
