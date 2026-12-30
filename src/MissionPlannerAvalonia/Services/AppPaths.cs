using System;
using System.IO;
using MissionPlanner.Utilities;

namespace MissionPlannerAvalonia.Services;

internal enum AppPlatform {
  Windows,
  MacOS,
  Linux,
}

internal sealed record AppPathLayout(
    string ConfigRoot,
    string DataRoot,
    string CacheRoot,
    string StateRoot);

public static class AppPaths {
  public const string AppDirectoryName = "MissionPlannerAvalonia";

  private static readonly object _gate = new();
  private static readonly AppPathLayout _layout = ResolveCurrent();
  private static bool _initialized;

  public static string ConfigRoot => _layout.ConfigRoot;
  public static string DataRoot => _layout.DataRoot;
  public static string CacheRoot => _layout.CacheRoot;
  public static string StateRoot => _layout.StateRoot;
  public static string LogsRoot => Path.Combine(DataRoot, "logs");
  public static string CrashLogPath => Path.Combine(StateRoot, "logs", "crash.log");
  public static string SrtmCacheRoot => Path.Combine(CacheRoot, "srtm");
  public static string UpdateCacheRoot => Path.Combine(CacheRoot, "update");

  public static void Initialize() {
    lock (_gate) {
      if (_initialized) {
        return;
      }

      try {
        Directory.CreateDirectory(ConfigRoot);
        Directory.CreateDirectory(DataRoot);
        Directory.CreateDirectory(CacheRoot);
        Directory.CreateDirectory(StateRoot);
        Directory.CreateDirectory(LogsRoot);
        Directory.CreateDirectory(Path.Combine(StateRoot, "logs"));
        Directory.CreateDirectory(SrtmCacheRoot);
        Directory.CreateDirectory(UpdateCacheRoot);
      } catch {
      }

      Settings.AppConfigName = AppDirectoryName;
      Settings.CustomUserDataDirectory = Path.GetDirectoryName(ConfigRoot) ?? ConfigRoot;
      Settings.CustomDataDirectory = CacheRoot;

      try {
        var settings = Settings.Instance;
        if (string.IsNullOrWhiteSpace(settings["logdirectory"])) {
          settings["logdirectory"] = LogsRoot;
        }
        Directory.CreateDirectory(settings.LogDir);
      } catch {
      }

      try {
        srtm.datadirectory = SrtmCacheRoot;
      } catch {
      }

      _initialized = true;
    }
  }

  internal static AppPathLayout Resolve(
      AppPlatform platform,
      string userProfile,
      string applicationData,
      string localApplicationData,
      Func<string, string?> getEnvironment) {
    string profile = NonEmpty(userProfile, Path.GetTempPath());
    string configBase;
    string dataBase;
    string cacheBase;
    string stateBase;

    switch (platform) {
      case AppPlatform.Windows:
        configBase = NonEmpty(applicationData, Path.Combine(profile, "AppData", "Roaming"));
        dataBase = NonEmpty(localApplicationData, Path.Combine(profile, "AppData", "Local"));
        cacheBase = dataBase;
        stateBase = dataBase;
        return new AppPathLayout(
            Path.Combine(configBase, AppDirectoryName),
            Path.Combine(dataBase, AppDirectoryName),
            Path.Combine(cacheBase, AppDirectoryName, "Cache"),
            Path.Combine(stateBase, AppDirectoryName, "State"));

      case AppPlatform.MacOS:
        configBase = Path.Combine(profile, "Library", "Application Support");
        dataBase = configBase;
        cacheBase = Path.Combine(profile, "Library", "Caches");
        stateBase = Path.Combine(profile, "Library", "Logs");
        return new AppPathLayout(
            Path.Combine(configBase, AppDirectoryName),
            Path.Combine(dataBase, AppDirectoryName),
            Path.Combine(cacheBase, AppDirectoryName),
            Path.Combine(stateBase, AppDirectoryName));

      default:
        configBase = Xdg(getEnvironment, "XDG_CONFIG_HOME", Path.Combine(profile, ".config"));
        dataBase = Xdg(getEnvironment, "XDG_DATA_HOME", Path.Combine(profile, ".local", "share"));
        cacheBase = Xdg(getEnvironment, "XDG_CACHE_HOME", Path.Combine(profile, ".cache"));
        stateBase = Xdg(getEnvironment, "XDG_STATE_HOME", Path.Combine(profile, ".local", "state"));
        return new AppPathLayout(
            Path.Combine(configBase, AppDirectoryName),
            Path.Combine(dataBase, AppDirectoryName),
            Path.Combine(cacheBase, AppDirectoryName),
            Path.Combine(stateBase, AppDirectoryName));
    }
  }

  private static AppPathLayout ResolveCurrent() {
    AppPlatform platform = OperatingSystem.IsWindows()
        ? AppPlatform.Windows
        : OperatingSystem.IsMacOS()
            ? AppPlatform.MacOS
            : AppPlatform.Linux;
    return Resolve(
        platform,
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Environment.GetEnvironmentVariable);
  }

  private static string Xdg(Func<string, string?> getEnv, string key, string fallback) {
    string? val = getEnv(key);
    return !string.IsNullOrWhiteSpace(val) && Path.IsPathRooted(val) ? val : fallback;
  }

  private static string NonEmpty(string? value, string fallback) =>
      string.IsNullOrWhiteSpace(value) ? fallback : value;
}
