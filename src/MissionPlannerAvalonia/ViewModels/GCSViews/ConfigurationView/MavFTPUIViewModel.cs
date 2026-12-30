using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MissionPlanner;
using MissionPlanner.ArduPilot.Mavlink;

namespace MissionPlannerAvalonia.ViewModels.GCSViews.ConfigurationView;

public partial class MavFTPUIViewModel : ViewModelBase {
  private readonly MAVLinkInterface _mav = AppState.comPort;
  private const long _maxDownloadBytes = 64L * 1024 * 1024;
  private MAVFtp? _mavftp;
  private byte _ftpSysid;
  private byte _ftpCompid;
  private readonly object _ftpLock = new();

  private MAVFtp EnsureFtp() {
    lock (_ftpLock) {
      byte sys = (byte)_mav.sysidcurrent;
      byte comp = (byte)_mav.compidcurrent;
      if (_mavftp != null && _ftpSysid == sys && _ftpCompid == comp) {
        return _mavftp;
      }
      _ftpSysid = sys;
      _ftpCompid = comp;
      _mavftp = new MAVFtp(_mav, sys, comp);
      var next = DateTime.UtcNow;
      _mavftp.Progress += (message, percent) => {
        if (next > DateTime.UtcNow) {
          return;
        }
        next = DateTime.UtcNow.AddMilliseconds(100);
        Dispatcher.UIThread.Post(() => {
          if (percent >= 0) {
            Progress = percent;
          }
          Status = message;
        });
      };
      return _mavftp;
    }
  }

  public static string ResolveSafeDownloadPath(string destFolder, string remoteEntryName) {
    if (string.IsNullOrWhiteSpace(destFolder)) {
      throw new ArgumentException("Destination folder is required.", nameof(destFolder));
    }
    if (string.IsNullOrWhiteSpace(remoteEntryName)
        || remoteEntryName is "." or ".."
        || remoteEntryName.IndexOfAny(new[] { '/', '\\', '\0' }) >= 0
        || Path.IsPathRooted(remoteEntryName)) {
      throw new InvalidDataException($"Unsafe remote filename: '{remoteEntryName}'");
    }

    string fullDest = Path.GetFullPath(destFolder);
    string candidate = Path.GetFullPath(Path.Combine(fullDest, remoteEntryName));
    string prefix = fullDest.EndsWith(Path.DirectorySeparatorChar)
        ? fullDest
        : fullDest + Path.DirectorySeparatorChar;
    if (!candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) {
      throw new InvalidDataException($"Remote filename escapes destination folder: '{remoteEntryName}'");
    }
    return candidate;
  }

  public ObservableCollection<FtpDirNode> Roots { get; } = new();

  public ObservableCollection<FtpEntry> Entries { get; } = new();

  [ObservableProperty]
  private FtpDirNode? _selectedDir;

  [ObservableProperty]
  private FtpEntry? _selectedEntry;

  [ObservableProperty]
  private string _status = "Connect over MAVLink, then Refresh to browse the remote filesystem.";

  [ObservableProperty]
  private int _progress;

  [ObservableProperty]
  private string _newFolderName = "";

  [ObservableProperty]
  private bool _isBusy;

  public MavFTPUIViewModel() {
  }

  internal List<MAVFtp.FtpFileInfo> ListDir(string path) {
    var ftp = EnsureFtp();
    lock (_ftpLock) {
      using var cts = new CancellationTokenSource();
      return ftp.kCmdListDirectory(path, cts);
    }
  }

  [RelayCommand]
  private async Task Refresh() {
    if (_mav.BaseStream?.IsOpen != true) {
      Status = "Not connected — open the MAVLink link first.";
      return;
    }

    IsBusy = true;
    Status = "Updating folders…";
    try {
      Entries.Clear();
      Roots.Clear();

      var root = new FtpDirNode("/", "/", this);
      var sys = new FtpDirNode("@SYS", "@SYS/", this);
      Roots.Add(root);
      Roots.Add(sys);

      await root.LoadChildrenAsync();
      await sys.LoadChildrenAsync();

      SelectedDir = root;
      Status = "Ready.";
    } catch (Exception ex) {
      Status = "Refresh failed: " + ex.Message;
    } finally {
      IsBusy = false;
    }
  }

