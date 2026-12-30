using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using MissionPlannerAvalonia.ViewModels;

namespace MissionPlannerAvalonia.Views;

public partial class LogDownloadWindow : Window {
  public LogDownloadWindow() {
    AvaloniaXamlLoader.Load(this);
    var vm = new LogDownloadViewModel();
    DataContext = vm;
    Closed += (_, _) => vm.Dispose();
  }

  public static void OpenWindow() {
    var w = new LogDownloadWindow();
    var owner = Services.Dialogs.Owner;
    if (owner != null) {
      w.Show(owner);
    } else {
      w.Show();
    }
  }
}
