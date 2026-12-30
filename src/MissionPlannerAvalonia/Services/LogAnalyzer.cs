using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using MissionPlanner.Utilities;

namespace MissionPlannerAvalonia.Services;

public enum LogTestStatus { Good, Warn, Fail, NA }

public readonly record struct LogTestResult(string Name, LogTestStatus Status, string Message);

public static class LogAnalyzer {

  public static LogTestStatus Classify(double value, double warn, double fail, bool higherWorse) {
    if (double.IsNaN(value)) {
      return LogTestStatus.NA;
    }
    if (higherWorse) {
      return value >= fail ? LogTestStatus.Fail : value >= warn ? LogTestStatus.Warn : LogTestStatus.Good;
    }
    return value <= fail ? LogTestStatus.Fail : value <= warn ? LogTestStatus.Warn : LogTestStatus.Good;
  }

  public static List<LogTestResult> Analyze(string binPath) {
    using var log = new DFLogBuffer(binPath);
    return new List<LogTestResult> {
      TestVibration(log),
      TestGps(log),
      TestVcc(log),
      TestCompass(log),
      TestMotorBalance(log),
      TestNaN(log),
    };
  }

  public static string Format(IEnumerable<LogTestResult> results) =>
      string.Join("\n", results.Select(r => $"[{r.Status.ToString().ToUpperInvariant()}] {r.Name}: {r.Message}"));

  private static IReadOnlyList<double> Vals(DFLogBuffer log, string type, string field) =>
      DataFlashLog.ReadField(log, type, field).Select(v => v.value).ToList();

  private static LogTestResult TestVibration(DFLogBuffer log) {
    var fields = DataFlashLog.ReadFields(log, "VIBE", new[] { "VibeX", "VibeY", "VibeZ" });
    double max = fields.Values.SelectMany(l => l).Select(v => v.value).DefaultIfEmpty(double.NaN).Max();
    if (double.IsNaN(max)) {
      return new("Vibration", LogTestStatus.NA, "no VIBE data");
    }

    return new("Vibration", Classify(max, 30, 60, true),
        string.Format(CultureInfo.InvariantCulture, "max {0:0.0} m/s/s", max));
  }

  private static LogTestResult TestGps(DFLogBuffer log) {
    var sats = Vals(log, "GPS", "NSats");
    if (sats.Count == 0) {
      return new("GPS", LogTestStatus.NA, "no GPS data");
    }
    double minSats = sats.Min();
    return new("GPS", Classify(minSats, 7, 5, false),
        string.Format(CultureInfo.InvariantCulture, "min {0:0} sats", minSats));
  }

  private static LogTestResult TestVcc(DFLogBuffer log) {
    var vcc = Vals(log, "POWR", "Vcc");
    if (vcc.Count == 0) {
      return new("VCC", LogTestStatus.NA, "no POWR data");
    }
    double min = vcc.Min();
    double max = vcc.Max();

    var status = min < 4.3 || max - min > 0.5 ? LogTestStatus.Fail
        : min < 4.6 || max - min > 0.3 ? LogTestStatus.Warn
        : LogTestStatus.Good;
    return new("VCC", status,
        string.Format(CultureInfo.InvariantCulture, "min {0:0.00} V, spread {1:0.00} V", min, max - min));
  }

  private static LogTestResult TestCompass(DFLogBuffer log) {
    var fields = DataFlashLog.ReadFields(log, "MAG", new[] { "OfsX", "OfsY", "OfsZ" });
    var x = fields["OfsX"];
    var y = fields["OfsY"];
    var z = fields["OfsZ"];
    if (x.Count == 0) {
      return new("Compass", LogTestStatus.NA, "no MAG data");
    }
    double lx = x[^1].value;
    double ly = y.Count > 0 ? y[^1].value : 0;
    double lz = z.Count > 0 ? z[^1].value : 0;
    double ofs = Math.Sqrt(Sq(lx) + Sq(ly) + Sq(lz));

    return new("Compass", Classify(ofs, 350, 600, true),
        string.Format(CultureInfo.InvariantCulture, "offset magnitude {0:0}", ofs));
  }

  private static LogTestResult TestMotorBalance(DFLogBuffer log) {
    var fields = DataFlashLog.ReadFields(log, "RCOU", new[] { "C1", "C2", "C3", "C4" });
    if (fields.Values.Any(c => c.Count == 0)) {
      return new("Motor balance", LogTestStatus.NA, "no RCOU C1-C4 data");
    }
    var means = fields.Values.Select(c => c.Average(v => v.value)).ToList();
    double spread = means.Max() - means.Min();

    return new("Motor balance", Classify(spread, 150, 300, true),
        string.Format(CultureInfo.InvariantCulture, "output spread {0:0} us", spread));
  }

  private static LogTestResult TestNaN(DFLogBuffer log) {
    foreach (var (type, fields) in new[] { ("ATT", new[] { "Roll", "Pitch" }), ("POS", new[] { "Alt" }) }) {
      foreach (var item in log.GetEnumeratorType(new[] { type })) {
        foreach (var field in fields) {
          var raw = item[field];
          if (raw != null
              && double.TryParse(raw, NumberStyles.Any, CultureInfo.InvariantCulture, out var v)
              && !double.IsFinite(v)) {
            return new("NaN", LogTestStatus.Fail, $"NaN/Inf found in {type}.{field}");
          }
        }
      }
    }
    return new("NaN", LogTestStatus.Good, "no NaNs in ATT/POS");
  }

  private static double Sq(double v) => v * v;
}