  partial void OnSelectedDirChanged(FtpDirNode? value) {
    if (value != null) {
      _ = ListEntriesAsync(value);
    }
  }

  private async Task ListEntriesAsync(FtpDirNode dir) {
    IsBusy = true;
    Status = "Listing " + dir.FullPath;
    Entries.Clear();

    List<MAVFtp.FtpFileInfo> list = new();
    try {
      await Task.Run(() => list = ListDir(dir.FullPath));
    } catch (Exception ex) {
      Status = "List failed: " + ex.Message;
      IsBusy = false;
      return;
    }

    foreach (var info in list) {
      if (info.Name is "." or "..") {
        continue;
      }

      Entries.Add(new FtpEntry {
        Name = info.Name,
        FullName = info.FullName,
        IsDirectory = info.isDirectory,
        Type = info.isDirectory ? "Directory" : "File",
        SizeText = info.isDirectory ? "" : info.Size.ToString(),
      });
    }

    Status = "Ready.";
    IsBusy = false;
  }

  public async Task DownloadAsync(string destFolder) {
    var entry = SelectedEntry;
    if (entry == null || entry.IsDirectory) {
      Status = "Select a file to download.";
      return;
    }

    IsBusy = true;
    Status = "Download " + entry.Name;
    using var cancel = new CancellationTokenSource();
    try {
      string targetBase = ResolveSafeDownloadPath(destFolder, entry.Name);
      var ftp = EnsureFtp();
      await Task.Run(() => {
        MemoryStream ms;
        lock (_ftpLock) {
          ms = ftp.GetFile(entry.FullName, cancel, false);
        }
        using (ms) {
          if (ms.Length > _maxDownloadBytes) {
            throw new InvalidDataException($"Remote file exceeds {_maxDownloadBytes / (1024 * 1024)} MB safety limit.");
          }
          var file = targetBase;
          int a = 0;
          while (File.Exists(file)) {
            file = targetBase + a++;
          }
          File.WriteAllBytes(file, ms.ToArray());
        }
      });
      Status = "Downloaded " + entry.Name;
    } catch (Exception ex) {
      Status = "Download failed: " + ex.Message;
    } finally {
      IsBusy = false;
    }
  }

  public async Task UploadAsync(string localFile) {
    var dir = SelectedDir;
    if (dir == null) {
      Status = "Select a destination directory first.";
      return;
    }

    IsBusy = true;
    var remote = Combine(dir.FullPath, Path.GetFileName(localFile));
    Status = "Upload " + Path.GetFileName(localFile);
    using var cancel = new CancellationTokenSource();
    try {
      bool crcOk = true;
      var ftp = EnsureFtp();
      await Task.Run(() => {
        lock (_ftpLock) {
          ftp.UploadFile(remote, localFile, cancel);
          uint crc = 0;
          ftp.kCmdCalcFileCRC32(remote, ref crc, cancel);
          var local = MAVFtp.crc_crc32(0, File.ReadAllBytes(localFile));
          crcOk = local == crc;
        }
      });
      Status = crcOk ? "Uploaded " + Path.GetFileName(localFile) : "Uploaded with CRC mismatch.";
    } catch (Exception ex) {
      Status = "Upload failed: " + ex.Message;
    } finally {
      IsBusy = false;
    }

    await ListEntriesAsync(dir);
  }

  [RelayCommand]
  private async Task MakeDirectory() {
    var dir = SelectedDir;
    if (dir == null || string.IsNullOrWhiteSpace(NewFolderName)) {
      Status = "Select a parent directory and enter a folder name.";
      return;
    }

    IsBusy = true;
    var path = Combine(dir.FullPath, NewFolderName.Trim());
    using var cancel = new CancellationTokenSource();
    bool ok = false;
    try {
      var ftp = EnsureFtp();
      await Task.Run(() => {
        lock (_ftpLock) {
          ok = ftp.kCmdCreateDirectory(path, cancel);
        }
      });
    } catch (Exception ex) {
      Status = "Mkdir failed: " + ex.Message;
      IsBusy = false;
      return;
    }

    Status = ok ? "Created " + path : "Failed to create directory.";
    NewFolderName = "";
    IsBusy = false;
    await ListEntriesAsync(dir);
  }

