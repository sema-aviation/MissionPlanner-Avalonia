using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace MissionPlannerAvalonia.Controls;

public class GaugeRange {
  public double Start { get; set; }
  public double End { get; set; }
  public IBrush Color { get; set; } = Brushes.LightGreen;
}

public class Gauge : Control {
  public static readonly StyledProperty<double> ValueProperty =
      AvaloniaProperty.Register<Gauge, double>(nameof(Value));
  public static readonly StyledProperty<double> Value2Property =
      AvaloniaProperty.Register<Gauge, double>(nameof(Value2), double.NaN);
  public static readonly StyledProperty<double> Value3Property =
      AvaloniaProperty.Register<Gauge, double>(nameof(Value3), double.NaN);
  public static readonly StyledProperty<double> Value4Property =
      AvaloniaProperty.Register<Gauge, double>(nameof(Value4), double.NaN);
  public static readonly StyledProperty<double> Value5Property =
      AvaloniaProperty.Register<Gauge, double>(nameof(Value5), double.NaN);
  public static readonly StyledProperty<double> MinProperty =
      AvaloniaProperty.Register<Gauge, double>(nameof(Min), 0);
  public static readonly StyledProperty<double> MaxProperty =
      AvaloniaProperty.Register<Gauge, double>(nameof(Max), 100);
  public static readonly StyledProperty<string> LabelProperty =
      AvaloniaProperty.Register<Gauge, string>(nameof(Label), "");
  public static readonly StyledProperty<string> UnitsProperty =
      AvaloniaProperty.Register<Gauge, string>(nameof(Units), "");
  public static readonly StyledProperty<IList<GaugeRange>?> RangesProperty =
      AvaloniaProperty.Register<Gauge, IList<GaugeRange>?>(nameof(Ranges));
  public static readonly StyledProperty<string> CapColorProperty =
      AvaloniaProperty.Register<Gauge, string>(nameof(CapColor), "#94C11F");

  private static readonly IBrush[] _needleBrushes = {
    new SolidColorBrush(Color.FromRgb(0x94, 0xC1, 0x1F)),
    Brushes.OrangeRed,
    Brushes.DeepSkyBlue,
    Brushes.Gold,
    Brushes.Violet,
  };

  private static readonly Pen[] _needlePens = {
    new(_needleBrushes[0], 3),
    new(_needleBrushes[1], 3),
    new(_needleBrushes[2], 3),
    new(_needleBrushes[3], 3),
    new(_needleBrushes[4], 3),
  };

  private string? _cachedCapColor;
  private IBrush _cachedCapBrush = Brushes.White;
  private Pen _cachedPrimaryNeedlePen = _needlePens[0];

  private string? _lastValText;
  private double _lastValSize;
  private FormattedText? _lastValFt;
  private string? _lastLabelText;
  private double _lastLabelSize;
  private FormattedText? _lastLabelFt;

  static Gauge() {
    AffectsRender<Gauge>(ValueProperty, Value2Property, Value3Property, Value4Property,
        Value5Property, MinProperty, MaxProperty, LabelProperty, UnitsProperty, RangesProperty,
        CapColorProperty);
  }

