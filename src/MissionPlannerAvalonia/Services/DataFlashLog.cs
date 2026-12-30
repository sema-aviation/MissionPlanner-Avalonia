using System;
using System.Collections.Generic;
using System.Globalization;
using System.Xml;
using Core.Geometry;
using KMLib;
using KMLib.Feature;
using MissionPlanner.Log;
using MissionPlanner.Utilities;

namespace MissionPlannerAvalonia.Services;

public class DataFlashLog {
  public static IReadOnlyList<(double lat, double lng, double alt, DateTime time)> ReadTrack(
      DFLogBuffer log) {
    var track = new List<(double lat, double lng, double alt, DateTime time)>();
    foreach (var item in log.GetEnumeratorType(new[] { "GPS" })) {
      if (!int.TryParse(item["Status"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var status)
          || status < 3) {
        continue;
      }

      if (!double.TryParse(item["Lat"], NumberStyles.Any, CultureInfo.InvariantCulture, out var lat) ||
          !double.TryParse(item["Lng"], NumberStyles.Any, CultureInfo.InvariantCulture, out var lng) ||
          !double.TryParse(item["Alt"], NumberStyles.Any, CultureInfo.InvariantCulture, out var alt)) {
        continue;
      }

      if (!double.IsFinite(lat) || !double.IsFinite(lng) || !double.IsFinite(alt)
          || lat is < -90 or > 90 || lng is < -180 or > 180 || (lat == 0 && lng == 0)) {
        continue;
      }

      track.Add((lat, lng, alt, item.time));
    }
    return track;
  }

  public static IReadOnlyList<(double lat, double lng, double alt, DateTime time)> ReadTrack(string binPath) {
    using var log = new DFLogBuffer(binPath);
    return ReadTrack(log);
  }

  public static IReadOnlyList<(double time, double value)> ReadField(
      DFLogBuffer log, string msgType, string field) {
    var data = new List<(double time, double value)>();
    foreach (var item in log.GetEnumeratorType(new[] { msgType })) {
      var raw = item[field];
      if (raw == null) {
        continue;
      }

      if (!double.TryParse(raw, NumberStyles.Any, CultureInfo.InvariantCulture, out var value)
          || !double.IsFinite(value)) {
        continue;
      }

      data.Add((item.timems / 1000.0, value));
    }
    return data;
  }

  public static IReadOnlyList<(double time, double value)> ReadField(string binPath, string msgType, string field) {
    using var log = new DFLogBuffer(binPath);
    return ReadField(log, msgType, field);
  }

  public static IReadOnlyList<(double time, string label)> ReadOverlay(
      DFLogBuffer log, string msgType, string field) {
    var data = new List<(double time, string label)>();
    foreach (var item in log.GetEnumeratorType(new[] { msgType })) {
      var raw = item[field]?.Trim();
      if (string.IsNullOrEmpty(raw)) {
        continue;
      }
      data.Add((item.timems / 1000.0, $"{msgType} {raw}"));
    }
    return data;
  }

  public static Dictionary<string, List<(double time, double value)>> ReadFields(
      DFLogBuffer log, string msgType, IReadOnlyList<string> fields) {
    var map = new Dictionary<string, List<(double time, double value)>>(fields.Count, StringComparer.OrdinalIgnoreCase);
    foreach (var f in fields) {
      map[f] = new List<(double time, double value)>();
    }
    foreach (var item in log.GetEnumeratorType(new[] { msgType })) {
      double t = item.timems / 1000.0;
      foreach (var f in fields) {
        var raw = item[f];
        if (raw != null
            && double.TryParse(raw, NumberStyles.Any, CultureInfo.InvariantCulture, out var v)
            && double.IsFinite(v)) {
          map[f].Add((t, v));
        }
      }
    }
    return map;
  }

  public static (IReadOnlyList<string> columns, IReadOnlyList<IReadOnlyList<string>> rows) ReadRows(
      DFLogBuffer log, string msgType, IReadOnlyList<string> fields, int maxRows = 5000) {
    var columns = new List<string>(fields.Count + 1) { "time" };
    columns.AddRange(fields);
    var rows = new List<IReadOnlyList<string>>();
    foreach (var item in log.GetEnumeratorType(new[] { msgType })) {
      if (rows.Count >= maxRows) {
        break;
      }
      var row = new List<string>(fields.Count + 1) {
        (item.timems / 1000.0).ToString("0.000", CultureInfo.InvariantCulture),
      };
      foreach (var f in fields) {
        row.Add(item[f] ?? "");
      }
      rows.Add(row);
    }
    return (columns, rows);
  }

  public static void ExportKml(string binPath, string outKmlPath) {
    WriteKmlTrack(ReadTrack(binPath), outKmlPath);
  }

  public static void ExportGpx(string binPath, string outGpxPath) {
    WriteGpxTrack(ReadTrack(binPath), outGpxPath);
  }

  public static void ExportMatlab(string binPath, Action<string>? progress = null) {

    if (binPath.EndsWith(".tlog", StringComparison.OrdinalIgnoreCase)) {
      MatLab.tlog(binPath);
    } else {
      MatLab.ProcessLog(binPath, progress);
    }
  }

  public static void ConvertBinToLog(string binPath, string outTextLogPath) {
    BinaryLog.ConvertBin(binPath, outTextLogPath);
  }

  internal static void WriteKmlTrack(IReadOnlyList<(double lat, double lng, double alt, DateTime time)> track,
    string outKmlPath) {
    var kml = new KMLRoot();
    var folder = new Folder("Track");

    var line = new LineString { AltitudeMode = AltitudeMode.absolute, Extrude = true };
    var coords = new Coordinates();
    foreach (var (lat, lng, alt, _) in track) {
      coords.Add(new Point3D(lng, lat, alt));
    }

    line.coordinates = coords;

    var placemark = new Placemark { name = "Flight Path", LineString = line };
    folder.Add(placemark);

    kml.Document.Add(folder);
    kml.Save(outKmlPath);
  }

  internal static void WriteGpxTrack(IReadOnlyList<(double lat, double lng, double alt, DateTime time)> track,
    string outGpxPath) {
    var settings = new XmlWriterSettings { Indent = true };
    using var writer = XmlWriter.Create(outGpxPath, settings);

    writer.WriteStartDocument();
    writer.WriteStartElement("gpx");
    writer.WriteAttributeString("version", "1.1");
    writer.WriteAttributeString("creator", "Mission Planner");
    writer.WriteAttributeString("xmlns", "http://www.topografix.com/GPX/1/1");

    writer.WriteStartElement("trk");
    writer.WriteStartElement("trkseg");

    foreach (var (lat, lng, alt, time) in track) {
      writer.WriteStartElement("trkpt");
      writer.WriteAttributeString("lat", lat.ToString(CultureInfo.InvariantCulture));
      writer.WriteAttributeString("lon", lng.ToString(CultureInfo.InvariantCulture));
      writer.WriteElementString("ele", alt.ToString(CultureInfo.InvariantCulture));
      writer.WriteElementString("time",
        time.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
      writer.WriteEndElement();
    }

    writer.WriteEndElement();
    writer.WriteEndElement();
    writer.WriteEndElement();
    writer.WriteEndDocument();
  }
}
