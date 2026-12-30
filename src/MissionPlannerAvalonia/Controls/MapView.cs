using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Input;
using Avalonia.Threading;
using BruTile.Predefined;
using BruTile.Web;
using Mapsui;
using Mapsui.Extensions;
using Mapsui.Layers;
using Mapsui.Nts;
using Mapsui.Projections;
using Mapsui.Styles;
using Mapsui.Tiling.Layers;
using Mapsui.UI.Avalonia;
using NetTopologySuite.Geometries;

namespace MissionPlannerAvalonia.Controls;

public class MapView : MapControl {
  private readonly WritableLayer _track = new() { Name = "Track" };
  private readonly WritableLayer _vehicle = new() { Name = "Vehicle" };
  private readonly DispatcherTimer _timer;
  private bool _centered;
  private MPoint? _lastTrackPt;
  private readonly Queue<Coordinate> _trackPts = new();
  private bool _wasMapRotation;
  private bool _settingsDirty;

  public (double Lat, double Lng) LastClickLatLng { get; private set; }

  public event Action<double, double>? MapLeftClicked;

  public bool AutoPan { get; set; }

  public static readonly StyledProperty<int> ZoomLevelProperty =
      AvaloniaProperty.Register<MapView, int>(nameof(ZoomLevel), 16);

  public int ZoomLevel {
    get => GetValue(ZoomLevelProperty);
    set => SetValue(ZoomLevelProperty, value);
  }

  public event Action<double, double>? CursorMoved;

  static MapView() {
    ZoomLevelProperty.Changed.AddClassHandler<MapView>((m, e) => m.SetZoomLevel((int)e.NewValue!));
  }

  private static double ResolutionForLevel(int level) =>
      156543.03392804097 / Math.Pow(2, level);

  public void SetZoomLevel(int level) {
    level = Math.Clamp(level, 1, 21);
    try {
      Map?.Navigator.ZoomTo(ResolutionForLevel(level));
    } catch {

    }
  }

