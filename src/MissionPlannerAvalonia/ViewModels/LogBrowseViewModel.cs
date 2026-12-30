using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using MissionPlanner.Utilities;
using MissionPlannerAvalonia.Services;

namespace MissionPlannerAvalonia.ViewModels;

public partial class LogTypeNode : ObservableObject {
  public string Type { get; }
  public ObservableCollection<LogFieldNode> Fields { get; } = new();
  public LogTypeNode(string type) => Type = type;
}

public partial class LogFieldNode : ObservableObject {
  public string Type { get; }
  public string Field { get; }
  public string Display => Field;
  public LogFieldNode(string type, string field) {
    Type = type;
    Field = field;
  }
}

public partial class LogBrowseViewModel : ViewModelBase, IDisposable {
  private static List<GraphPreset>? _cachedPresets;
  private readonly object _logLock = new();
  private DFLogBuffer? _openLog;
  private readonly Dictionary<string, string[]> _formats = new(StringComparer.OrdinalIgnoreCase);

  [ObservableProperty]
  private string _info = "Open a .bin or .log dataflash log.";

  [ObservableProperty]
  private string _status = string.Empty;

  [ObservableProperty]
  private string? _currentPath;

  [ObservableProperty]
  private string? _selectedType;

  [ObservableProperty]
  private string? _selectedField;

  [ObservableProperty]
  private string _fieldExpression = string.Empty;

  [ObservableProperty]
  private GraphPreset? _selectedPreset;

  [ObservableProperty]
  private bool _busy;

  public ObservableCollection<string> MessageTypes { get; } = new();
  public ObservableCollection<string> Fields { get; } = new();
  public ObservableCollection<LogTypeNode> Tree { get; } = new();
  public ObservableCollection<GraphPreset> Presets { get; } = new();

  public IReadOnlyList<(double lat, double lng)> Track { get; private set; } =
      Array.Empty<(double, double)>();

  public IReadOnlyList<(double time, double lat, double lng)> TimedTrack { get; private set; } =
      Array.Empty<(double, double, double)>();

  public event Action? TrackChanged;

  public (double lat, double lng)? NearestTrackSample(double timeSec) {
    var tt = TimedTrack;
    if (tt.Count == 0 || !double.IsFinite(timeSec)) {
      return null;
    }
    int lo = 0, hi = tt.Count - 1;
    while (lo < hi) {
      int mid = (lo + hi) >> 1;
      if (tt[mid].time < timeSec) {
        lo = mid + 1;
      } else {
        hi = mid;
      }
    }
    int bestIdx = lo;
    if (lo > 0 && Math.Abs(tt[lo - 1].time - timeSec) < Math.Abs(tt[lo].time - timeSec)) {
      bestIdx = lo - 1;
    }
    return (tt[bestIdx].lat, tt[bestIdx].lng);
  }

  public LogBrowseViewModel() {
    foreach (var p in GetCachedPresets()) {
      Presets.Add(p);
    }
  }

  partial void OnSelectedTypeChanged(string? value) {
    Fields.Clear();
    if (value != null && _formats.TryGetValue(value, out var fields)) {
      foreach (var f in fields) {
        Fields.Add(f);
      }
    }
    SelectedField = Fields.FirstOrDefault();
  }

  public async Task LoadFileAsync(string path) {
    CurrentPath = path;
    Busy = true;
    Status = "Parsing log…";
    try {
      var (log, summary, formats, types, track, timedTrack) = await Task.Run(() => Parse(path));
      lock (_logLock) {
        _openLog?.Dispose();
        _openLog = log;
      }
      _formats.Clear();
      foreach (var kv in formats) {
        _formats[kv.Key] = kv.Value;
      }
      MessageTypes.Clear();
      Tree.Clear();
      foreach (var t in types) {
        MessageTypes.Add(t);
        var node = new LogTypeNode(t);
        foreach (var f in formats[t]) {
          node.Fields.Add(new LogFieldNode(t, f));
        }
        Tree.Add(node);
      }
      Track = track;
      TimedTrack = timedTrack;
      Info = summary;
      SelectedType = MessageTypes.FirstOrDefault();
      Status = $"Loaded {types.Count} message types.";
      TrackChanged?.Invoke();
    } catch (Exception ex) {
      Info = $"Failed to read log:\n{ex.Message}";
      Status = "Parse failed.";
    } finally {
      Busy = false;
    }
  }

