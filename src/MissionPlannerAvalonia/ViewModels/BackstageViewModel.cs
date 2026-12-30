using System;
using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace MissionPlannerAvalonia.ViewModels;

public interface IBackstageLifecycle {
  void OnActivated();
  void OnDeactivated();
}

public partial class BackstagePage : ObservableObject {
  private readonly Func<ViewModelBase> _factory;
  private ViewModelBase? _content;

  public BackstagePage(
      string header,
      Func<ViewModelBase> factory,
      bool advanced = false,
      bool sub = false,
      bool requiresConnection = false,
      Func<bool>? visibleWhen = null,
      bool isHeader = false,
      string? badge = null
  ) {
    Header = header;
    _factory = factory;
    IsAdvanced = advanced;
    IsSub = sub;
    RequiresConnection = requiresConnection;
    VisibleWhen = visibleWhen;
    IsHeader = isHeader;
    Badge = badge;
  }

  public string Header { get; }
  public bool IsAdvanced { get; }
  public bool IsSub { get; }
  public bool RequiresConnection { get; }

  public string? Badge { get; }
  public bool HasBadge => !string.IsNullOrEmpty(Badge);

  public bool IsHeader { get; }
  public BackstagePage? Group { get; set; }

  [ObservableProperty]
  private bool _isExpanded = true;

  public string ExpandGlyph => IsHeader ? (IsExpanded ? "▾" : "▸") : "";

  partial void OnIsExpandedChanged(bool value) => OnPropertyChanged(nameof(ExpandGlyph));

  public Func<bool>? VisibleWhen { get; }

  [ObservableProperty]
  private bool _isSelected;

  [ObservableProperty]
  private bool _visible = true;

  public ViewModelBase? CreatedContent => _content;

  public ViewModelBase Content => _content ??= _factory();

  internal void DisposeContent() {
    if (_content is IBackstageLifecycle lifecycle) {
      try {
        lifecycle.OnDeactivated();
      } catch {
      }
    }
    if (_content is IDisposable d) {
      try {
        d.Dispose();
      } catch {
      }
    }
    _content = null;
  }
}

public partial class BackstageViewModel : ViewModelBase, IDisposable {
  public ObservableCollection<BackstagePage> Pages { get; } = new();

  [ObservableProperty]
  private BackstagePage? _selectedPage;

  [ObservableProperty]
  private ViewModelBase? _currentContent;

  private readonly string? _persistKey;
  private readonly bool _ownsParamLoading;
  private bool _screenActive;
  private bool _initializedSelection;
  private bool _lastGotAllParams;
  private bool _disposed;

  public GCSViews.ConfigurationView.ConfigParamLoadingViewModel ParamLoading { get; }

  [ObservableProperty]
  private bool _showParamLoading;

  private readonly DispatcherTimer _paramLoadTimer;

  protected BackstageViewModel(
      string? persistKey = null,
      GCSViews.ConfigurationView.ConfigParamLoadingViewModel? sharedParamLoading = null) {
    _persistKey = persistKey;
    _ownsParamLoading = sharedParamLoading == null;
    ParamLoading = sharedParamLoading ?? new GCSViews.ConfigurationView.ConfigParamLoadingViewModel();
    AppState.ConnectionChanged += OnConnectionChanged;
    AppState.PlannerSettingChanged += OnPlannerSettingChanged;
    _paramLoadTimer = new DispatcherTimer {
      Interval = TimeSpan.FromMilliseconds(300),
    };
    _paramLoadTimer.Tick += (_, _) => {
      try {
        bool gotAll = ParamLoading.GotAllParams;
        ShowParamLoading = AppState.IsConnected && !gotAll;
        if (gotAll && !_lastGotAllParams) {
          _lastGotAllParams = true;
          RefreshVisibility();
        } else if (!gotAll) {
          _lastGotAllParams = false;
        }
      } catch {
      }
    };
  }

  public void SetScreenActive(bool active) {
    if (_disposed || _screenActive == active) {
      return;
    }
    _screenActive = active;
    if (active) {
      _lastGotAllParams = ParamLoading.GotAllParams;
      ShowParamLoading = AppState.IsConnected && !_lastGotAllParams;
      RefreshVisibility();
      if (!_initializedSelection || SelectedPage == null) {
        _initializedSelection = true;
        SelectFirst();
      }
      ParamLoading.OnActivated();
      _paramLoadTimer.Start();
      if (SelectedPage?.CreatedContent is IBackstageLifecycle lc) {
        lc.OnActivated();
      }
    } else {
      _paramLoadTimer.Stop();
      ParamLoading.OnDeactivated();
      if (SelectedPage?.CreatedContent is IBackstageLifecycle lc) {
        lc.OnDeactivated();
      }
    }
  }

