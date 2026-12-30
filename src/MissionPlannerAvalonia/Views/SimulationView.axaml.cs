using System;
using System.IO;
using Avalonia.Controls;
using BruTile.Cache;
using BruTile.Predefined;
using BruTile.Web;
using Mapsui;
using Mapsui.Extensions;
using Mapsui.Layers;
using Mapsui.Projections;
using Mapsui.Styles;
using Mapsui.Tiling.Layers;
using Mapsui.UI.Avalonia;
using MissionPlannerAvalonia.Services;
using MissionPlannerAvalonia.ViewModels;

namespace MissionPlannerAvalonia.Views;

public partial class SimulationView : UserControl {
  private const double _hitThresholdPx = 24;
  private const double _tapThresholdPx = 8;

  private readonly MapControl _map = new();
  private readonly WritableLayer _home = new() { Name = "SitlHome" };

  private bool _draggingHome;
  private Mapsui.Manipulations.ScreenPosition _pressScreen;
  private bool _centered;

  public SimulationView() {
    InitializeComponent();
    BuildMap();
    MapHost.Children.Add(_map);
    DataContextChanged += (_, _) => OnDataContextChanged();
  }

  private SimulationViewModel? Vm => DataContext as SimulationViewModel;

  private static (double x, double y) SafeMercator(double lng, double lat) {
    double safeLng = double.IsFinite(lng) ? Math.Clamp(lng, -180.0, 180.0) : 0.0;
    double safeLat = double.IsFinite(lat) ? Math.Clamp(lat, -85.0511, 85.0511) : 0.0;
    return SphericalMercator.FromLonLat(safeLng, safeLat);
  }

  private void BuildMap() {
    var map = new Map { BackColor = new Color(0x26, 0x27, 0x28) };

    IPersistentCache<byte[]>? cache = null;
    try {
      var cacheDir = Path.Combine(AppPaths.CacheRoot, "tiles", "GoogleSatelliteMap");
      Directory.CreateDirectory(cacheDir);
      cache = new FileCache(cacheDir, "tile", TimeSpan.FromDays(30));
    } catch {
    }

    var src = new HttpTileSource(
        new GlobalSphericalMercator(),
        "https://mt1.google.com/vt/lyrs=s&x={x}&y={y}&z={z}",
        name: "GoogleSatelliteMap",
        persistentCache: cache,
        attribution: new BruTile.Attribution("Google"));
    map.Layers.Add(new TileLayer(src) { Name = "Satellite" });
    map.Layers.Add(_home);
    _map.Map = map;

    _map.MapPointerPressed += OnMapPressed;
    _map.MapPointerMoved += OnMapMoved;
    _map.MapPointerReleased += OnMapReleased;
  }

  private void OnDataContextChanged() {
    RedrawHome();
    if (Vm == null || _centered) {
      return;
    }

    if (Vm.HomeLat != 0 || Vm.HomeLng != 0) {
      var (x, y) = SafeMercator(Vm.HomeLng, Vm.HomeLat);
      double res = 156543.03392804097 / Math.Pow(2, 16);
      _map.Map.Navigator.CenterOnAndZoomTo(new MPoint(x, y), res);
      _centered = true;
    }
  }

  private void RedrawHome() {
    _home.Clear();
    if (Vm != null && (Vm.HomeLat != 0 || Vm.HomeLng != 0)) {
      var (x, y) = SafeMercator(Vm.HomeLng, Vm.HomeLat);
      var f = new PointFeature(new MPoint(x, y));
      f.Styles.Add(new SymbolStyle {
        SymbolType = SymbolType.Ellipse,
        Fill = new Brush(Color.FromArgb(255, 0, 200, 0)),
        Outline = new Pen(Color.White, 2),
        SymbolScale = 0.7,
      });
      f.Styles.Add(new LabelStyle {
        Text = "H",
        ForeColor = Color.White,
        Font = new Font { Size = 11, Bold = true },
      });
      _home.Add(f);
    }
    _home.DataHasChanged();
  }

  private void OnMapPressed(object? sender, MapEventArgs e) {
    _pressScreen = e.ScreenPosition;
    if (HitHome(e.ScreenPosition)) {
      _draggingHome = true;
      e.Handled = true;
    }
  }

  private void OnMapMoved(object? sender, MapEventArgs e) {
    if (!_draggingHome) {
      return;
    }

    var (lng, lat) = SphericalMercator.ToLonLat(e.WorldPosition.X, e.WorldPosition.Y);
    Vm?.SetHome(lat, lng, fetchAltitude: false);
    RedrawHome();
    e.Handled = true;
  }

  private void OnMapReleased(object? sender, MapEventArgs e) {
    if (_draggingHome) {
      _draggingHome = false;
      var (lng, lat) = SphericalMercator.ToLonLat(e.WorldPosition.X, e.WorldPosition.Y);
      Vm?.SetHome(lat, lng, fetchAltitude: true);
      RedrawHome();
      e.Handled = true;
      return;
    }

    if (e.ScreenPosition.Distance(_pressScreen) <= _tapThresholdPx) {
      var (lng, lat) = SphericalMercator.ToLonLat(e.WorldPosition.X, e.WorldPosition.Y);
      Vm?.SetHome(lat, lng, fetchAltitude: true);
      RedrawHome();
    }
  }

  private bool HitHome(Mapsui.Manipulations.ScreenPosition screen) {
    if (Vm == null || (Vm.HomeLat == 0 && Vm.HomeLng == 0)) {
      return false;
    }

    var (x, y) = SafeMercator(Vm.HomeLng, Vm.HomeLat);
    var sp = _map.Map.Navigator.Viewport.WorldToScreen(x, y);
    return sp.Distance(screen) <= _hitThresholdPx;
  }
}