  public (IReadOnlyList<double> xs, IReadOnlyList<double> ys)? ReadCurve(string type, string field) {
    if (CurrentPath == null) {
      return null;
    }
    IReadOnlyList<(double time, double value)> series;
    lock (_logLock) {
      series = _openLog != null
          ? DataFlashLog.ReadField(_openLog, type, field)
          : DataFlashLog.ReadField(CurrentPath, type, field);
    }
    if (series.Count == 0) {
      return null;
    }
    var xs = new double[series.Count];
    var ys = new double[series.Count];
    for (int i = 0; i < series.Count; i++) {
      xs[i] = series[i].time;
      ys[i] = series[i].value;
    }
    return (xs, ys);
  }

  private static readonly System.Text.RegularExpressions.Regex _fieldRef =
      new(@"[A-Za-z_][A-Za-z0-9_]*\.[A-Za-z_][A-Za-z0-9_]*",
          System.Text.RegularExpressions.RegexOptions.Compiled);

  public static bool IsExpression(string s) => s.IndexOfAny(new[] { '(', ')', '+', '-', '*', '/' }) >= 0;

  public (IReadOnlyList<double> xs, IReadOnlyList<double> ys)? ReadExpressionCurve(string expr) {
    if (CurrentPath == null) {
      return null;
    }
    var refs = _fieldRef.Matches(expr).Select(m => m.Value).Distinct().ToList();
    if (refs.Count == 0) {
      return null;
    }
    var types = refs.Select(r => r.Split('.', 2)[0]).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    if (types.Count != 1) {
      return null;
    }
    var msgType = types[0];
    var fieldNames = refs.Select(r => r.Split('.', 2)[1]).ToList();
    Dictionary<string, List<(double time, double value)>> byField;
    lock (_logLock) {
      if (_openLog != null) {
        byField = DataFlashLog.ReadFields(_openLog, msgType, fieldNames);
      } else {
        using var tmp = new DFLogBuffer(CurrentPath);
        byField = DataFlashLog.ReadFields(tmp, msgType, fieldNames);
      }
    }
    var series = new Dictionary<string, List<(double time, double value)>>(refs.Count);
    foreach (var r in refs) {
      var field = r.Split('.', 2)[1];
      if (!byField.TryGetValue(field, out var s) || s.Count == 0) {
        return null;
      }
      series[r] = s;
    }
    var compiled = CompileExpression(expr, refs);
    if (compiled == null) {
      return null;
    }
    int n = series.Values.Min(s => s.Count);
    var xs = new List<double>(n);
    var ys = new List<double>(n);
    var time = series[refs[0]];
    var sample = new double[refs.Count];
    for (int i = 0; i < n; i++) {
      for (int k = 0; k < refs.Count; k++) {
        sample[k] = series[refs[k]][i].value;
      }
      double v = compiled(sample);
      if (double.IsFinite(v)) {
        xs.Add(time[i].time);
        ys.Add(v);
      }
    }
    return xs.Count > 0 ? (xs, ys) : null;
  }

  public static double? EvalExpression(string expr, IReadOnlyList<string> refs,
      IReadOnlyDictionary<string, double> values) {
    var compiled = CompileExpression(expr, refs);
    if (compiled == null) {
      return null;
    }
    var sample = new double[refs.Count];
    for (int i = 0; i < refs.Count; i++) {
      sample[i] = values[refs[i]];
    }
    double v = compiled(sample);
    return double.IsFinite(v) ? v : null;
  }

  private static Func<double[], double>? CompileExpression(string expr, IReadOnlyList<string> refs) {
    try {
      var parser = new SimpleExprParser(expr, refs);
      return parser.Parse();
    } catch {
      return null;
    }
  }

  private sealed class SimpleExprParser {
    private readonly string _src;
    private readonly IReadOnlyList<string> _refs;
    private int _pos;

    public SimpleExprParser(string src, IReadOnlyList<string> refs) {
      _src = src;
      _refs = refs;
    }

    public Func<double[], double> Parse() {
      var fn = ParseAddSub();
      SkipWs();
      if (_pos < _src.Length) {
        throw new FormatException("Unexpected trailing characters");
      }
      return fn;
    }