  private void OnPlannerSettingChanged(string key) {
    if (_disposed || key != "displayview") {
      return;
    }
    if (Dispatcher.UIThread.CheckAccess()) {
      RefreshVisibility();
    } else {
      Dispatcher.UIThread.Post(RefreshVisibility);
    }
  }

  private void OnConnectionChanged() {
    if (_disposed) {
      return;
    }
    void Handle() {
      if (_disposed) {
        return;
      }
      _lastGotAllParams = false;
      var previouslySelected = SelectedPage;
      foreach (var p in Pages) {
        if (p.RequiresConnection && p.CreatedContent != null) {
          p.DisposeContent();
        }
      }
      RefreshVisibility();
      if (previouslySelected != null && previouslySelected.Visible && previouslySelected.RequiresConnection) {
        if (_screenActive) {
          var content = previouslySelected.Content;
          CurrentContent = content;
          if (content is IBackstageLifecycle lc) {
            lc.OnActivated();
          }
        } else {
          CurrentContent = null;
        }
      } else if (_initializedSelection && SelectedPage == null && _screenActive) {
        SelectFirst();
      }
    }
    if (Dispatcher.UIThread.CheckAccess()) {
      Handle();
    } else {
      Dispatcher.UIThread.Post(Handle);
    }
  }

  public void RefreshVisibility() {
    if (_disposed) {
      return;
    }
    bool connected = AppState.IsConnected;
    bool basicLayout = false;
    try {
      basicLayout = string.Equals(
          MissionPlanner.Utilities.Settings.Instance["displayview"],
          "Basic",
          StringComparison.OrdinalIgnoreCase);
    } catch {
    }
    foreach (var p in Pages) {
      bool vis = (!p.RequiresConnection || connected)
          && (!p.IsAdvanced || !basicLayout)
          && (p.VisibleWhen?.Invoke() ?? true);

      p.Visible = vis && (p.Group?.IsExpanded ?? true);
    }
    if (SelectedPage is { Visible: false }) {
      SelectedPage = null;
      SelectFirst();
    }
  }

  partial void OnSelectedPageChanged(BackstagePage? oldValue, BackstagePage? newValue) {
    if (oldValue != null) {
      oldValue.IsSelected = false;
      if (oldValue.CreatedContent is IBackstageLifecycle oldLc) {
        oldLc.OnDeactivated();
      }
    }
    if (newValue != null) {
      newValue.IsSelected = true;
      var content = newValue.Content;
      CurrentContent = content;
      if (_screenActive && content is IBackstageLifecycle newLc) {
        newLc.OnActivated();
      }
      if (_persistKey != null && !newValue.IsSub) {
        MissionPlanner.Utilities.Settings.Instance[_persistKey] = newValue.Header;
      }
    }
  }

  [RelayCommand]
  private void Select(BackstagePage? page) {
    if (page == null) {
      return;
    }

    if (page.IsHeader) {
      page.IsExpanded = !page.IsExpanded;
      RefreshVisibility();
      return;
    }
    SelectedPage = page;
  }

  private BackstagePage? _currentGroup;

  protected BackstagePage Add(
      string header,
      Func<ViewModelBase> factory,
      bool advanced = false,
      bool sub = false,
      bool requiresConnection = false,
      Func<bool>? visibleWhen = null,
      string? badge = null
  ) {
    bool isHeader = header.StartsWith(">>", StringComparison.Ordinal);
    var p = new BackstagePage(header, factory, advanced, sub, requiresConnection, visibleWhen, isHeader, badge);
    if (isHeader) {
      _currentGroup = p;
    } else if (sub) {
      p.Group = _currentGroup;
    }
    Pages.Add(p);
    return p;
  }

  protected void SelectFirst() {
    RefreshVisibility();
    if (SelectedPage != null) {
      return;
    }

    if (_persistKey != null
        && MissionPlanner.Utilities.Settings.Instance[_persistKey] is { Length: > 0 } last) {
      foreach (var p in Pages) {
        if (p.Visible && !p.IsSub && !p.IsHeader && p.Header == last) {
          SelectedPage = p;
          return;
        }
      }
    }
    foreach (var p in Pages) {
      if (p.Visible && !p.IsHeader) {
        SelectedPage = p;
        break;
      }
    }
  }

  public void Dispose() {
    if (_disposed) {
      return;
    }
    _disposed = true;
    _paramLoadTimer.Stop();
    AppState.ConnectionChanged -= OnConnectionChanged;
    AppState.PlannerSettingChanged -= OnPlannerSettingChanged;
    if (_ownsParamLoading) {
      ParamLoading.Dispose();
    }
    foreach (var p in Pages) {
      p.DisposeContent();
    }
  }
}
