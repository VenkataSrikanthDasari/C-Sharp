using System;
using System.Collections.Generic;
using System.Linq;

namespace GeoJsonExport.Core
{
  /// <summary>
  /// A GeoJSON geometry ready to write. Coordinates are nested lists of positions (double[] of 2 or 3 values):
  /// Point: double[]; MultiPoint, LineString: List&lt;double[]&gt;; MultiLineString, Polygon: List&lt;List&lt;double[]&gt;&gt;;
  /// MultiPolygon: List&lt;List&lt;List&lt;double[]&gt;&gt;&gt;.
  /// </summary>
  public sealed class GeoJsonGeometry
  {
    public GeoJsonGeometry(string type, object coordinates)
    {
      Type = type;
      Coordinates = coordinates;
    }

    public string Type { get; }
    public object Coordinates { get; }
  }

  public sealed class GeometryOptions
  {
    /// <summary>Decimal places kept (0 to 15). 6 is about 10 cm in degrees. A negative value keeps every digit.</summary>
    public int Precision { get; set; } = 6;

    /// <summary>Write a third coordinate (elevation) when the geometry has one.</summary>
    public bool KeepZ { get; set; } = true;
  }

  /// <summary>
  /// Esri geometry to GeoJSON geometry (RFC 7946).
  /// - Point, Multipoint, Polyline, Polygon and Envelope are converted. A multipoint with one point becomes a Point,
  ///   a polyline with one path a LineString, a polygon with one outer ring a Polygon.
  /// - ArcGIS draws outer rings clockwise and holes counterclockwise. GeoJSON wants the opposite (RFC 7946 section 3.1.6),
  ///   so rings are reversed, each hole is put under the smallest outer ring that holds it, and a polygon with several
  ///   outer rings becomes a MultiPolygon.
  /// - Coordinates are rounded. Repeated neighbor points that rounding creates are dropped, rings are closed,
  ///   and paths with fewer than 2 points or rings with fewer than 3 distinct points are skipped.
  /// - Z is kept when asked for (rounded to at least 3 decimals). M is never written.
  /// </summary>
  public static class GeoJsonConverter
  {
    public static GeoJsonGeometry Convert(EsriGeometry g, GeometryOptions opts)
    {
      if (g == null || g.IsEmpty) return null;
      opts ??= new GeometryOptions();
      switch (g.Kind)
      {
        case EsriGeometryKind.Point:
        {
          var p = Position(g.Parts[0][0], g.HasZ, opts);
          return new GeoJsonGeometry("Point", p);
        }
        case EsriGeometryKind.Multipoint:
        {
          var pts = g.Parts.SelectMany(part => part).Select(v => Position(v, g.HasZ, opts)).ToList();
          if (pts.Count == 0) return null;
          return pts.Count == 1 ? new GeoJsonGeometry("Point", pts[0]) : new GeoJsonGeometry("MultiPoint", pts);
        }
        case EsriGeometryKind.Polyline:
        {
          var lines = g.Parts.Select(part => Line(part, g.HasZ, opts)).Where(l => l.Count >= 2).ToList();
          if (lines.Count == 0) return null;
          return lines.Count == 1 ? new GeoJsonGeometry("LineString", lines[0]) : new GeoJsonGeometry("MultiLineString", lines);
        }
        case EsriGeometryKind.Polygon:
        case EsriGeometryKind.Envelope:
        {
          bool hasZ = g.Kind == EsriGeometryKind.Polygon && g.HasZ;
          var polys = RingsToPolygons(g.Parts, hasZ, opts);
          if (polys.Count == 0) return null;
          return polys.Count == 1 ? new GeoJsonGeometry("Polygon", polys[0]) : new GeoJsonGeometry("MultiPolygon", polys);
        }
        default:
          return null;
      }
    }

    public static double RoundTo(double value, int precision)
    {
      if (precision < 0) return value;
      double r = Math.Round(value, Math.Min(precision, 15), MidpointRounding.AwayFromZero);
      return r == 0 ? 0 : r; // no -0 in the output
    }

    private static double[] Position(double[] v, bool hasZ, GeometryOptions opts)
    {
      double x = RoundTo(v[0], opts.Precision), y = RoundTo(v[1], opts.Precision);
      if (opts.KeepZ && hasZ && v.Length > 2 && EsriGeometry.IsFinite(v[2]))
      {
        int zPrecision = opts.Precision < 0 ? -1 : Math.Max(opts.Precision, 3);
        return new[] { x, y, RoundTo(v[2], zPrecision) };
      }
      return new[] { x, y };
    }

    private static bool SamePosition(double[] a, double[] b)
    {
      if (a.Length != b.Length) return false;
      for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
      return true;
    }

