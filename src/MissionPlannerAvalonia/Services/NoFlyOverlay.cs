using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Xml;
using System.Xml.Linq;
using Mapsui;
using Mapsui.Layers;
using Mapsui.Projections;
using Mapsui.Styles;

namespace MissionPlannerAvalonia.Services;

public static class NoFlyOverlay {
  private static readonly Color _noFlyRed = new(220, 0, 0, 255);

  public static ILayer? BuildLayer(string path, string name = "NoFly") {
    var rings = LoadPolygons(path);
    return rings.Count == 0 ? null : BuildLayer(rings, name);
  }

  public static ILayer BuildLayer(IReadOnlyList<IReadOnlyList<(double Lat, double Lng)>> rings,
      string name = "NoFly") {
    var layer = new WritableLayer { Name = name };
    foreach (var ring in rings) {
      if (ring.Count < 2) {
        continue;
      }
      var pts = new List<MPoint>(ring.Count + 1);
      foreach (var (lat, lng) in ring) {
        var (x, y) = SphericalMercator.FromLonLat(lng, lat);
        pts.Add(new MPoint(x, y));
      }

      if (pts.Count > 0 && !pts[0].Equals(pts[^1])) {
        pts.Add(pts[0]);
      }
      AddOutline(layer, pts);
    }
    return layer;
  }

  private const int _maxKmlBytes = 25 * 1024 * 1024;

  public static List<IReadOnlyList<(double Lat, double Lng)>> LoadPolygons(string path) {
    var settings = new XmlReaderSettings {
      DtdProcessing = DtdProcessing.Prohibit,
      XmlResolver = null,
    };
    using var reader = XmlReader.Create(new StringReader(ReadKmlText(path)), settings);
    var doc = XDocument.Load(reader);
    var rings = new List<IReadOnlyList<(double Lat, double Lng)>>();
    foreach (var poly in Descendants(doc.Root, "Polygon")) {

      var coordsEl = Descendants(poly, "outerBoundaryIs")
                         .SelectMany(b => Descendants(b, "coordinates")).FirstOrDefault()
                     ?? Descendants(poly, "coordinates").FirstOrDefault();
      if (coordsEl == null) {
        continue;
      }
      var ring = ParseCoordinates(coordsEl.Value);
      if (ring.Count >= 3) {
        rings.Add(ring);
      }
    }
    return rings;
  }

  private static void AddOutline(WritableLayer layer, IReadOnlyList<MPoint> pts) {
    if (pts.Count < 2) {
      return;
    }
    var dot = new SymbolStyle {
      SymbolType = SymbolType.Ellipse,
      Fill = new Brush(_noFlyRed),
      SymbolScale = 6.0 / 30.0,
    };
    for (int i = 1; i < pts.Count; i++) {
      var a = pts[i - 1];
      var b = pts[i];
      double dx = b.X - a.X;
      double dy = b.Y - a.Y;
      double len = Math.Sqrt(dx * dx + dy * dy);
      int steps = Math.Clamp((int)(len / 3.0), 1, 600);
      for (int s = 0; s <= steps; s++) {
        double t = (double)s / steps;
        var f = new PointFeature(new MPoint(a.X + dx * t, a.Y + dy * t));
        f.Styles.Add(dot);
        layer.Add(f);
      }
    }
  }

  private static string ReadKmlText(string path) {
    if (path.EndsWith(".kmz", StringComparison.OrdinalIgnoreCase)) {
      using var zip = ZipFile.OpenRead(path);
      var entry = zip.Entries.FirstOrDefault(
                      e => e.FullName.EndsWith(".kml", StringComparison.OrdinalIgnoreCase))
                  ?? throw new InvalidDataException("No .kml entry inside the .kmz.");
      using var stream = entry.Open();
      using var ms = new MemoryStream();
      var buf = new byte[81920];
      int n;
      while ((n = stream.Read(buf, 0, buf.Length)) > 0) {
        if (ms.Length + n > _maxKmlBytes) {
          throw new InvalidDataException("KMZ entry exceeds 25 MB safety limit.");
        }
        ms.Write(buf, 0, n);
      }
      return System.Text.Encoding.UTF8.GetString(ms.ToArray());
    }
    var fi = new FileInfo(path);
    if (fi.Length > _maxKmlBytes) {
      throw new InvalidDataException("KML file exceeds 25 MB safety limit.");
    }
    return File.ReadAllText(path);
  }

  private static List<(double Lat, double Lng)> ParseCoordinates(string text) {
    var pts = new List<(double, double)>();
    foreach (var tok in text.Split(new[] { ' ', '\n', '\r', '\t' },
                 StringSplitOptions.RemoveEmptyEntries)) {
      var parts = tok.Split(',');
      if (parts.Length >= 2 &&
          double.TryParse(parts[0], NumberStyles.Any, CultureInfo.InvariantCulture, out var lng) &&
          double.TryParse(parts[1], NumberStyles.Any, CultureInfo.InvariantCulture, out var lat)) {
        pts.Add((lat, lng));
      }
    }
    return pts;
  }

  private static IEnumerable<XElement> Descendants(XElement? root, string localName) =>
      root == null
          ? Enumerable.Empty<XElement>()
          : root.Descendants().Where(e => e.Name.LocalName == localName);
}