  public MapView() {

    var map = new Map { BackColor = new Color(0x26, 0x27, 0x28) };
    var esri = new HttpTileSource(
        new GlobalSphericalMercator(),
        "https://services.arcgisonline.com/ArcGIS/rest/services/World_Imagery/MapServer/tile/{z}/{y}/{x}",
        name: "Esri World Imagery",
        attribution: new BruTile.Attribution("© Esri")
    );
    map.Layers.Add(new TileLayer(esri) { Name = "Satellite" });

    map.Layers.Add(_track);
    _vehicle.Style = MavMarker.Vehicle(0);
    map.Layers.Add(_vehicle);

    map.Navigator.Limiter = new Mapsui.Limiting.ViewportLimiterKeepWithinExtent();
    Map = map;

    _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ReadTimerIntervalMs()) };
    _timer.Tick += (_, _) => UpdateVehicle();
  }

  private static int ReadTimerIntervalMs() {
    try {
      return MissionPlanner.Utilities.Settings.Instance.GetBoolean("SlowMachine", false) ? 1000 : 300;
    } catch {
      return 300;
    }
  }

  private double _lastLat = double.NaN;
  private double _lastLng = double.NaN;
  private double _lastYaw = double.NaN;
  private double _lastRes = double.NaN;

  protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e) {
    base.OnAttachedToVisualTree(e);
    AppState.PlannerSettingChanged += OnPlannerSettingChanged;
    _timer.Interval = TimeSpan.FromMilliseconds(ReadTimerIntervalMs());
    _timer.Start();
  }

  protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e) {
    base.OnDetachedFromVisualTree(e);
    AppState.PlannerSettingChanged -= OnPlannerSettingChanged;
    _timer.Stop();
  }

  private void OnPlannerSettingChanged(string key) {
    if (key is "SlowMachine" or "NUM_tracklength" or "CHK_maprotation"
        or "CHK_disttohomeflightdata" or "mapicondesc" or "GMapMarkerBase_Length"
        or "GMapMarkerBase_DisplayCOG" or "GMapMarkerBase_DisplayHeading"
        or "GMapMarkerBase_DisplayNavBearing" or "GMapMarkerBase_DisplayRadius"
        or "GMapMarkerBase_DisplayTarget") {
      Dispatcher.UIThread.Post(() => {
        if (key == "SlowMachine") {
          _timer.Interval = TimeSpan.FromMilliseconds(ReadTimerIntervalMs());
        } else if (key == "NUM_tracklength") {
          TrimTrackToConfiguredLength();
        }
        _settingsDirty = true;
        UpdateVehicle();
      });
    }
  }

  internal static string FormatVehicleTooltip(string template, MissionPlanner.CurrentState cs) {
    if (string.IsNullOrWhiteSpace(template)) {
      return "";
    }
    double alt = double.IsFinite(cs.alt) ? cs.alt : 0;
    double airspeed = double.IsFinite(cs.airspeed) ? cs.airspeed : 0;
    double hdop = double.IsFinite(cs.gpshdop) ? cs.gpshdop : 0;
    double batt = double.IsFinite(cs.battery_voltage) ? cs.battery_voltage : 0;
    var inv = System.Globalization.CultureInfo.InvariantCulture;
    return template
        .Replace("{alt}", alt.ToString("0.0", inv))
        .Replace("{altunit}", MissionPlanner.CurrentState.AltUnit ?? "m")
        .Replace("{airspeed}", airspeed.ToString("0.0", inv))
        .Replace("{speedunit}", MissionPlanner.CurrentState.SpeedUnit ?? "m/s")
        .Replace("{sysid}", (AppState.comPort.MAV?.sysid ?? 0).ToString(inv))
        .Replace("{satcount}", cs.satcount.ToString("0", inv))
        .Replace("{gpshdop}", hdop.ToString("0.0", inv))
        .Replace("{battery_voltage}", batt.ToString("0.0", inv));
  }

  public bool LiveVehicle { get; set; } = true;

  private void UpdateVehicle() {
    if (!LiveVehicle || !IsEffectivelyVisible) {
      return;
    }
    try {
      var cs = AppState.comPort.MAV?.cs;
      if (cs == null || !double.IsFinite(cs.lat) || !double.IsFinite(cs.lng)
          || (cs.lat == 0 && cs.lng == 0)) {
        return;
      }

      double lat = Math.Clamp(cs.lat, -85.0511, 85.0511);
      double lng = Math.Clamp(cs.lng, -180.0, 180.0);
      double yaw = double.IsFinite(cs.yaw) ? cs.yaw : 0;
      double resNow = Map.Navigator.Viewport.Resolution;

      if (!_settingsDirty && _centered && lat == _lastLat && lng == _lastLng
          && Math.Abs(yaw - _lastYaw) < 0.25 && resNow == _lastRes) {
        return;
      }
      _settingsDirty = false;
      _lastLat = lat;
      _lastLng = lng;
      _lastYaw = yaw;
      _lastRes = resNow;

      var (x, y) = SphericalMercator.FromLonLat(lng, lat);
      if (!double.IsFinite(x) || !double.IsFinite(y)) {
        return;
      }
      var pt = new MPoint(x, y);
      _vehicle.Style = MavMarker.Vehicle(yaw);
      _vehicle.Clear();
      var vehFeature = new PointFeature(pt);
      var s = MissionPlanner.Utilities.Settings.Instance;
      var tipTemplate = s.GetString("mapicondesc", "");
      if (!string.IsNullOrWhiteSpace(tipTemplate)) {
        vehFeature.Styles.Add(new LabelStyle {
          Text = FormatVehicleTooltip(tipTemplate, cs),
          ForeColor = Color.White,
          BackColor = new Brush(new Color(0, 0, 0, 170)),
          Font = new Font { Size = 10 },
          Offset = new Offset(0, -24),
        });
      }
      _vehicle.Add(vehFeature);

      if (!_centered) {
        double res = 156543.03392804097 / Math.Pow(2, 16);
        Map.Navigator.CenterOnAndZoomTo(pt, res);
        _centered = true;
      } else if (AutoPan) {
        Map.Navigator.CenterOn(pt);
      }

      bool mapRot = s.GetBoolean("CHK_maprotation", false);
      if (mapRot) {
        Map.Navigator.RotateTo(-yaw);
        _wasMapRotation = true;
      } else if (_wasMapRotation) {
        Map.Navigator.RotateTo(0);
        _wasMapRotation = false;
      }

      if (s.GetBoolean("CHK_disttohomeflightdata", true)
          && cs.HomeLocation != null
          && double.IsFinite(cs.HomeLocation.Lat) && double.IsFinite(cs.HomeLocation.Lng)
          && !(cs.HomeLocation.Lat == 0 && cs.HomeLocation.Lng == 0)) {
        double hLat = Math.Clamp(cs.HomeLocation.Lat, -85.0511, 85.0511);
        double hLng = Math.Clamp(cs.HomeLocation.Lng, -180.0, 180.0);
        var (hx, hy) = SphericalMercator.FromLonLat(hLng, hLat);
        if (double.IsFinite(hx) && double.IsFinite(hy)) {
          var homeLine = new GeometryFeature {
            Geometry = new LineString(new[] { new Coordinate(hx, hy), new Coordinate(pt.X, pt.Y) }),
          };
          homeLine.Styles.Add(_homeDistStyle);
          _vehicle.Add(homeLine);
        }
      }

      DrawBearingOverlays(cs, pt);
      _vehicle.DataHasChanged();

      AppendTrack(pt);
    } catch {
    }
  }

  private static readonly VectorStyle _trackStyle = new() {
    Line = new Pen(new Color(255, 220, 30), 2),
  };

  private static readonly VectorStyle _headingStyle = new() {
    Line = new Pen(new Color(255, 0, 0), 2),
  };
  private static readonly VectorStyle _cogStyle = new() {
    Line = new Pen(new Color(0, 0, 0), 2),
  };
  private static readonly VectorStyle _navBearingStyle = new() {
    Line = new Pen(new Color(0, 128, 0), 2),
  };
  private static readonly VectorStyle _targetStyle = new() {
    Line = new Pen(new Color(255, 165, 0), 2),
  };
  private static readonly VectorStyle _radiusStyle = new() {
    Line = new Pen(new Color(255, 105, 180), 2),
  };
  private static readonly VectorStyle _homeDistStyle = new() {
    Line = new Pen(new Color(255, 255, 255, 160), 1.5) { PenStyle = PenStyle.Dash },
  };

  private void DrawBearingOverlays(MissionPlanner.CurrentState cs, MPoint pt) {
    double resMpp = Map.Navigator.Viewport.Resolution;
    if (!double.IsFinite(resMpp) || resMpp <= 0) {
      return;
    }

    var s = MissionPlanner.Utilities.Settings.Instance;
    double lenPx = s.GetInt32("GMapMarkerBase_Length", 500);
    double len = lenPx * resMpp;
    if (!double.IsFinite(len) || len <= 0) {
      return;
    }

    if (s.GetBoolean("GMapMarkerBase_DisplayHeading", true)) {
      AddBearingLine(pt, cs.yaw, len, _headingStyle);
    }
    if (s.GetBoolean("GMapMarkerBase_DisplayNavBearing", true)) {
      AddBearingLine(pt, cs.nav_bearing, len, _navBearingStyle);
    }
    if (s.GetBoolean("GMapMarkerBase_DisplayCOG", true)) {
      AddBearingLine(pt, cs.groundcourse, len, _cogStyle);
    }
    if (s.GetBoolean("GMapMarkerBase_DisplayTarget", true)) {
      AddBearingLine(pt, cs.target_bearing, len, _targetStyle);
    }
    if (s.GetBoolean("GMapMarkerBase_DisplayRadius", true)) {
      AddRadiusArc(pt, cs.groundcourse, cs.radius, resMpp);
    }
  }

  private void AddBearingLine(MPoint pt, double bearingDeg, double len, VectorStyle style) {
    if (!double.IsFinite(bearingDeg) || !double.IsFinite(len)) {
      return;
    }
    double rad = bearingDeg * Math.PI / 180.0;
    var end = new MPoint(pt.X + Math.Sin(rad) * len, pt.Y + Math.Cos(rad) * len);
    if (!double.IsFinite(end.X) || !double.IsFinite(end.Y)) {
      return;
    }
    var line = new GeometryFeature {
      Geometry = new LineString(new[] { new Coordinate(pt.X, pt.Y), new Coordinate(end.X, end.Y) }),
    };
    line.Styles.Add(style);
    _vehicle.Add(line);
  }

  private void AddRadiusArc(MPoint pt, double cogDeg, double radius, double resMpp) {
    if (!double.IsFinite(cogDeg) || !double.IsFinite(radius) || !double.IsFinite(resMpp)
        || resMpp <= 0 || Math.Abs(radius) <= 1) {
      return;
    }

    const double desiredLeadDist = 100.0;
    double m2pixelwidth = 1.0 / resMpp;
    double alpha = desiredLeadDist * m2pixelwidth / radius * (180.0 / Math.PI);
    if (!double.IsFinite(alpha) || Math.Abs(alpha) <= 1) {
      return;
    }
    alpha = Math.Clamp(alpha, -360.0, 360.0);

    double radiusM = radius;
    double cog = cogDeg * Math.PI / 180.0;
    double cx = pt.X + Math.Cos(cog) * radiusM;
    double cy = pt.Y + Math.Sin(cog) * radiusM;
    double start = (cogDeg - 180.0) * Math.PI / 180.0;

    var coords = new List<Coordinate>();
    const int steps = 24;
    for (int i = 0; i <= steps; i++) {
      double theta = start + alpha * (Math.PI / 180.0) * i / steps;
      coords.Add(new Coordinate(cx + Math.Cos(theta) * radiusM, cy + Math.Sin(theta) * radiusM));
    }
    var arc = new GeometryFeature { Geometry = new LineString(coords.ToArray()) };
    arc.Styles.Add(_radiusStyle);
    _vehicle.Add(arc);
  }

  private static int ReadTrackLength() {
    try {
      return Math.Clamp(MissionPlanner.Utilities.Settings.Instance.GetInt32("NUM_tracklength", 200), 0, 10000);
    } catch {
      return 200;
    }
  }

  private void TrimTrackToConfiguredLength() {
    int maxPts = ReadTrackLength();
    if (maxPts <= 0) {
      ClearTrack();
      return;
    }
    bool trimmed = false;
    while (_trackPts.Count > maxPts) {
      _trackPts.Dequeue();
      trimmed = true;
    }
    if (trimmed) {
      RebuildTrackLayer();
    }
  }

  private void RebuildTrackLayer() {
    _track.Clear();
    if (_trackPts.Count >= 2) {
      var line = new GeometryFeature { Geometry = new LineString(_trackPts.ToArray()) };
      line.Styles.Add(_trackStyle);
      _track.Add(line);
    }
    _track.DataHasChanged();
  }

  private void AppendTrack(MPoint pt) {
    int maxPts = ReadTrackLength();
    if (maxPts <= 0) {
      if (_trackPts.Count > 0) {
        ClearTrack();
      }
      return;
    }

    if (_lastTrackPt is { } prev) {
      double dx = pt.X - prev.X, dy = pt.Y - prev.Y;
      if (dx * dx + dy * dy < 0.25) {
        return;
      }
    }
    _lastTrackPt = pt;
    _trackPts.Enqueue(new Coordinate(pt.X, pt.Y));
    while (_trackPts.Count > maxPts) {
      _trackPts.Dequeue();
    }
    if (_trackPts.Count < 2) {
      return;
    }

    RebuildTrackLayer();
  }

  public void ShowStaticTrack(IReadOnlyList<(double Lat, double Lng)> pts) {
    _track.Clear();
    _trackPts.Clear();
    if (pts.Count == 0) {
      _track.DataHasChanged();
      return;
    }
    Coordinate? first = null;
    foreach (var (lat, lng) in pts) {
      if (!double.IsFinite(lat) || !double.IsFinite(lng) || (lat == 0 && lng == 0)) {
        continue;
      }
      var (x, y) = SphericalMercator.FromLonLat(Math.Clamp(lng, -180.0, 180.0), Math.Clamp(lat, -85.0511, 85.0511));
      if (!double.IsFinite(x) || !double.IsFinite(y)) {
        continue;
      }
      var c = new Coordinate(x, y);
      first ??= c;
      _trackPts.Enqueue(c);
    }
    RebuildTrackLayer();
    if (first != null) {
      double res = 156543.03392804097 / Math.Pow(2, 15);
      Map.Navigator.CenterOnAndZoomTo(new MPoint(first.X, first.Y), res);
      _centered = true;
    }
  }

  public void ShowSampleMarker(double lat, double lng) {
    if (lat == 0 && lng == 0) {
      return;
    }
    var (x, y) = SphericalMercator.FromLonLat(lng, lat);
    var pt = new MPoint(x, y);
    _vehicle.Style = MavMarker.Vehicle(0);
    _vehicle.Clear();
    _vehicle.Add(new PointFeature(pt));
    _vehicle.DataHasChanged();
    Map.Navigator.CenterOn(pt);
  }

  public void ClearTrack() {
    _track.Clear();
    _trackPts.Clear();
    _lastTrackPt = null;
    _track.DataHasChanged();
  }

  private (double Lat, double Lng) ToLatLng(Avalonia.Point screen) {
    var w = Map.Navigator.Viewport.ScreenToWorld(screen.X, screen.Y);
    var (lng, lat) = SphericalMercator.ToLonLat(w.X, w.Y);
    return (lat, lng);
  }

  protected override void OnPointerPressed(PointerPressedEventArgs e) {
    base.OnPointerPressed(e);
    LastClickLatLng = ToLatLng(e.GetPosition(this));
  }

  protected override void OnPointerReleased(PointerReleasedEventArgs e) {
    base.OnPointerReleased(e);
    var ll = ToLatLng(e.GetPosition(this));
    LastClickLatLng = ll;
    if (e.InitialPressMouseButton == MouseButton.Left) {
      MapLeftClicked?.Invoke(ll.Lat, ll.Lng);
    }
  }

  protected override void OnPointerMoved(PointerEventArgs e) {
    base.OnPointerMoved(e);
    if (CursorMoved == null) {
      return;
    }
    var (lat, lng) = ToLatLng(e.GetPosition(this));
    CursorMoved.Invoke(lat, lng);
  }

  public void CenterOn(double lat, double lng) {
    var (x, y) = SphericalMercator.FromLonLat(lng, lat);
    Map.Navigator.CenterOn(new MPoint(x, y));
  }
}