    private static bool SameXY(double[] a, double[] b) => a[0] == b[0] && a[1] == b[1];

    private static List<double[]> Line(List<double[]> part, bool hasZ, GeometryOptions opts)
    {
      var pts = new List<double[]>(part.Count);
      foreach (var v in part)
      {
        var p = Position(v, hasZ, opts);
        if (pts.Count > 0 && SamePosition(pts[pts.Count - 1], p)) continue;
        pts.Add(p);
      }
      return pts;
    }

    /// <summary>Closed ring, or null when it has fewer than 3 distinct points.</summary>
    private static List<double[]> ClosedRing(List<double[]> part, bool hasZ, GeometryOptions opts)
    {
      var pts = Line(part, hasZ, opts);
      if (pts.Count > 0 && !SameXY(pts[0], pts[pts.Count - 1])) pts.Add((double[])pts[0].Clone());
      else if (pts.Count > 1) pts[pts.Count - 1] = (double[])pts[0].Clone(); // closing point equal to the first, z included
      return pts.Count >= 4 ? pts : null;
    }

    /// <summary>Twice the signed area (shoelace). Positive = counterclockwise with y pointing up.</summary>
    public static double SignedArea(IReadOnlyList<double[]> ring)
    {
      double sum = 0;
      for (int i = 0, n = ring.Count - 1; i < n; i++)
      {
        sum += ring[i][0] * ring[i + 1][1] - ring[i + 1][0] * ring[i][1];
      }
      return sum;
    }

    public static bool IsCounterClockwise(IReadOnlyList<double[]> ring) => SignedArea(ring) > 0;

    /// <summary>Ray casting. Points on an edge may fall either way, which doesn't matter for hole assignment.</summary>
    public static bool PointInRing(double[] pt, IReadOnlyList<double[]> ring)
    {
      bool inside = false;
      for (int i = 0, j = ring.Count - 1; i < ring.Count; j = i++)
      {
        double xi = ring[i][0], yi = ring[i][1], xj = ring[j][0], yj = ring[j][1];
        if ((yi > pt[1]) != (yj > pt[1]) && pt[0] < (xj - xi) * (pt[1] - yi) / (yj - yi) + xi) inside = !inside;
      }
      return inside;
    }

    private static bool RingInRing(List<double[]> inner, List<double[]> outer)
    {
      // A hole can touch its outer ring at a vertex, and a vertex on the edge may test either way,
      // so up to four vertices vote; half or more inside counts as inside.
      int n = Math.Min(inner.Count - 1, 4);
      int votes = 0;
      for (int i = 0; i < n; i++) if (PointInRing(inner[i], outer)) votes++;
      return n > 0 && votes * 2 >= n;
    }

    private static List<double[]> Reversed(List<double[]> ring)
    {
      var r = new List<double[]>(ring);
      r.Reverse();
      return r;
    }

    private sealed class OuterRing
    {
      public List<double[]> Ring;
      public double Area;
      public List<List<double[]>> Holes = new List<List<double[]>>();
    }

    /// <summary>
    /// Esri rings to GeoJSON polygons, each [outer, hole, hole, ...], outer counterclockwise and holes clockwise.
    /// </summary>
    public static List<List<List<double[]>>> RingsToPolygons(List<List<double[]>> rings, bool hasZ, GeometryOptions opts)
    {
      var outers = new List<OuterRing>();
      var holes = new List<List<double[]>>();
      foreach (var raw in rings)
      {
        var ring = ClosedRing(raw, hasZ, opts);
        if (ring == null) continue;
        double area = SignedArea(ring);
        if (area == 0) continue;
        if (area < 0) outers.Add(new OuterRing { Ring = Reversed(ring), Area = -area }); // clockwise = outer in ArcGIS
        else holes.Add(Reversed(ring)); // counterclockwise = hole in ArcGIS; now clockwise
      }

      foreach (var hole in holes)
      {
        // The smallest outer ring that holds the hole, so a hole in an island inside a hole lands in the island.
        OuterRing best = null;
        foreach (var o in outers)
        {
          if (RingInRing(hole, o.Ring) && (best == null || o.Area < best.Area)) best = o;
        }
        if (best != null) best.Holes.Add(hole);
        else outers.Add(new OuterRing { Ring = Reversed(hole), Area = Math.Abs(SignedArea(hole)) }); // a lone counterclockwise ring is an outer ring drawn the other way
      }

      return outers.Select(o =>
      {
        var poly = new List<List<double[]>> { o.Ring };
        poly.AddRange(o.Holes);
        return poly;
      }).ToList();
    }
  }
}
