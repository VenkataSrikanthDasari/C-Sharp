using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace GeoJsonExport.Core
{
  public enum EsriGeometryKind { None, Point, Multipoint, Polyline, Polygon, Envelope }

  /// <summary>
  /// A geometry read from Esri JSON (what ArcGIS Pro's Geometry.ToJson() writes), with no ArcGIS types,
  /// so the conversion to GeoJSON can be tested anywhere.
  /// Every vertex is stored as [x, y, z], with z = NaN when there is none. M values are dropped.
  /// </summary>
  public sealed class EsriGeometry
  {
    public EsriGeometryKind Kind { get; set; }
    public bool HasZ { get; set; }

    /// <summary>
    /// Point: one part with one vertex. Multipoint: one part with every point.
    /// Polyline: one part per path. Polygon: one part per ring, as drawn (outer rings clockwise, holes counterclockwise).
    /// Envelope: one closed ring around the box, clockwise.
    /// </summary>
    public List<List<double[]>> Parts { get; } = new List<List<double[]>>();

    /// <summary>
    /// Curved segments (arcs, Béziers) that were still in the JSON and were replaced by a straight line
    /// to their end point. The add-in densifies curves before this point, so this should stay 0.
    /// </summary>
    public int FlattenedCurves { get; set; }

    public bool IsEmpty
    {
      get
      {
        foreach (var p in Parts) if (p.Count > 0) return false;
        return true;
      }
    }

    /// <summary>Reads one Esri JSON geometry. Returns an empty geometry (Kind None) for null, empty or unknown JSON.</summary>
    public static EsriGeometry Parse(string json)
    {
      var g = new EsriGeometry();
      if (string.IsNullOrWhiteSpace(json)) return g;
      using var doc = JsonDocument.Parse(json);
      return Parse(doc.RootElement);
    }

    public static EsriGeometry Parse(JsonElement root)
    {
      var g = new EsriGeometry();
      if (root.ValueKind != JsonValueKind.Object) return g;

      bool hasZ = ReadBool(root, "hasZ");
      bool hasM = ReadBool(root, "hasM");

      if (root.TryGetProperty("rings", out var rings) || root.TryGetProperty("curveRings", out rings))
      {
        g.Kind = EsriGeometryKind.Polygon;
        g.HasZ = hasZ;
        ReadParts(rings, hasZ, hasM, g);
      }
      else if (root.TryGetProperty("paths", out var paths) || root.TryGetProperty("curvePaths", out paths))
      {
        g.Kind = EsriGeometryKind.Polyline;
        g.HasZ = hasZ;
        ReadParts(paths, hasZ, hasM, g);
      }
      else if (root.TryGetProperty("points", out var points))
      {
        g.Kind = EsriGeometryKind.Multipoint;
        g.HasZ = hasZ;
        var part = new List<double[]>();
        if (points.ValueKind == JsonValueKind.Array)
        {
          foreach (var p in points.EnumerateArray())
          {
            var v = ReadVertex(p, hasZ, hasM);
            if (v != null) part.Add(v);
          }
        }
        g.Parts.Add(part);
      }
      else if (root.TryGetProperty("x", out var xEl) && root.TryGetProperty("y", out var yEl))
      {
        g.Kind = EsriGeometryKind.Point;
        double x = ReadNumber(xEl), y = ReadNumber(yEl);
        double z = root.TryGetProperty("z", out var zEl) ? ReadNumber(zEl) : double.NaN;
        g.HasZ = !double.IsNaN(z);
        var part = new List<double[]>();
        if (IsFinite(x) && IsFinite(y)) part.Add(new[] { x, y, IsFinite(z) ? z : double.NaN });
        g.Parts.Add(part);
      }
      else if (root.TryGetProperty("xmin", out var xminEl) && root.TryGetProperty("ymin", out var yminEl)
               && root.TryGetProperty("xmax", out var xmaxEl) && root.TryGetProperty("ymax", out var ymaxEl))
      {
        g.Kind = EsriGeometryKind.Envelope;
        double xmin = ReadNumber(xminEl), ymin = ReadNumber(yminEl), xmax = ReadNumber(xmaxEl), ymax = ReadNumber(ymaxEl);
        var part = new List<double[]>();
        if (IsFinite(xmin) && IsFinite(ymin) && IsFinite(xmax) && IsFinite(ymax) && xmin != xmax && ymin != ymax)
        {
          double nan = double.NaN;
          part.Add(new[] { xmin, ymin, nan });
          part.Add(new[] { xmin, ymax, nan });
          part.Add(new[] { xmax, ymax, nan });
          part.Add(new[] { xmax, ymin, nan });
          part.Add(new[] { xmin, ymin, nan });
        }
        g.Parts.Add(part);
      }
      return g;
    }

    private static void ReadParts(JsonElement parts, bool hasZ, bool hasM, EsriGeometry g)
    {
      if (parts.ValueKind != JsonValueKind.Array) return;
      foreach (var partEl in parts.EnumerateArray())
      {
        var part = new List<double[]>();
        if (partEl.ValueKind == JsonValueKind.Array)
        {
          foreach (var item in partEl.EnumerateArray())
          {
            if (item.ValueKind == JsonValueKind.Array)
            {
              var v = ReadVertex(item, hasZ, hasM);
              if (v != null) part.Add(v);
            }
            else if (item.ValueKind == JsonValueKind.Object)
            {
              // A curve segment in curvePaths / curveRings: {"c":[end, through]}, {"a":[end, center, ...]},
              // {"b":[end, control1, control2]}. Keep its end point.
              var end = CurveEndPoint(item, hasZ, hasM);
              if (end != null)
              {
                part.Add(end);
                g.FlattenedCurves++;
              }
            }
          }
        }
        g.Parts.Add(part);
      }
    }

    private static double[] CurveEndPoint(JsonElement curve, bool hasZ, bool hasM)
    {
      foreach (var key in new[] { "c", "a", "b" })
      {
        if (curve.TryGetProperty(key, out var arr) && arr.ValueKind == JsonValueKind.Array && arr.GetArrayLength() > 0)
        {
          return ReadVertex(arr[0], hasZ, hasM);
        }
      }
      return null;
    }

    /// <summary>
    /// [x, y], [x, y, z], [x, y, m] or [x, y, z, m]. Which third value is z depends on hasZ and hasM.
    /// Some writers leave hasZ out; a vertex with three values and no hasM is then read as [x, y, z].
    /// </summary>
    private static double[] ReadVertex(JsonElement el, bool hasZ, bool hasM)
    {
      if (el.ValueKind != JsonValueKind.Array) return null;
      int n = el.GetArrayLength();
      if (n < 2) return null;
      double x = ReadNumber(el[0]), y = ReadNumber(el[1]);
      if (!IsFinite(x) || !IsFinite(y)) return null;
      double z = double.NaN;
      bool zInThird = hasZ || (!hasM && n >= 3);
      if (zInThird && n >= 3) z = ReadNumber(el[2]);
      return new[] { x, y, IsFinite(z) ? z : double.NaN };
    }

    /// <summary>A number, or NaN for null, "NaN" and anything else that isn't a number.</summary>
    private static double ReadNumber(JsonElement el)
    {
      if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var d)) return d;
      if (el.ValueKind == JsonValueKind.String &&
          double.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var s)) return s;
      return double.NaN;
    }

    private static bool ReadBool(JsonElement root, string name) =>
      root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.True;

    internal static bool IsFinite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);
  }
}