  public double Value { get => GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
  public double Value2 { get => GetValue(Value2Property); set => SetValue(Value2Property, value); }
  public double Value3 { get => GetValue(Value3Property); set => SetValue(Value3Property, value); }
  public double Value4 { get => GetValue(Value4Property); set => SetValue(Value4Property, value); }
  public double Value5 { get => GetValue(Value5Property); set => SetValue(Value5Property, value); }
  public double Min { get => GetValue(MinProperty); set => SetValue(MinProperty, value); }
  public double Max { get => GetValue(MaxProperty); set => SetValue(MaxProperty, value); }
  public string Label { get => GetValue(LabelProperty); set => SetValue(LabelProperty, value); }
  public string Units { get => GetValue(UnitsProperty); set => SetValue(UnitsProperty, value); }
  public IList<GaugeRange>? Ranges {
    get => GetValue(RangesProperty);
    set => SetValue(RangesProperty, value);
  }
  public string CapColor { get => GetValue(CapColorProperty); set => SetValue(CapColorProperty, value); }

  private const double _startDeg = 135;
  private const double _sweepDeg = 270;

  private static readonly IBrush _faceBrush = new SolidColorBrush(Color.FromRgb(0x14, 0x14, 0x14));
  private static readonly Pen _rimPen = new(new SolidColorBrush(Color.FromRgb(0x60, 0x60, 0x60)), 2);
  private static readonly Pen _tickPen = new(Brushes.Gray, 1);
  private static readonly Pen _majPen = new(Brushes.White, 2);

  private double Frac(double value) {
    if (!double.IsFinite(value) || !double.IsFinite(Min) || !double.IsFinite(Max)) {
      return 0;
    }
    var range = Max - Min;
    return range <= 0 ? 0 : Math.Clamp((value - Min) / range, 0, 1);
  }

  private void EnsureCapCache() {
    if (string.Equals(_cachedCapColor, CapColor, StringComparison.Ordinal)) {
      return;
    }
    _cachedCapColor = CapColor;
    if (!string.IsNullOrEmpty(CapColor) && Color.TryParse(CapColor, out var parsed)) {
      _cachedCapBrush = new SolidColorBrush(parsed);
      _cachedPrimaryNeedlePen = new Pen(_cachedCapBrush, 3);
    } else {
      _cachedCapBrush = Brushes.White;
      _cachedPrimaryNeedlePen = _needlePens[0];
    }
  }

  public override void Render(DrawingContext ctx) {
    var w = Bounds.Width;
    var h = Bounds.Height;
    var size = Math.Min(w, h);
    if (!double.IsFinite(size) || size <= 16) {
      return;
    }
    var c = new Point(w / 2, h / 2);
    var r = size / 2 - 4;

    ctx.DrawEllipse(_faceBrush, _rimPen, c, r, r);

    if (Ranges != null) {
      foreach (var band in Ranges) {
        double f0 = Frac(band.Start);
        double f1 = Frac(band.End);
        if (f1 <= f0) {
          continue;
        }
        var arcPen = new Pen(band.Color, Math.Max(1, r * 0.12));
        double rr = r * 0.86;
        var geo = new StreamGeometry();
        using (var g = geo.Open()) {
          double a0 = (_startDeg + _sweepDeg * f0) * Math.PI / 180.0;
          g.BeginFigure(new Point(c.X + Math.Cos(a0) * rr, c.Y + Math.Sin(a0) * rr), false);
          int steps = Math.Max(2, (int)((f1 - f0) * 60));
          for (int i = 1; i <= steps; i++) {
            double f = f0 + (f1 - f0) * i / steps;
            double a = (_startDeg + _sweepDeg * f) * Math.PI / 180.0;
            g.LineTo(new Point(c.X + Math.Cos(a) * rr, c.Y + Math.Sin(a) * rr));
          }
          g.EndFigure(false);
        }
        ctx.DrawGeometry(null, arcPen, geo);
      }
    }

    for (int i = 0; i <= 10; i++) {
      var a = (_startDeg + _sweepDeg * i / 10.0) * Math.PI / 180.0;
      var outer = new Point(c.X + Math.Cos(a) * r, c.Y + Math.Sin(a) * r);
      var inner = new Point(c.X + Math.Cos(a) * (r - (i % 5 == 0 ? 12 : 7)),
                            c.Y + Math.Sin(a) * (r - (i % 5 == 0 ? 12 : 7)));
      ctx.DrawLine(i % 5 == 0 ? _majPen : _tickPen, inner, outer);
    }

    EnsureCapCache();
    double needleLen = Math.Max(1, r - 14);
    DrawNeedle(ctx, c, needleLen, Value, !string.IsNullOrEmpty(CapColor) ? _cachedPrimaryNeedlePen : _needlePens[0]);
    DrawNeedle(ctx, c, needleLen, Value2, _needlePens[1]);
    DrawNeedle(ctx, c, needleLen, Value3, _needlePens[2]);
    DrawNeedle(ctx, c, needleLen, Value4, _needlePens[3]);
    DrawNeedle(ctx, c, needleLen, Value5, _needlePens[4]);
    ctx.DrawEllipse(_cachedCapBrush, null, c, 4, 4);

    double displayVal = double.IsFinite(Value) ? Value : 0;
    string valText = displayVal.ToString("0.#", CultureInfo.InvariantCulture);
    double valSize = Math.Max(1, size * 0.16);
    if (_lastValFt == null || _lastValText != valText || Math.Abs(_lastValSize - valSize) > 0.25) {
      _lastValText = valText;
      _lastValSize = valSize;
      _lastValFt = new FormattedText(valText, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
          Typeface.Default, valSize, Brushes.White);
    }
    var valCenter = new Point(c.X, c.Y + r * 0.42);
    ctx.DrawText(_lastValFt, new Point(valCenter.X - _lastValFt.Width / 2, valCenter.Y - _lastValFt.Height / 2));

    string label = Label ?? "";
    string labelText = string.IsNullOrEmpty(Units) ? label : $"{label} ({Units})";
    double labelSize = Math.Max(1, size * 0.09);
    if (_lastLabelFt == null || _lastLabelText != labelText || Math.Abs(_lastLabelSize - labelSize) > 0.25) {
      _lastLabelText = labelText;
      _lastLabelSize = labelSize;
      _lastLabelFt = new FormattedText(labelText, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
          Typeface.Default, labelSize, Brushes.LightGray);
    }
    var lblCenter = new Point(c.X, c.Y + r * 0.66);
    ctx.DrawText(_lastLabelFt, new Point(lblCenter.X - _lastLabelFt.Width / 2, lblCenter.Y - _lastLabelFt.Height / 2));
  }

  private void DrawNeedle(DrawingContext ctx, Point c, double len, double val, Pen pen) {
    if (!double.IsFinite(val)) {
      return;
    }
    var na = (_startDeg + _sweepDeg * Frac(val)) * Math.PI / 180.0;
    ctx.DrawLine(pen, c, new Point(c.X + Math.Cos(na) * len, c.Y + Math.Sin(na) * len));
  }
}