    private Func<double[], double> ParseAddSub() {
      var left = ParseMulDiv();
      while (true) {
        SkipWs();
        if (_pos < _src.Length && (_src[_pos] == '+' || _src[_pos] == '-')) {
          char op = _src[_pos++];
          var right = ParseMulDiv();
          var l = left;
          var r = right;
          left = op == '+' ? v => l(v) + r(v) : v => l(v) - r(v);
        } else {
          return left;
        }
      }
    }

    private Func<double[], double> ParseMulDiv() {
      var left = ParseUnary();
      while (true) {
        SkipWs();
        if (_pos < _src.Length && (_src[_pos] == '*' || _src[_pos] == '/')) {
          char op = _src[_pos++];
          var right = ParseUnary();
          var l = left;
          var r = right;
          left = op == '*' ? v => l(v) * r(v) : v => l(v) / r(v);
        } else {
          return left;
        }
      }
    }

    private Func<double[], double> ParseUnary() {
      SkipWs();
      if (_pos < _src.Length && _src[_pos] == '+') {
        _pos++;
        return ParseUnary();
      }
      if (_pos < _src.Length && _src[_pos] == '-') {
        _pos++;
        var inner = ParseUnary();
        return v => -inner(v);
      }
      return ParsePrimary();
    }

    private Func<double[], double> ParsePrimary() {
      SkipWs();
      if (_pos >= _src.Length) {
        throw new FormatException("Unexpected end of expression");
      }
      if (_src[_pos] == '(') {
        _pos++;
        var inner = ParseAddSub();
        SkipWs();
        if (_pos >= _src.Length || _src[_pos] != ')') {
          throw new FormatException("Missing ')'");
        }
        _pos++;
        return inner;
      }
      for (int i = 0; i < _refs.Count; i++) {
        string r = _refs[i];
        if (_src.AsSpan(_pos).StartsWith(r, StringComparison.Ordinal)) {
          _pos += r.Length;
          int idx = i;
          return v => v[idx];
        }
      }
      int start = _pos;
      while (_pos < _src.Length && (char.IsDigit(_src[_pos]) || _src[_pos] == '.'
          || _src[_pos] == 'e' || _src[_pos] == 'E'
          || ((_src[_pos] == '+' || _src[_pos] == '-') && _pos > start
              && (_src[_pos - 1] == 'e' || _src[_pos - 1] == 'E')))) {
        _pos++;
      }
      if (_pos > start && double.TryParse(_src.AsSpan(start, _pos - start),
          System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture,
          out double lit)) {
        return _ => lit;
      }
      throw new FormatException("Invalid token in expression");
    }

    private void SkipWs() {
      while (_pos < _src.Length && char.IsWhiteSpace(_src[_pos])) {
        _pos++;
      }
    }
  }

  public (string type, string field)? ResolveField() {
    var expr = FieldExpression?.Trim();
    if (!string.IsNullOrEmpty(expr) && expr.Contains('.')) {
      var parts = expr.Split('.', 2);
      var t = parts[0].Trim();
      var f = parts[1].Trim();
      if (t.Length > 0 && f.Length > 0) {
        return (t, f);
      }
    }
    if (!string.IsNullOrEmpty(SelectedType) && !string.IsNullOrEmpty(SelectedField)) {
      return (SelectedType!, SelectedField!);
    }
    return null;
  }

  public IReadOnlyList<(double x, string label)> ReadOverlay(string type, string labelField) {
    if (CurrentPath == null || !_formats.ContainsKey(type)) {
      return Array.Empty<(double, string)>();
    }
    lock (_logLock) {
      if (_openLog != null) {
        return DataFlashLog.ReadOverlay(_openLog, type, labelField);
      }
      using var tmp = new DFLogBuffer(CurrentPath);
      return DataFlashLog.ReadOverlay(tmp, type, labelField);
    }
  }

  public (IReadOnlyList<string> columns, IReadOnlyList<IReadOnlyList<string>> rows) ReadRows(
      string type, int maxRows = 5000) {
    if (CurrentPath == null || !_formats.TryGetValue(type, out var fields) || fields.Length == 0) {
      return (Array.Empty<string>(), Array.Empty<IReadOnlyList<string>>());
    }
    lock (_logLock) {
      if (_openLog != null) {
        return DataFlashLog.ReadRows(_openLog, type, fields, maxRows);
      }
      using var tmp = new DFLogBuffer(CurrentPath);
      return DataFlashLog.ReadRows(tmp, type, fields, maxRows);
    }
  }

