using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using MissionPlannerAvalonia.ViewModels;

namespace MissionPlannerAvalonia.Views;

public partial class GeoRefView : UserControl {
  public GeoRefView() {
    InitializeComponent();
    BrowseLogBtn.Click += OnBrowseLog;
    BrowseDirBtn.Click += OnBrowseDir;
    GeoTagBtn.Click += OnGeoTag;
  }

  private GeoRefViewModel? Vm => DataContext as GeoRefViewModel;

  private async void OnBrowseLog(object? sender, RoutedEventArgs e) {
    try {
      var top = TopLevel.GetTopLevel(this);
      if (top is null || Vm is null) {
        return;
      }
      var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions {
        Title = "Select DataFlash log",
        AllowMultiple = false,
        FileTypeFilter = new[] {
          new FilePickerFileType("DataFlash Logs") { Patterns = new[] { "*.bin", "*.log" } },
        },
      });
      var path = files.FirstOrDefault()?.TryGetLocalPath();
      if (path != null) {
        Vm.LogPath = path;

        if (string.IsNullOrEmpty(Vm.PhotoDir)) {
          Vm.PhotoDir = System.IO.Path.GetDirectoryName(path) ?? "";
        }
      }
    } catch (Exception ex) {
      if (Vm != null) {
        Vm.Status = "Browse log failed: " + ex.Message;
      }
    }
  }

  private async void OnBrowseDir(object? sender, RoutedEventArgs e) {
    try {
      var top = TopLevel.GetTopLevel(this);
      if (top is null || Vm is null) {
        return;
      }
      var dirs = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions {
        Title = "Select photo folder",
        AllowMultiple = false,
      });
      var path = dirs.FirstOrDefault()?.TryGetLocalPath();
      if (path != null) {
        Vm.PhotoDir = path;
      }
    } catch (Exception ex) {
      if (Vm != null) {
        Vm.Status = "Browse folder failed: " + ex.Message;
      }
    }
  }

  private async void OnGeoTag(object? sender, RoutedEventArgs e) {
    try {
      if (Vm is { } vm) {
        await vm.GeoTagAsync();
      }
    } catch (Exception ex) {
      if (Vm != null) {
        Vm.Status = "Geo tagging failed: " + ex.Message;
      }
    }
  }
}
