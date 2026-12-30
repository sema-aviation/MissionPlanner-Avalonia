using Mapsui.Styles;

namespace MissionPlannerAvalonia.Controls;

public static class MavMarker {
  private static readonly Brush _activeFill = new(Color.Red);
  private static readonly Brush _inactiveFill = new(Color.Gray);
  private static readonly Pen _outline = new(Color.White, 2);

  public static SymbolStyle Vehicle(double headingDeg, bool active = true) => new() {
    SymbolType = SymbolType.Triangle,
    Fill = active ? _activeFill : _inactiveFill,
    Outline = _outline,
    SymbolScale = 0.9,
    SymbolRotation = headingDeg,
    RotateWithMap = true,
  };
}
