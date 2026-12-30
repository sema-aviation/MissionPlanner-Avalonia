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

  public override void Render(DrawingContext ctx) {
    double w = Bounds.Width, h = Bounds.Height;
    if (!double.IsFinite(w) || !double.IsFinite(h) || w <= 0 || h <= 0) {
      return;
    }

    double descSize = Math.Max(9, h * 0.16);
    var descFt = new FormattedText(Desc ?? "", CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
        Typeface.Default, descSize, Brushes.White);
    ctx.DrawText(descFt, new Point(w / 2 - descFt.Width / 2, 4));
    double y = descFt.Height + 6;

    double val = double.IsFinite(Number) ? Number : 0;
    string numb = val.ToString(string.IsNullOrEmpty(NumberFormat) ? "0.00" : NumberFormat,
        CultureInfo.InvariantCulture);
    double numSize = Math.Max(10, (h - y) * 0.9);
    var numFt = new FormattedText(numb, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
        Typeface.Default, numSize, NumberColor ?? Brushes.White);
    if (numFt.Width > w && numFt.Width > 0) {
      numSize = Math.Max(8, numSize * (w / numFt.Width));
      numFt = new FormattedText(numb, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
          Typeface.Default, numSize, NumberColor ?? Brushes.White);
    }
    ctx.DrawText(numFt,
        new Point(w / 2 - numFt.Width / 2, y + (h - y) / 2 - numFt.Height / 2));
  }

  protected override void OnPointerPressed(PointerPressedEventArgs e) {
    base.OnPointerPressed(e);
    if (e.ClickCount == 2) {
      DoubleClicked?.Invoke(this);
      e.Handled = true;
    }
  }
}
