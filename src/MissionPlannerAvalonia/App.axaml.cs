using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using MissionPlanner.Utilities;
using MissionPlannerAvalonia.ViewModels;
using MissionPlannerAvalonia.Views;

namespace MissionPlannerAvalonia;

public partial class App : Application {
  private MainWindowViewModel? _mainViewModel;

  public override void Initialize() {
    AvaloniaXamlLoader.Load(this);
  }

  public override void OnFrameworkInitializationCompleted() {
    Services.AppPaths.Initialize();
    Services.ThemeService.ApplySaved();

    if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) {
      _mainViewModel = new MainWindowViewModel();
      desktop.MainWindow = new MainWindow { DataContext = _mainViewModel };

      desktop.Exit += (_, _) => {
        Services.Speech.Stop();
        Services.SitlLauncher.StopAll();
        try {
          _mainViewModel?.Dispose();
        } catch {
        }
        try {
          Settings.Instance.Save();
        } catch {
        }
      };

      _ = Services.Updater.CheckOnStartupAsync();
    }

    base.OnFrameworkInitializationCompleted();
  }
}
