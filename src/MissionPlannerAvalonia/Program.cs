using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Projektanker.Icons.Avalonia;
using Projektanker.Icons.Avalonia.FontAwesome;

namespace MissionPlannerAvalonia;

sealed class Program {
  [STAThread]
  public static void Main(string[] args) {
    Services.AppPaths.Initialize();

    AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        LogCrash("UnhandledException", e.ExceptionObject as Exception);
    TaskScheduler.UnobservedTaskException += (_, e) => {
      LogCrash("UnobservedTaskException", e.Exception);
      e.SetObserved();
    };

    IconProvider.Current.Register<FontAwesomeIconProvider>();
    try {
      BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    } catch (Exception ex) {
      LogCrash("Main", ex);
      throw;
    }
  }

  private static void LogCrash(string source, Exception? ex) {
    if (ex == null) {
      return;
    }
    try {
      string path = Services.AppPaths.CrashLogPath;
      string? dir = Path.GetDirectoryName(path);
      if (!string.IsNullOrEmpty(dir)) {
        Directory.CreateDirectory(dir);
      }
      File.AppendAllText(
          path,
          $"---- {DateTime.UtcNow:O} [{source}] ----\n{ex}\n\n");
    } catch {
    }
  }

  public static AppBuilder BuildAvaloniaApp() =>
      AppBuilder.Configure<App>()
          .UsePlatformDetect()
          .WithInterFont()
          .LogToTrace();
}
