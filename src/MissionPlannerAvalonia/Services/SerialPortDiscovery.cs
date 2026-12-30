using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MissionPlanner.Comms;

namespace MissionPlannerAvalonia.Services;

/// <summary>
/// Cross-platform serial port enumeration that filters macOS internal/DCD-blocking /dev/tty.*
/// duplicates and Linux /dev/serial/by-id symlink duplicates.
/// </summary>
public static class SerialPortDiscovery {
  private static readonly string[] _internalPorts = {
    "Bluetooth-Incoming-Port",
    "debug-console",
  };

  public static string[] GetPorts() {
    try {
      return DedupePorts(SerialPort.GetPortNames()).ToArray();
    } catch {
      return Array.Empty<string>();
    }
  }

  public static IEnumerable<string> DedupePorts(string[] names) {
    if (names == null || names.Length == 0) {
      return Array.Empty<string>();
    }

    var all = names
        .Where(n => !string.IsNullOrWhiteSpace(n))
        .Distinct(StringComparer.Ordinal)
        .Where(n => !_internalPorts.Any(p => n.Contains(p, StringComparison.OrdinalIgnoreCase)))
        .ToList();

    // On macOS, opening /dev/tty.* blocks in open(2) waiting for DCD; always prefer /dev/cu.*
    var cuDevices = new HashSet<string>(
        all.Where(n => n.Contains("/cu.", StringComparison.Ordinal))
            .Select(n => n.Replace("/cu.", "/tty.", StringComparison.Ordinal)),
        StringComparer.Ordinal);
    var filtered = all.Where(n => !cuDevices.Contains(n)).ToList();

    if (OperatingSystem.IsMacOS()) {
      // Never expose raw /dev/tty.* on macOS even if no matching /dev/cu.* was enumerated.
      filtered = filtered
          .Where(n => !n.StartsWith("/dev/tty.", StringComparison.Ordinal))
          .ToList();
    }

    if (OperatingSystem.IsLinux()) {
      var resolvedTargets = new HashSet<string>(
          filtered.Where(n => !n.StartsWith("/dev/serial/by-id/", StringComparison.Ordinal)),
          StringComparer.Ordinal);
      filtered = filtered.Where(n => {
        if (!n.StartsWith("/dev/serial/by-id/", StringComparison.Ordinal)) {
          return true;
        }
        try {
          var target = new FileInfo(n).ResolveLinkTarget(returnFinalTarget: true)?.FullName;
          return string.IsNullOrEmpty(target) || !resolvedTargets.Contains(target);
        } catch {
          return true;
        }
      }).ToList();

      // Filter phantom Linux /dev/ttyS* ports when USB/ACM/AMA ports exist or sysfs shows no UART.
      filtered = filtered.Where(n => !IsPhantomLinuxTtyS(n)).ToList();
    }

    return filtered.OrderBy(n => n, StringComparer.Ordinal);
  }

  private static bool IsPhantomLinuxTtyS(string port) {
    if (!port.StartsWith("/dev/ttyS", StringComparison.Ordinal)) {
      return false;
    }
    try {
      string name = Path.GetFileName(port);
      string typePath = $"/sys/class/tty/{name}/type";
      if (File.Exists(typePath)) {
        string raw = File.ReadAllText(typePath).Trim();
        // PORT_UNKNOWN == 0 in Linux serial_core.h -> unpopulated legacy 8250 slot.
        return raw == "0";
      }
    } catch {
    }
    return false;
  }
}
