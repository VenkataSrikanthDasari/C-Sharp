using System.Globalization;

namespace ZoomToFeature.Core
{
  /// <summary>Reads a map scale typed as "1:1,200", "1:1200" or "1200".</summary>
  public static class ScaleText
  {
    public const double Minimum = 1;
    public const double Maximum = 1_000_000_000;

    public static bool TryParse(string text, out double scale)
    {
      scale = 0;
      if (string.IsNullOrWhiteSpace(text)) return false;
      var t = text.Trim().Replace(" ", "");
      if (t.StartsWith("1:")) t = t.Substring(2);
      t = t.Replace(",", "");
      if (!double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out scale)) return false;
      return scale >= Minimum && scale <= Maximum;
    }

    public static string Format(double scale) => scale.ToString("#,0", CultureInfo.InvariantCulture);
  }
}