  private static (DFLogBuffer log, string summary, Dictionary<string, string[]> formats,
      List<string> types,
      IReadOnlyList<(double lat, double lng)> track,
      IReadOnlyList<(double time, double lat, double lng)> timedTrack) Parse(string path) {
    var formats = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
    var log = new DFLogBuffer(path);
    try {
      var types = log.SeenMessageTypes
          .Where(t => !string.IsNullOrEmpty(t))
          .Distinct(StringComparer.OrdinalIgnoreCase)
          .OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
          .ToList();

      foreach (var t in types) {
        formats[t] = log.dflog.logformat.TryGetValue(t, out var lbl) && lbl.FieldNames != null
            ? lbl.FieldNames.ToArray()
            : Array.Empty<string>();
      }

      var fullTrack = new List<(double lat, double lng, double alt, DateTime time)>();
      var timedTrack = new List<(double time, double lat, double lng)>();
      if (types.Contains("GPS", StringComparer.OrdinalIgnoreCase)) {
        foreach (var item in log.GetEnumeratorType(new[] { "GPS" })) {
          if (!double.TryParse(item["Lat"], System.Globalization.NumberStyles.Any,
                  System.Globalization.CultureInfo.InvariantCulture, out var lat) ||
              !double.TryParse(item["Lng"], System.Globalization.NumberStyles.Any,
                  System.Globalization.CultureInfo.InvariantCulture, out var lng)) {
            continue;
          }
          if (!double.IsFinite(lat) || !double.IsFinite(lng)
              || (lat == 0 && lng == 0) || lat is < -90 or > 90 || lng is < -180 or > 180) {
            continue;
          }
          timedTrack.Add((item.timems / 1000.0, lat, lng));
          if (int.TryParse(item["Status"], System.Globalization.NumberStyles.Integer,
                  System.Globalization.CultureInfo.InvariantCulture, out var status)
              && status >= 3
              && double.TryParse(item["Alt"], System.Globalization.NumberStyles.Any,
                  System.Globalization.CultureInfo.InvariantCulture, out var alt)
              && double.IsFinite(alt)) {
            fullTrack.Add((lat, lng, alt, item.time));
          }
        }
      }
      var track = fullTrack.Select(p => (p.lat, p.lng)).ToList();
      var summary = BuildSummary(path, types.Count, fullTrack);
      return (log, summary, formats, types, track, timedTrack);
    } catch {
      log.Dispose();
      throw;
    }
  }

  public void Dispose() {
    lock (_logLock) {
      _openLog?.Dispose();
      _openLog = null;
    }
  }

  private static string BuildSummary(
      string path, int typeCount,
      IReadOnlyList<(double lat, double lng, double alt, DateTime time)> track) {
    var fi = new FileInfo(path);
    string trackInfo;
    if (track.Count > 0) {
      var duration = track[^1].time - track[0].time;
      var maxAlt = track.Max(p => p.alt);
      trackInfo = $"GPS: {track.Count} pts, {duration:hh\\:mm\\:ss}, max alt {maxAlt:0.#} m";
    } else {
      trackInfo = "GPS: no 3D-fix track";
    }
    return $"{fi.Name}\n{fi.Length / 1024.0 / 1024.0:0.0} MB\n{typeCount} msg types\n{trackInfo}";
  }

  private static List<GraphPreset> GetCachedPresets() =>
      _cachedPresets ??= LoadPresets();

  private static List<GraphPreset> LoadPresets() {
    foreach (var dir in PresetDirs()) {
      var list = GraphPresets.LoadDirectory(dir);
      if (list.Count > 0) {
        return list;
      }
    }
    return new List<GraphPreset>();
  }

  private static IEnumerable<string> PresetDirs() {
    var baseDir = AppContext.BaseDirectory;
    yield return Path.Combine(baseDir, "graphs");
    var dir = new DirectoryInfo(baseDir);
    for (int i = 0; i < 8 && dir != null; i++, dir = dir.Parent) {
      yield return Path.Combine(dir.FullName, "external", "MissionPlanner", "graphs");
    }
  }
}