  [RelayCommand]
  private async Task Delete() {
    var dir = SelectedDir;
    var entry = SelectedEntry;
    if (dir == null || entry == null) {
      Status = "Select an item to delete.";
      return;
    }

    bool confirmed = await Services.Dialogs.Confirm(
        "Delete remote item?",
        $"Permanently delete '{entry.FullName}' on the vehicle?");
    if (!confirmed) {
      return;
    }

    IsBusy = true;
    Status = "Delete " + entry.Name;
    using var cancel = new CancellationTokenSource();
    bool ok = false;
    try {
      var ftp = EnsureFtp();
      await Task.Run(() => {
        lock (_ftpLock) {
          ok = entry.IsDirectory
              ? ftp.kCmdRemoveDirectory(entry.FullName, cancel)
              : ftp.kCmdRemoveFile(entry.FullName, cancel);
        }
      });
    } catch (Exception ex) {
      Status = "Delete failed: " + ex.Message;
      IsBusy = false;
      return;
    }

    Status = ok ? "Deleted " + entry.Name : "Failed to delete " + entry.Name;
    IsBusy = false;
    await ListEntriesAsync(dir);
  }

  public async Task OpenSelectedEntryAsync() {
    var dir = SelectedDir;
    var entry = SelectedEntry;
    if (dir == null || entry == null || !entry.IsDirectory) {
      return;
    }

    await dir.LoadChildrenAsync();
    dir.IsExpanded = true;
    foreach (var child in dir.Children) {
      if (child.FullPath == entry.FullName) {
        SelectedDir = child;
        return;
      }
    }
  }

  internal static string Combine(string dir, string name) {
    if (string.IsNullOrEmpty(dir) || dir == "/") {
      return "/" + name;
    }

    return (dir.EndsWith("/") ? dir : dir + "/") + name;
  }
}

public partial class FtpDirNode : ObservableObject {
  private readonly MavFTPUIViewModel? _vm;
  private readonly bool _isPlaceholder;
  private bool _loaded;

  public FtpDirNode(string name, string fullPath, MavFTPUIViewModel? vm, bool isPlaceholder = false) {
    Name = name;
    FullPath = fullPath;
    _vm = vm;
    _isPlaceholder = isPlaceholder;
    if (!isPlaceholder) {

      Children.Add(new FtpDirNode("…", "", null, true));
    }
  }

  public string Name { get; }

  public string FullPath { get; }

  public ObservableCollection<FtpDirNode> Children { get; } = new();

  [ObservableProperty]
  private bool _isExpanded;

  partial void OnIsExpandedChanged(bool value) {
    if (value) {
      _ = LoadChildrenAsync();
    }
  }

  public async Task LoadChildrenAsync() {
    if (_loaded || _isPlaceholder || _vm == null) {
      return;
    }

    _loaded = true;
    List<MAVFtp.FtpFileInfo> list = new();
    try {
      await Task.Run(() => list = _vm.ListDir(FullPath));
    } catch {
      Children.Clear();
      return;
    }

    Children.Clear();
    foreach (var info in list) {
      if (!info.isDirectory || info.Name is "." or "..") {
        continue;
      }

      Children.Add(new FtpDirNode(info.Name, info.FullName, _vm));
    }
  }
}

public partial class FtpEntry : ObservableObject {
  [ObservableProperty]
  private string _name = "";

  [ObservableProperty]
  private string _fullName = "";

  [ObservableProperty]
  private bool _isDirectory;

  [ObservableProperty]
  private string _type = "";

  [ObservableProperty]
  private string _sizeText = "";
}
