using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using MissionPlanner.Utilities;
using MissionPlannerAvalonia.Services;

namespace MissionPlannerAvalonia.ViewModels.GCSViews.ConfigurationView;

public class ConfigAdvancedViewModel : ActionPageViewModel {
  public ConfigAdvancedViewModel() {
    Title = "Advanced";
    Instructions = "The following tools are for advanced configuration only — use with caution.";

    Action("Anon Log", () => _ = AnonLogAsync());
    Action("MAVLink Inspector", () => Views.MAVLinkInspectorWindow.OpenWindow());
    Action("Mavlink Mirror", () => Views.SerialPassThroughWindow.OpenWindow());
    Action("NMEA", () => Views.SerialOutputNMEAWindow.OpenWindow());
    Action("Follow Me", () => Views.FollowMeWindow.OpenWindow());
  }

  private async Task AnonLogAsync() {
    try {
      var sp = Dialogs.Owner?.StorageProvider;
      if (sp == null) {
        AppendLog("Anon Log: no window available.");
        return;
      }

      await Dialogs.Alert("Anon Log", "This is beta, please confirm the output file.");

      var picked = await sp.OpenFilePickerAsync(new FilePickerOpenOptions {
        Title = "Select a log to anonymise",
        AllowMultiple = false,
        FileTypeFilter = new[]
          {
                  new FilePickerFileType("tlog or bin/log") { Patterns = new[] { "*.tlog", "*.bin", "*.log" } },
                  new FilePickerFileType("All files") { Patterns = new[] { "*" } },
              },
      });

      var input = picked.FirstOrDefault()?.TryGetLocalPath();
      if (input == null) {
        return;
      }

      var ext = Path.GetExtension(input).ToLowerInvariant();
      if (ext == ".bin") {
        ext = ".log";
      }

      var suggested = Path.GetFileNameWithoutExtension(input) + "-anon" + ext;
      var save = await sp.SaveFilePickerAsync(new FilePickerSaveOptions {
        Title = "Save anonymised log",
        SuggestedFileName = suggested,
        DefaultExtension = ext.TrimStart('.'),
      });

      var output = save?.TryGetLocalPath();
      if (output == null) {
        return;
      }

      AppendLog($"Anonymising {input} -> {output} …");
      await Task.Run(() => Privacy.anonymise(input, output));
      AppendLog("Anon Log: done.");
    } catch (Exception ex) {
      AppendLog("Anon Log failed: " + ex.Message);
    }
  }
}
