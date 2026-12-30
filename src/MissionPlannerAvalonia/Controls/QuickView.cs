using System;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace MissionPlannerAvalonia.Controls;

public class QuickView : Control {
  public static readonly StyledProperty<double> NumberProperty =
      AvaloniaProperty.Register<QuickView, double>(nameof(Number));
  public static readonly StyledProperty<string> DescProperty =
      AvaloniaProperty.Register<QuickView, string>(nameof(Desc), "");
  public static readonly StyledProperty<string> NumberFormatProperty =
      AvaloniaProperty.Register<QuickView, string>(nameof(NumberFormat), "0.00");
  public static readonly StyledProperty<IBrush> NumberColorProperty =
      AvaloniaProperty.Register<QuickView, IBrush>(nameof(NumberColor), Brushes.White);

  public event Action<QuickView>? DoubleClicked;

  static QuickView() {
    AffectsRender<QuickView>(NumberProperty, DescProperty, NumberFormatProperty, NumberColorProperty);
  }

  public double Number { get => GetValue(NumberProperty); set => SetValue(NumberProperty, value); }
  public string Desc { get => GetValue(DescProperty); set => SetValue(DescProperty, value); }
  public string NumberFormat {
    get => GetValue(NumberFormatProperty);
    set => SetValue(NumberFormatProperty, value);
  }
  public IBrush NumberColor {
    get => GetValue(NumberColorProperty);
    set => SetValue(NumberColorProperty, value);
  }

  private string? _cachedDesc;
  private double _cachedDescSize;
  private FormattedText? _cachedDescFt;
  private string? _cachedNum;
  private double _cachedNumW;
  private double _cachedNumH;
  private IBrush? _cachedNumBrush;
  private FormattedText? _cachedNumFt;

  public override void Render(DrawingContext ctx) {
    double w = Bounds.Width, h = Bounds.Height;
    if (!double.IsFinite(w) || !double.IsFinite(h) || w <= 0 || h <= 0) {
      return;
    }

    string desc = Desc ?? "";
    double descSize = Math.Max(9, h * 0.16);
    if (_cachedDescFt == null || _cachedDesc != desc || Math.Abs(_cachedDescSize - descSize) > 0.25) {
      _cachedDesc = desc;
      _cachedDescSize = descSize;
      _cachedDescFt = new FormattedText(desc, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
          Typeface.Default, descSize, Brushes.White);
    }
    ctx.DrawText(_cachedDescFt, new Point(w / 2 - _cachedDescFt.Width / 2, 4));
    double y = _cachedDescFt.Height + 6;

    double val = double.IsFinite(Number) ? Number : 0;
    string numb = val.ToString(string.IsNullOrEmpty(NumberFormat) ? "0.00" : NumberFormat,
        CultureInfo.InvariantCulture);
    var brush = NumberColor ?? Brushes.White;
    double availH = Math.Max(1, h - y);
    if (_cachedNumFt == null || _cachedNum != numb || !ReferenceEquals(_cachedNumBrush, brush)
        || Math.Abs(_cachedNumW - w) > 0.5 || Math.Abs(_cachedNumH - availH) > 0.5) {
      _cachedNum = numb;
      _cachedNumBrush = brush;
      _cachedNumW = w;
      _cachedNumH = availH;
      double numSize = Math.Max(10, availH * 0.9);
      var ft = new FormattedText(numb, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
          Typeface.Default, numSize, brush);
      if (ft.Width > w && ft.Width > 0) {
        numSize = Math.Max(8, numSize * (w / ft.Width));
        ft = new FormattedText(numb, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            Typeface.Default, numSize, brush);
      }
      _cachedNumFt = ft;
    }
    ctx.DrawText(_cachedNumFt,
        new Point(w / 2 - _cachedNumFt.Width / 2, y + (h - y) / 2 - _cachedNumFt.Height / 2));
  }

  protected override void OnPointerPressed(PointerPressedEventArgs e) {
    base.OnPointerPressed(e);
    if (e.ClickCount == 2) {
      DoubleClicked?.Invoke(this);
      e.Handled = true;
    }
  }
}
