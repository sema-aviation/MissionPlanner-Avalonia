using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Input;
using Avalonia.Threading;
using BruTile.Cache;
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
  private readonly WritableLayer _mission = new() { Name = "Mission" };
  private readonly WritableLayer _fence = new() { Name = "Fence" };
  private readonly WritableLayer _rally = new() { Name = "Rally" };
  private readonly WritableLayer _guided = new() { Name = "Guided" };
  private readonly WritableLayer _adsb = new() { Name = "ADSB" };
  private readonly WritableLayer _track = new() { Name = "Track" };
  private readonly WritableLayer _vehicle = new() { Name = "Vehicle" };
  private readonly DispatcherTimer _timer;
  private bool _centered;
  private MPoint? _lastTrackPt;
  private readonly Queue<Coordinate> _trackPts = new();
  private bool _wasMapRotation;
  private bool _settingsDirty;
  private bool _attached;
  private int _lastWpHash;
  private int _lastFenceHash;
  private int _lastRallyHash;
  private (double Lat, double Lng)? _guidedTarget;
  private readonly ConcurrentDictionary<string, (MissionPlanner.Utilities.adsb.PointLatLngAltHdg Plane, DateTime SeenUtc)> _adsbPlanes = new();
  private bool _adsbDirty;

  // Cached map settings to avoid 8+ Settings.Instance lookups per 300ms tick.
  private string _tipTemplate = "";
  private bool _mapRotation;
  private bool _distToHomeLine = true;
  private int _trackLength = 200;
  private double _bearingLenPx = 500;
  private bool _dispHeading = true;
  private bool _dispNavBearing = true;
  private bool _dispCog = true;
  private bool _dispTarget = true;
  private bool _dispRadius = true;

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

  internal static FileCache? TryCreateTileCache(string providerName) {
    try {
      string dir = Path.Combine(Services.AppPaths.CacheRoot, "tiles", providerName);
      Directory.CreateDirectory(dir);
      return new FileCache(dir, "tile");
    } catch {
      return null;
    }
  }

  public MapView() {
    var map = new Map { BackColor = new Color(0x26, 0x27, 0x28) };
    var esri = new HttpTileSource(
        new GlobalSphericalMercator(),
        "https://services.arcgisonline.com/ArcGIS/rest/services/World_Imagery/MapServer/tile/{z}/{y}/{x}",
        name: "Esri World Imagery",
        persistentCache: TryCreateTileCache("EsriWorldImagery"),
        attribution: new BruTile.Attribution("© Esri")
    );
    map.Layers.Add(new TileLayer(esri) { Name = "Satellite" });

    map.Layers.Add(_fence);
    map.Layers.Add(_mission);
    map.Layers.Add(_rally);
    map.Layers.Add(_track);
    map.Layers.Add(_guided);
    map.Layers.Add(_adsb);
    _vehicle.Style = MavMarker.Vehicle(0);
    map.Layers.Add(_vehicle);

    map.Navigator.Limiter = new Mapsui.Limiting.ViewportLimiterKeepWithinExtent();
    Map = map;

    ReloadCachedSettings();
    _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ReadTimerIntervalMs()) };
    _timer.Tick += (_, _) => UpdateVehicle();
  }

  private void ReloadCachedSettings() {
    try {
      var s = MissionPlanner.Utilities.Settings.Instance;
      _tipTemplate = s.GetString("mapicondesc", "");
      _mapRotation = s.GetBoolean("CHK_maprotation", false);
      _distToHomeLine = s.GetBoolean("CHK_disttohomeflightdata", true);
      _trackLength = Math.Clamp(s.GetInt32("NUM_tracklength", 200), 0, 10000);
      _bearingLenPx = s.GetInt32("GMapMarkerBase_Length", 500);
      _dispHeading = s.GetBoolean("GMapMarkerBase_DisplayHeading", true);
      _dispNavBearing = s.GetBoolean("GMapMarkerBase_DisplayNavBearing", true);
      _dispCog = s.GetBoolean("GMapMarkerBase_DisplayCOG", true);
      _dispTarget = s.GetBoolean("GMapMarkerBase_DisplayTarget", true);
      _dispRadius = s.GetBoolean("GMapMarkerBase_DisplayRadius", true);
    } catch {
    }
  }

  private static bool IsNullIsland(double lat, double lng) =>
      Math.Abs(lat) < 1e-7 && Math.Abs(lng) < 1e-7;

  public void SetGuidedTarget(double lat, double lng) {
    if (!double.IsFinite(lat) || !double.IsFinite(lng) || IsNullIsland(lat, lng)) {
      _guidedTarget = null;
      _guided.Clear();
      _guided.DataHasChanged();
      return;
    }
    _guidedTarget = (Math.Clamp(lat, -85.0511, 85.0511), Math.Clamp(lng, -180.0, 180.0));
    var (gx, gy) = SphericalMercator.FromLonLat(_guidedTarget.Value.Lng, _guidedTarget.Value.Lat);
    if (!double.IsFinite(gx) || !double.IsFinite(gy)) {
      return;
    }
    _guided.Clear();
    var feat = new PointFeature(new MPoint(gx, gy));
    feat.Styles.Add(_guidedSymbolStyle);
    feat.Styles.Add(_guidedLabelStyle);
    _guided.Add(feat);
    _guided.DataHasChanged();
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
    _attached = true;
    AppState.PlannerSettingChanged += OnPlannerSettingChanged;
    MissionPlanner.MAVLinkInterface.UpdateADSBPlanePosition += OnAdsbPlaneUpdate;
    ReloadCachedSettings();
    _timer.Interval = TimeSpan.FromMilliseconds(ReadTimerIntervalMs());
    if (IsEffectivelyVisible) {
      _timer.Start();
    }
  }

  protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e) {
    base.OnDetachedFromVisualTree(e);
    _attached = false;
    AppState.PlannerSettingChanged -= OnPlannerSettingChanged;
    MissionPlanner.MAVLinkInterface.UpdateADSBPlanePosition -= OnAdsbPlaneUpdate;
    _timer.Stop();
  }

  private void OnAdsbPlaneUpdate(object? sender, MissionPlanner.Utilities.adsb.PointLatLngAltHdg plane) {
    try {
      if (plane == null || !double.IsFinite(plane.Lat) || !double.IsFinite(plane.Lng)) {
        return;
      }
      var key = !string.IsNullOrWhiteSpace(plane.Tag)
          ? plane.Tag
          : plane.CallSign ?? $"{plane.Lat:F4},{plane.Lng:F4}";
      _adsbPlanes[key] = (plane, DateTime.UtcNow);
      _adsbDirty = true;
    } catch {
    }
  }

  protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
    base.OnPropertyChanged(change);
    if (change.Property == IsVisibleProperty && _attached) {
      if (IsEffectivelyVisible) {
        if (!_timer.IsEnabled) {
          _timer.Start();
        }
      } else if (_timer.IsEnabled) {
        _timer.Stop();
      }
    }
  }

  private void OnPlannerSettingChanged(string key) {
    if (key is "SlowMachine" or "NUM_tracklength" or "CHK_maprotation"
        or "CHK_disttohomeflightdata" or "mapicondesc" or "GMapMarkerBase_Length"
        or "GMapMarkerBase_DisplayCOG" or "GMapMarkerBase_DisplayHeading"
        or "GMapMarkerBase_DisplayNavBearing" or "GMapMarkerBase_DisplayRadius"
        or "GMapMarkerBase_DisplayTarget") {
      Dispatcher.UIThread.Post(() => {
        ReloadCachedSettings();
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
    if (!LiveVehicle) {
      return;
    }
    if (!IsEffectivelyVisible) {
      _timer.Stop();
      return;
    }
    try {
      UpdateOperationalOverlays();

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
      if (!string.IsNullOrWhiteSpace(_tipTemplate)) {
        vehFeature.Styles.Add(new LabelStyle {
          Text = FormatVehicleTooltip(_tipTemplate, cs),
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

      if (_mapRotation) {
        Map.Navigator.RotateTo(-yaw);
        _wasMapRotation = true;
      } else if (_wasMapRotation) {
        Map.Navigator.RotateTo(0);
        _wasMapRotation = false;
      }

      if (_distToHomeLine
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

      DrawBearingOverlays(cs, pt, lat);
      _vehicle.DataHasChanged();

      AppendTrack(pt);
    } catch {
    }
  }

  private void UpdateOperationalOverlays() {
    var mav = AppState.comPort.MAV;
    if (mav == null) {
      return;
    }

    // 1. Mission route, waypoints, and Home icon.
    try {
      var wps = mav.wps.Values.OrderBy(w => w.seq).ToArray();
      var home = mav.cs?.HomeLocation;
      int wpHash = HashCode.Combine(wps.Length, home?.Lat ?? 0, home?.Lng ?? 0,
          wps.Length > 0 ? wps[0].x : 0, wps.Length > 1 ? wps[^1].x : 0);
      if (wpHash != _lastWpHash) {
        _lastWpHash = wpHash;
        _mission.Clear();
        var routeCoords = new List<Coordinate>();
        foreach (var wp in wps) {
          double wlat = wp.x;
          double wlng = wp.y;
          if (!double.IsFinite(wlat) || !double.IsFinite(wlng) || IsNullIsland(wlat, wlng)) {
            continue;
          }
          var (wx, wy) = SphericalMercator.FromLonLat(
              Math.Clamp(wlng, -180.0, 180.0), Math.Clamp(wlat, -85.0511, 85.0511));
          if (!double.IsFinite(wx) || !double.IsFinite(wy)) {
            continue;
          }
          var pt = new PointFeature(new MPoint(wx, wy));
          bool isHome = wp.seq == 0;
          pt.Styles.Add(isHome ? _homeSymbolStyle : _wpSymbolStyle);
          pt.Styles.Add(new LabelStyle {
            Text = isHome ? "H" : wp.seq.ToString(),
            ForeColor = Color.White,
            BackColor = new Brush(new Color(0, 0, 0, 160)),
            Font = new Font { Size = 10, Bold = true },
            Offset = new Offset(0, -16),
          });
          _mission.Add(pt);
          if (!isHome) {
            routeCoords.Add(new Coordinate(wx, wy));
          }
        }
        if (wps.Length == 0 && home != null && double.IsFinite(home.Lat) && double.IsFinite(home.Lng)
            && !IsNullIsland(home.Lat, home.Lng)) {
          var (hx, hy) = SphericalMercator.FromLonLat(
              Math.Clamp(home.Lng, -180.0, 180.0), Math.Clamp(home.Lat, -85.0511, 85.0511));
          if (double.IsFinite(hx) && double.IsFinite(hy)) {
            var hf = new PointFeature(new MPoint(hx, hy));
            hf.Styles.Add(_homeSymbolStyle);
            hf.Styles.Add(_homeLabelStyle);
            _mission.Add(hf);
          }
        }
        if (routeCoords.Count >= 2) {
          var route = new GeometryFeature { Geometry = new LineString(routeCoords.ToArray()) };
          route.Styles.Add(_missionRouteStyle);
          _mission.Add(route);
        }
        _mission.DataHasChanged();
      }
    } catch {
    }

    // 2. Geofence polygon overlay.
    try {
      var fps = mav.fencepoints.Values.OrderBy(f => f.seq).ToArray();
      int fenceHash = HashCode.Combine(fps.Length,
          fps.Length > 0 ? fps[0].x : 0, fps.Length > 0 ? fps[^1].y : 0);
      if (fenceHash != _lastFenceHash) {
        _lastFenceHash = fenceHash;
        _fence.Clear();
        var polyCoords = new List<Coordinate>();
        foreach (var fp in fps) {
          double flat = fp.x / 1e7;
          double flng = fp.y / 1e7;
          if (!double.IsFinite(flat) || !double.IsFinite(flng) || IsNullIsland(flat, flng)) {
            continue;
          }
          var (fx, fy) = SphericalMercator.FromLonLat(
              Math.Clamp(flng, -180.0, 180.0), Math.Clamp(flat, -85.0511, 85.0511));
          if (double.IsFinite(fx) && double.IsFinite(fy)) {
            polyCoords.Add(new Coordinate(fx, fy));
          }
        }
        if (polyCoords.Count >= 3) {
          polyCoords.Add(polyCoords[0]);
          var ring = new GeometryFeature { Geometry = new LineString(polyCoords.ToArray()) };
          ring.Styles.Add(_fenceStyle);
          _fence.Add(ring);
        }
        _fence.DataHasChanged();
      }
    } catch {
    }

    // 3. Rally points overlay.
    try {
      var rps = mav.rallypoints.Values.OrderBy(r => r.seq).ToArray();
      int rallyHash = HashCode.Combine(rps.Length,
          rps.Length > 0 ? rps[0].x : 0, rps.Length > 0 ? rps[^1].y : 0);
      if (rallyHash != _lastRallyHash) {
        _lastRallyHash = rallyHash;
        _rally.Clear();
        foreach (var rp in rps) {
          double rlat = rp.x / 1e7;
          double rlng = rp.y / 1e7;
          if (!double.IsFinite(rlat) || !double.IsFinite(rlng) || IsNullIsland(rlat, rlng)) {
            continue;
          }
          var (rx, ry) = SphericalMercator.FromLonLat(
              Math.Clamp(rlng, -180.0, 180.0), Math.Clamp(rlat, -85.0511, 85.0511));
          if (!double.IsFinite(rx) || !double.IsFinite(ry)) {
            continue;
          }
          var rf = new PointFeature(new MPoint(rx, ry));
          rf.Styles.Add(_rallySymbolStyle);
          rf.Styles.Add(new LabelStyle {
            Text = $"R{rp.seq + 1}",
            ForeColor = Color.White,
            BackColor = new Brush(new Color(0, 0, 0, 160)),
            Font = new Font { Size = 10, Bold = true },
            Offset = new Offset(0, -16),
          });
          _rally.Add(rf);
        }
        _rally.DataHasChanged();
      }
    } catch {
    }

    // 4. Guided target from vehicle telemetry if set externally.
    try {
      var gm = mav.GuidedMode;
      if (double.IsFinite(gm.x) && double.IsFinite(gm.y) && !IsNullIsland(gm.x, gm.y)) {
        double glat = Math.Abs(gm.x) > 90 ? gm.x / 1e7 : gm.x;
        double glng = Math.Abs(gm.y) > 180 ? gm.y / 1e7 : gm.y;
        if (_guidedTarget == null
            || Math.Abs(_guidedTarget.Value.Lat - glat) > 1e-6
            || Math.Abs(_guidedTarget.Value.Lng - glng) > 1e-6) {
          SetGuidedTarget(glat, glng);
        }
      }
    } catch {
    }

    // 5. ADS-B traffic overlay (expires aircraft silent for >60s).
    try {
      var now = DateTime.UtcNow;
      bool expired = false;
      foreach (var kv in _adsbPlanes) {
        if ((now - kv.Value.SeenUtc).TotalSeconds > 60) {
          if (_adsbPlanes.TryRemove(kv.Key, out _)) {
            expired = true;
          }
        }
      }
      if (_adsbDirty || expired) {
        _adsbDirty = false;
        _adsb.Clear();
        foreach (var kv in _adsbPlanes) {
          var v = kv.Value.Plane;
          if (!double.IsFinite(v.Lat) || !double.IsFinite(v.Lng) || IsNullIsland(v.Lat, v.Lng)) {
            continue;
          }
          var (ax, ay) = SphericalMercator.FromLonLat(
              Math.Clamp(v.Lng, -180.0, 180.0), Math.Clamp(v.Lat, -85.0511, 85.0511));
          if (!double.IsFinite(ax) || !double.IsFinite(ay)) {
            continue;
          }
          var af = new PointFeature(new MPoint(ax, ay));
          af.Styles.Add(_adsbSymbolStyle);
          var label = !string.IsNullOrWhiteSpace(v.CallSign)
              ? v.CallSign.Trim('\0', ' ')
              : v.Tag ?? "";
          if (!string.IsNullOrEmpty(label)) {
            af.Styles.Add(new LabelStyle {
              Text = label,
              ForeColor = Color.Yellow,
              BackColor = new Brush(new Color(0, 0, 0, 160)),
              Font = new Font { Size = 9 },
              Offset = new Offset(0, -14),
            });
          }
          _adsb.Add(af);
        }
        _adsb.DataHasChanged();
      }
    } catch {
    }
  }

  private static readonly VectorStyle _missionRouteStyle = new() {
    Line = new Pen(new Color(80, 220, 120), 2.5),
  };
  private static readonly VectorStyle _fenceStyle = new() {
    Line = new Pen(new Color(230, 60, 60), 2),
  };
  private static readonly SymbolStyle _wpSymbolStyle = new() {
    SymbolType = SymbolType.Ellipse,
    SymbolScale = 0.45,
    Fill = new Brush(new Color(50, 180, 90)),
    Outline = new Pen(Color.White, 1.5),
  };
  private static readonly SymbolStyle _homeSymbolStyle = new() {
    SymbolType = SymbolType.Ellipse,
    SymbolScale = 0.55,
    Fill = new Brush(new Color(40, 120, 240)),
    Outline = new Pen(Color.White, 2),
  };
  private static readonly LabelStyle _homeLabelStyle = new() {
    Text = "H",
    ForeColor = Color.White,
    BackColor = new Brush(new Color(0, 0, 0, 160)),
    Font = new Font { Size = 10, Bold = true },
    Offset = new Offset(0, -16),
  };
  private static readonly SymbolStyle _rallySymbolStyle = new() {
    SymbolType = SymbolType.Triangle,
    SymbolScale = 0.5,
    Fill = new Brush(new Color(180, 80, 240)),
    Outline = new Pen(Color.White, 1.5),
  };
  private static readonly SymbolStyle _guidedSymbolStyle = new() {
    SymbolType = SymbolType.Ellipse,
    SymbolScale = 0.55,
    Fill = new Brush(new Color(255, 140, 0)),
    Outline = new Pen(Color.White, 2),
  };
  private static readonly LabelStyle _guidedLabelStyle = new() {
    Text = "GUIDED",
    ForeColor = Color.Orange,
    BackColor = new Brush(new Color(0, 0, 0, 170)),
    Font = new Font { Size = 10, Bold = true },
    Offset = new Offset(0, -18),
  };
  private static readonly SymbolStyle _adsbSymbolStyle = new() {
    SymbolType = SymbolType.Triangle,
    SymbolScale = 0.45,
    Fill = new Brush(Color.Yellow),
    Outline = new Pen(Color.Black, 1.5),
  };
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

  private void DrawBearingOverlays(MissionPlanner.CurrentState cs, MPoint pt, double latDeg) {
    double resMpp = Map.Navigator.Viewport.Resolution;
    if (!double.IsFinite(resMpp) || resMpp <= 0) {
      return;
    }

    double len = _bearingLenPx * resMpp;
    if (!double.IsFinite(len) || len <= 0) {
      return;
    }

    if (_dispHeading) {
      AddBearingLine(pt, cs.yaw, len, _headingStyle);
    }
    if (_dispNavBearing) {
      AddBearingLine(pt, cs.nav_bearing, len, _navBearingStyle);
    }
    if (_dispCog) {
      AddBearingLine(pt, cs.groundcourse, len, _cogStyle);
    }
    if (_dispTarget) {
      AddBearingLine(pt, cs.target_bearing, len, _targetStyle);
    }
    if (_dispRadius) {
      AddRadiusArc(pt, cs.groundcourse, cs.radius, resMpp, latDeg);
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

  private void AddRadiusArc(MPoint pt, double cogDeg, double radius, double resMpp, double latDeg) {
    if (!double.IsFinite(cogDeg) || !double.IsFinite(radius) || !double.IsFinite(resMpp)
        || resMpp <= 0 || Math.Abs(radius) <= 1) {
      return;
    }

    double cosLat = Math.Max(0.1, Math.Cos(latDeg * Math.PI / 180.0));
    double radiusMerc = radius / cosLat;
    const double desiredLeadDist = 100.0;
    double alpha = desiredLeadDist / radius * (180.0 / Math.PI);
    if (!double.IsFinite(alpha) || Math.Abs(alpha) <= 1) {
      return;
    }
    alpha = Math.Clamp(alpha, -360.0, 360.0);

    // Compass bearing: 0° = North (+Y), 90° = East (+X). Turn center for positive (right) radius is +90° from COG.
    double cog = cogDeg * Math.PI / 180.0;
    double cx = pt.X + Math.Cos(cog) * radiusMerc;
    double cy = pt.Y - Math.Sin(cog) * radiusMerc;
    double startAngle = Math.Atan2(pt.Y - cy, pt.X - cx);
    double sweepRad = -alpha * Math.PI / 180.0;

    var coords = new List<Coordinate>();
    const int steps = 24;
    for (int i = 0; i <= steps; i++) {
      double theta = startAngle + sweepRad * i / steps;
      coords.Add(new Coordinate(cx + Math.Cos(theta) * Math.Abs(radiusMerc),
          cy + Math.Sin(theta) * Math.Abs(radiusMerc)));
    }
    var arc = new GeometryFeature { Geometry = new LineString(coords.ToArray()) };
    arc.Styles.Add(_radiusStyle);
    _vehicle.Add(arc);
  }

  private int ReadTrackLength() => _trackLength;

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
    const int maxStaticPts = 5000;
    int stride = Math.Max(1, pts.Count / maxStaticPts);
    Coordinate? first = null;
    for (int i = 0; i < pts.Count; i += stride) {
      var (lat, lng) = pts[i];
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
