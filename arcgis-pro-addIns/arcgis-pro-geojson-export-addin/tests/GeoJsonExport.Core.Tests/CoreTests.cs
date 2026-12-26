using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using GeoJsonExport.Core;
using Xunit;

namespace GeoJsonExport.Core.Tests
{
  internal static class Json
  {
    /// <summary>Writes one collection and parses it back.</summary>
    public static JsonElement Collection(Action<GeoJsonFeatureWriter> write, GeoJsonWriterOptions opts = null)
    {
      using var ms = new MemoryStream();
      using (var w = new GeoJsonFeatureWriter(ms, opts))
      {
        write(w);
        w.Finish();
      }
      var text = Encoding.UTF8.GetString(ms.ToArray());
      return JsonDocument.Parse(text).RootElement.Clone();
    }

    public static string Text(Action<GeoJsonFeatureWriter> write, GeoJsonWriterOptions opts = null)
    {
      using var ms = new MemoryStream();
      using (var w = new GeoJsonFeatureWriter(ms, opts))
      {
        write(w);
        w.Finish();
      }
      return Encoding.UTF8.GetString(ms.ToArray());
    }

    public static GeoJsonGeometry Convert(string esriJson, GeometryOptions opts = null) =>
      GeoJsonConverter.Convert(EsriGeometry.Parse(esriJson), opts ?? new GeometryOptions());

    public static JsonElement Geometry(GeoJsonGeometry g)
    {
      var fc = Collection(w => w.WriteFeature(null, g, null));
      return fc.GetProperty("features")[0].GetProperty("geometry");
    }

    public static double[][] Ring(JsonElement ring) =>
      ring.EnumerateArray().Select(p => p.EnumerateArray().Select(c => c.GetDouble()).ToArray()).ToArray();
  }

  public class EsriGeometryTests
  {
    [Fact]
    public void ReadsPointWithZ()
    {
      var g = EsriGeometry.Parse("{\"x\":-95.8,\"y\":29.78,\"z\":42.5,\"spatialReference\":{\"wkid\":4326}}");
      Assert.Equal(EsriGeometryKind.Point, g.Kind);
      Assert.True(g.HasZ);
      Assert.Equal(new[] { -95.8, 29.78, 42.5 }, g.Parts[0][0]);
    }

    [Fact]
    public void EmptyPointIsEmpty()
    {
      Assert.True(EsriGeometry.Parse("{\"x\":\"NaN\",\"y\":\"NaN\"}").IsEmpty);
      Assert.True(EsriGeometry.Parse("{\"x\":null,\"y\":null}").IsEmpty);
      Assert.True(EsriGeometry.Parse("").IsEmpty);
      Assert.Equal(EsriGeometryKind.None, EsriGeometry.Parse("{\"foo\":1}").Kind);
    }

    [Fact]
    public void ThirdValueIsMWhenOnlyHasM()
    {
      var g = EsriGeometry.Parse("{\"hasM\":true,\"paths\":[[[1,2,100],[3,4,200]]]}");
      Assert.False(g.HasZ);
      Assert.True(double.IsNaN(g.Parts[0][0][2]));
    }

    [Fact]
    public void ReadsZAndMTogether()
    {
      var g = EsriGeometry.Parse("{\"hasZ\":true,\"hasM\":true,\"paths\":[[[1,2,10,100],[3,4,20,200]]]}");
      Assert.Equal(10, g.Parts[0][0][2]);
      Assert.Equal(20, g.Parts[0][1][2]);
    }

    [Fact]
    public void NaNZIsDropped()
    {
      var g = EsriGeometry.Parse("{\"hasZ\":true,\"paths\":[[[1,2,\"NaN\"],[3,4,null]]]}");
      var geo = GeoJsonConverter.Convert(g, new GeometryOptions());
      var coords = (List<double[]>)geo.Coordinates;
      Assert.All(coords, p => Assert.Equal(2, p.Length));
    }

    [Fact]
    public void CurveSegmentsKeepTheirEndPoint()
    {
      var g = EsriGeometry.Parse("{\"curvePaths\":[[[0,0],{\"c\":[[10,0],[5,5]]},{\"b\":[[20,0],[12,3],[18,3]]},{\"a\":[[30,0],[25,0],0,1]}]]}");
      Assert.Equal(EsriGeometryKind.Polyline, g.Kind);
      Assert.Equal(3, g.FlattenedCurves);
      Assert.Equal(4, g.Parts[0].Count);
      Assert.Equal(30, g.Parts[0][3][0]);
    }

    [Fact]
    public void EnvelopeBecomesClockwiseRing()
    {
      var g = EsriGeometry.Parse("{\"xmin\":0,\"ymin\":0,\"xmax\":2,\"ymax\":1}");
      Assert.Equal(EsriGeometryKind.Envelope, g.Kind);
      Assert.True(GeoJsonConverter.SignedArea(g.Parts[0]) < 0);
    }
  }

  public class ConverterTests
  {
    [Fact]
    public void PointIsRoundedAndKeepsZ()
    {
      var g = Json.Convert("{\"x\":-95.123456789,\"y\":29.987654321,\"z\":12.34567}");
      Assert.Equal("Point", g.Type);
      Assert.Equal(new[] { -95.123457, 29.987654, 12.345670 }, (double[])g.Coordinates);
    }

    [Fact]
    public void ZDroppedWhenNotWanted()
    {
      var g = Json.Convert("{\"x\":1,\"y\":2,\"z\":3}", new GeometryOptions { KeepZ = false });
      Assert.Equal(new double[] { 1, 2 }, (double[])g.Coordinates);
    }

    [Fact]
    public void ZKeepsAtLeastThreeDecimals()
    {
      var g = Json.Convert("{\"x\":1.26,\"y\":2,\"z\":3.14159}", new GeometryOptions { Precision = 1 });
      Assert.Equal(new[] { 1.3, 2, 3.142 }, (double[])g.Coordinates);
    }

    [Fact]
    public void NegativePrecisionKeepsEveryDigit()
    {
      var g = Json.Convert("{\"x\":1.123456789012,\"y\":2}", new GeometryOptions { Precision = -1 });
      Assert.Equal(1.123456789012, ((double[])g.Coordinates)[0]);
    }

    [Fact]
    public void NoNegativeZero()
    {
      var g = Json.Convert("{\"x\":-0.0000001,\"y\":0}");
      var text = Json.Text(w => w.WriteFeature(null, g, null));
      Assert.DoesNotContain("-0", text);
    }

    [Fact]
    public void MultipointWithOnePointIsPoint()
    {
      Assert.Equal("Point", Json.Convert("{\"points\":[[1,2]]}").Type);
      Assert.Equal("MultiPoint", Json.Convert("{\"points\":[[1,2],[3,4]]}").Type);
      Assert.Null(Json.Convert("{\"points\":[]}"));
    }

    [Fact]
    public void PolylineSinglePartAndMultipart()
    {
      Assert.Equal("LineString", Json.Convert("{\"paths\":[[[0,0],[1,1]]]}").Type);
      var multi = Json.Convert("{\"paths\":[[[0,0],[1,1]],[[2,2],[3,3]]]}");
      Assert.Equal("MultiLineString", multi.Type);
      Assert.Equal(2, ((List<List<double[]>>)multi.Coordinates).Count);
    }

    [Fact]
    public void PathThatCollapsesWhenRoundedIsSkipped()
    {
      var g = Json.Convert("{\"paths\":[[[0,0],[0.0000001,0.0000001]],[[1,1],[2,2]]]}");
      Assert.Equal("LineString", g.Type);
    }

    [Fact]
    public void RepeatedPointsAreDropped()
    {
      var g = Json.Convert("{\"paths\":[[[0,0],[0,0],[1,1],[1.0000001,1],[2,2]]]}");
      Assert.Equal(3, ((List<double[]>)g.Coordinates).Count);
    }

    [Fact]
    public void ClockwisePolygonBecomesCounterclockwise()
    {
      // ArcGIS outer ring: clockwise.
      var g = Json.Convert("{\"rings\":[[[0,0],[0,10],[10,10],[10,0],[0,0]]]}");
      Assert.Equal("Polygon", g.Type);
      var rings = (List<List<double[]>>)g.Coordinates;
      Assert.Single(rings);
      Assert.True(GeoJsonConverter.IsCounterClockwise(rings[0]));
    }

    [Fact]
    public void HoleGoesUnderItsOuterRingClockwise()
    {
      var g = Json.Convert("{\"rings\":[[[0,0],[0,10],[10,10],[10,0],[0,0]],[[2,2],[8,2],[8,8],[2,8],[2,2]]]}");
      Assert.Equal("Polygon", g.Type);
      var rings = (List<List<double[]>>)g.Coordinates;
      Assert.Equal(2, rings.Count);
      Assert.True(GeoJsonConverter.IsCounterClockwise(rings[0]));
      Assert.False(GeoJsonConverter.IsCounterClockwise(rings[1]));
    }

    [Fact]
    public void TwoOuterRingsMakeMultiPolygonWithHoleInTheRightOne()
    {
      var json = "{\"rings\":[" +
        "[[0,0],[0,10],[10,10],[10,0],[0,0]]," +
        "[[20,0],[20,10],[30,10],[30,0],[20,0]]," +
        "[[22,2],[28,2],[28,8],[22,8],[22,2]]]}";
      var g = Json.Convert(json);
      Assert.Equal("MultiPolygon", g.Type);
      var polys = (List<List<List<double[]>>>)g.Coordinates;
      Assert.Equal(2, polys.Count);
      Assert.Single(polys[0]);
      Assert.Equal(2, polys[1].Count);
      Assert.Equal(22, polys[1][1].Min(p => p[0]));
    }

    [Fact]
    public void IslandInsideAHoleIsItsOwnPolygon()
    {
      var json = "{\"rings\":[" +
        "[[0,0],[0,10],[10,10],[10,0],[0,0]]," +        // outer, clockwise
        "[[2,2],[8,2],[8,8],[2,8],[2,2]]," +            // hole, counterclockwise
        "[[4,4],[4,6],[6,6],[6,4],[4,4]]," +            // island, clockwise
        "[[4.5,4.5],[5.5,4.5],[5.5,5.5],[4.5,5.5],[4.5,4.5]]]}"; // hole in the island
      var g = Json.Convert(json);
      Assert.Equal("MultiPolygon", g.Type);
      var polys = (List<List<List<double[]>>>)g.Coordinates;
      Assert.Equal(2, polys.Count);
      Assert.Equal(2, polys[0].Count); // big square + its hole
      Assert.Equal(2, polys[1].Count); // island + its hole
      Assert.Equal(4.5, polys[1][1].Min(p => p[0]));
    }

    [Fact]
    public void LoneCounterclockwiseRingIsAnOuterRing()
    {
      var g = Json.Convert("{\"rings\":[[[0,0],[10,0],[10,10],[0,10],[0,0]]]}");
      Assert.Equal("Polygon", g.Type);
      Assert.True(GeoJsonConverter.IsCounterClockwise(((List<List<double[]>>)g.Coordinates)[0]));
    }

    [Fact]
    public void UnclosedRingIsClosedAndTinyRingsSkipped()
    {
      var g = Json.Convert("{\"rings\":[[[0,0],[0,10],[10,10],[10,0]],[[50,50],[50,50.0000001],[50.0000001,50]]]}");
      Assert.Equal("Polygon", g.Type);
      var ring = ((List<List<double[]>>)g.Coordinates)[0];
      Assert.Equal(5, ring.Count);
      Assert.Equal(ring[0], ring[4]);
    }

    [Fact]
    public void PolygonZIsKept()
    {
      var g = Json.Convert("{\"hasZ\":true,\"rings\":[[[0,0,5],[0,10,6],[10,10,7],[10,0,8],[0,0,5]]]}");
      var ring = ((List<List<double[]>>)g.Coordinates)[0];
      Assert.All(ring, p => Assert.Equal(3, p.Length));
    }

    [Fact]
    public void EmptyPolygonIsNull()
    {
      Assert.Null(Json.Convert("{\"rings\":[]}"));
      Assert.Null(Json.Convert("{\"rings\":[[[0,0],[1,1],[0,0]]]}"));
    }

    [Fact]
    public void RoundToUsesAwayFromZero()
    {
      Assert.Equal(0.000003, GeoJsonConverter.RoundTo(0.0000025, 6));
      Assert.Equal(-1.5, GeoJsonConverter.RoundTo(-1.45, 1));
    }
  }

  public class PropertyTests
  {
    private static readonly FieldInfo[] Fields =
    {
      new FieldInfo("OBJECTID", "OBJECTID", FieldKind.ObjectId),
      new FieldInfo("Shape", "Shape", FieldKind.Geometry),
      new FieldInfo("FACILITYID", "Facility ID", FieldKind.Text),
      new FieldInfo("STATUS", "Status", FieldKind.SmallInteger, new Dictionary<string, string> { ["1"] = "In service", ["2"] = "Abandoned" }),
      new FieldInfo("INSTALLDATE", "Install Date", FieldKind.Date),
      new FieldInfo("DOC", "Document", FieldKind.Blob),
      new FieldInfo("NOTES", "Status", FieldKind.Text),
    };

    [Fact]
    public void SkipsShapeAndBlob()
    {
      var cols = PropertyPlanner.Plan(Fields, null, new PropertyOptions());
      Assert.Equal(new[] { "OBJECTID", "FACILITYID", "STATUS", "INSTALLDATE", "NOTES" }, cols.Select(c => c.Key));
    }

    [Fact]
    public void ChosenFieldsMatchCaseInsensitively()
    {
      var cols = PropertyPlanner.Plan(Fields, new[] { "facilityid", "status" }, new PropertyOptions());
      Assert.Equal(new[] { "FACILITYID", "STATUS" }, cols.Select(c => c.Key));
    }

    [Fact]
    public void RepeatedAliasFallsBackToFieldName()
    {
      var cols = PropertyPlanner.Plan(Fields, null, new PropertyOptions { UseAliases = true });
      Assert.Equal(new[] { "OBJECTID", "Facility ID", "Status", "Install Date", "NOTES" }, cols.Select(c => c.Key));
    }

    [Fact]
    public void SameNameTwiceGetsSuffix()
    {
      var fields = new[] { new FieldInfo("ID", null, FieldKind.Integer), new FieldInfo("ID", null, FieldKind.Integer) };
      var cols = PropertyPlanner.Plan(fields, null, new PropertyOptions());
      Assert.Equal(new[] { "ID", "ID_2" }, cols.Select(c => c.Key));
    }

    [Fact]
    public void DomainDescriptionsOnlyWhenAsked()
    {
      var plain = PropertyPlanner.Plan(Fields, new[] { "STATUS" }, new PropertyOptions()).Single();
      Assert.Equal(2L, PropertyValues.ToJsonValue((short)2, plain, new PropertyOptions()));

      var opts = new PropertyOptions { DecodeDomains = true };
      var decoded = PropertyPlanner.Plan(Fields, new[] { "STATUS" }, opts).Single();
      Assert.Equal("Abandoned", PropertyValues.ToJsonValue((short)2, decoded, opts));
      Assert.Equal(9L, PropertyValues.ToJsonValue(9, decoded, opts)); // not in the domain: the code stays
    }

    [Fact]
    public void CodeKeysMatchAcrossNumberTypes()
    {
      Assert.Equal("1", PropertyValues.CodeKey((short)1));
      Assert.Equal("1", PropertyValues.CodeKey(1.0));
      Assert.Equal("1", PropertyValues.CodeKey(1.0f));
      Assert.Equal("1", PropertyValues.CodeKey(1.00m));
      Assert.Equal("2.5", PropertyValues.CodeKey(2.5));
      Assert.Equal("A", PropertyValues.CodeKey("A"));
    }

    [Fact]
    public void DatesAsIsoAndEpoch()
    {
      var col = new PropertyColumn("D", "D", FieldKind.Date, null);
      var dt = new DateTime(2026, 12, 25, 10, 11, 12, DateTimeKind.Unspecified);
      Assert.Equal("2026-12-25T10:11:12", PropertyValues.ToJsonValue(dt, col, new PropertyOptions()));
      Assert.Equal("2026-12-25T10:11:12.5Z", PropertyValues.ToJsonValue(new DateTime(2026, 12, 25, 10, 11, 12, 500, DateTimeKind.Utc), col, new PropertyOptions()));
      Assert.Equal(1798193472000L, PropertyValues.ToJsonValue(dt, col, new PropertyOptions { Dates = DateStyle.EpochMilliseconds }));
    }

    [Fact]
    public void DateOnlyTimeOnlyAndOffset()
    {
      var col = new PropertyColumn("D", "D", FieldKind.DateOnly, null);
      var o = new PropertyOptions();
      Assert.Equal("2026-12-25", PropertyValues.ToJsonValue(new DateOnly(2026, 12, 25), col, o));
      Assert.Equal("07:30:00", PropertyValues.ToJsonValue(new TimeOnly(7, 30), col, o));
      Assert.Equal("2026-12-25T10:00:00-06:00",
        PropertyValues.ToJsonValue(new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.FromHours(-6)), col, o));
    }

    [Fact]
    public void OtherValueTypes()
    {
      var col = new PropertyColumn("X", "X", FieldKind.Other, null);
      var o = new PropertyOptions();
      Assert.Null(PropertyValues.ToJsonValue(DBNull.Value, col, o));
      Assert.Null(PropertyValues.ToJsonValue(double.NaN, col, o));
      Assert.Null(PropertyValues.ToJsonValue(new byte[] { 1 }, col, o));
      Assert.Equal(5L, PropertyValues.ToJsonValue(5, col, o));
      Assert.Equal(9_007_199_254_740_993L, PropertyValues.ToJsonValue(9_007_199_254_740_993L, col, o));
      Assert.Equal("{0A1B2C3D-0000-0000-0000-00000000ABCD}",
        PropertyValues.ToJsonValue(Guid.Parse("0a1b2c3d-0000-0000-0000-00000000abcd"), col, o));
    }
  }

  public class WriterTests
  {
    private static List<KeyValuePair<string, object>> Props(params (string, object)[] kv) =>
      kv.Select(p => new KeyValuePair<string, object>(p.Item1, p.Item2)).ToList();

    [Fact]
    public void EmptyCollectionIsValid()
    {
      var fc = Json.Collection(_ => { });
      Assert.Equal("FeatureCollection", fc.GetProperty("type").GetString());
      Assert.Equal(0, fc.GetProperty("features").GetArrayLength());
      Assert.False(fc.TryGetProperty("bbox", out _));
    }

    [Fact]
    public void WritesFeaturesIdsPropertiesAndBbox()
    {
      var p1 = Json.Convert("{\"x\":-95.5,\"y\":29.5}");
      var p2 = Json.Convert("{\"paths\":[[[-96,29],[-95,30]]]}");
      var fc = Json.Collection(w =>
      {
        w.WriteFeature(1L, p1, Props(("NAME", "Valve \"A\" é"), ("DIAM", 12.75), ("ACTIVE", true), ("NOTE", null)));
        w.WriteFeature(2L, p2, Props(("NAME", "Line"), ("DIAM", null), ("ACTIVE", false), ("NOTE", "x")));
        w.WriteFeature(3L, null, Props(("NAME", "No shape"), ("DIAM", 1L), ("ACTIVE", null), ("NOTE", null)));
      }, new GeoJsonWriterOptions { Name = "Valves" });

      Assert.Equal("Valves", fc.GetProperty("name").GetString());
      var features = fc.GetProperty("features");
      Assert.Equal(3, features.GetArrayLength());
      Assert.Equal(1, features[0].GetProperty("id").GetInt64());
      Assert.Equal("Valve \"A\" é", features[0].GetProperty("properties").GetProperty("NAME").GetString());
      Assert.Equal(12.75, features[0].GetProperty("properties").GetProperty("DIAM").GetDouble());
      Assert.Equal(JsonValueKind.Null, features[2].GetProperty("geometry").ValueKind);
      var bbox = fc.GetProperty("bbox").EnumerateArray().Select(e => e.GetDouble()).ToArray();
      Assert.Equal(new[] { -96, 29, -95, 30.0 }, bbox);
    }

    [Fact]
    public void OneFeaturePerLineAndReadableAccents()
    {
      var p = Json.Convert("{\"x\":1,\"y\":2}");
      var text = Json.Text(w =>
      {
        w.WriteFeature(1L, p, Props(("N", "São Paulo")));
        w.WriteFeature(2L, p, Props(("N", "b")));
      });
      var lines = text.Split('\n');
      Assert.StartsWith("{\"type\":\"FeatureCollection\"", lines[0]);
      Assert.StartsWith("{\"type\":\"Feature\"", lines[1]);
      Assert.EndsWith("},", lines[1]);
      Assert.StartsWith("{\"type\":\"Feature\"", lines[2]);
      Assert.StartsWith("],\"bbox\":", lines[3]);
      Assert.Contains("São Paulo", text);
    }

    [Fact]
    public void CrsWrittenOnlyWhenGiven()
    {
      var fc = Json.Collection(_ => { }, new GeoJsonWriterOptions { CrsName = CoordinateDefaults.CrsUrn(2278) });
      Assert.Equal("urn:ogc:def:crs:EPSG::2278", fc.GetProperty("crs").GetProperty("properties").GetProperty("name").GetString());
      Assert.False(Json.Collection(_ => { }).TryGetProperty("crs", out _));
      Assert.Null(CoordinateDefaults.CrsUrn(0));
    }

    [Fact]
    public void PolygonsFollowTheRightHandRule()
    {
      // Every outer ring counterclockwise and every hole clockwise, as RFC 7946 asks.
      var json = "{\"rings\":[[[0,0],[0,10],[10,10],[10,0],[0,0]],[[2,2],[8,2],[8,8],[2,8],[2,2]],[[20,0],[20,5],[25,5],[25,0],[20,0]]]}";
      var geom = Json.Geometry(Json.Convert(json));
      Assert.Equal("MultiPolygon", geom.GetProperty("type").GetString());
      foreach (var poly in geom.GetProperty("coordinates").EnumerateArray())
      {
        int i = 0;
        foreach (var ring in poly.EnumerateArray())
        {
          var r = Json.Ring(ring);
          Assert.Equal(r[0], r[r.Length - 1]);
          Assert.Equal(i == 0, GeoJsonConverter.IsCounterClockwise(r));
          i++;
        }
      }
    }

    [Fact]
    public void FinishTwiceIsHarmlessButWritingAfterIsNot()
    {
      using var ms = new MemoryStream();
      var w = new GeoJsonFeatureWriter(ms);
      w.Finish();
      w.Finish();
      Assert.Throws<InvalidOperationException>(() => w.WriteFeature(null, null, null));
    }

    [Fact]
    public void CountsNullGeometries()
    {
      using var ms = new MemoryStream();
      using var w = new GeoJsonFeatureWriter(ms);
      w.WriteFeature(1L, null, null);
      w.WriteFeature(2L, Json.Convert("{\"x\":1,\"y\":1}"), null);
      Assert.Equal(2, w.FeatureCount);
      Assert.Equal(1, w.NullGeometryCount);
    }
  }

  public class HelperTests
  {
    [Theory]
    [InlineData("Gas Mains", "Gas Mains")]
    [InlineData("Valves: HP/LP", "Valves_ HP_LP")]
    [InlineData("  name.  ", "name")]
    [InlineData("CON", "CON_")]
    [InlineData("", "layer")]
    [InlineData("???", "layer")]
    public void SafeFileNames(string input, string expected) => Assert.Equal(expected, ExportPaths.SafeFileName(input));

    [Fact]
    public void DefaultFileNameHasDate() =>
      Assert.Equal("Pipelines_20261226.geojson", ExportPaths.DefaultFileName("Pipelines", new DateTime(2026, 12, 26)));

    [Theory]
    [InlineData(@"C:\out\valves", @"C:\out\valves.geojson")]
    [InlineData(@"C:\out\valves.json", @"C:\out\valves.json")]
    [InlineData("\"C:\\out\\v.geojson\"", @"C:\out\v.geojson")]
    public void ExtensionAdded(string input, string expected) => Assert.Equal(expected, ExportPaths.WithGeoJsonExtension(input));

    [Fact]
    public void CurveDeviationIsAboutACentimeter()
    {
      Assert.Equal(0.01, CoordinateDefaults.CurveDeviation(false, 1.0), 9);
      Assert.Equal(0.0328083, CoordinateDefaults.CurveDeviation(false, 0.3048006096), 6);
      Assert.True(CoordinateDefaults.CurveDeviation(true, 0) < 1e-6);
      Assert.Equal(0.01, CoordinateDefaults.CurveDeviation(false, 0), 9);
    }

    [Fact]
    public void Precision() 
    {
      Assert.Equal(6, CoordinateDefaults.Precision(true));
      Assert.Equal(3, CoordinateDefaults.Precision(false));
    }

    [Fact]
    public void BatchesSplitEvenly()
    {
      var batches = Batches.Of(Enumerable.Range(1, 2500).Select(i => (long)i)).ToList();
      Assert.Equal(new[] { 1000, 1000, 500 }, batches.Select(b => b.Count));
      Assert.Empty(Batches.Of(new long[0]));
    }

    [Fact]
    public void SummaryReadsWell()
    {
      var r = new ExportResult
      {
        OutputPath = @"C:\out\Valves_20261226.geojson", FeatureCount = 1234, SelectedOnly = true,
        NullGeometryCount = 3, UnconvertedCount = 1, DensifiedCount = 1, FileBytes = 2_500_000
      };
      Assert.Equal("Exported 1,234 selected features to Valves_20261226.geojson (2.4 MB). " +
                   "2 features had no shape, so their geometry is null. " +
                   "1 shape couldn't be converted, so its geometry is null. " +
                   "1 shape with curves was densified into short straight segments.", r.Summary());

      var one = new ExportResult { OutputPath = "a.geojson", FeatureCount = 1, FileBytes = 300, KeptLayerCrs = true };
      Assert.Equal("Exported 1 feature to a.geojson (300 bytes). Coordinates are in the layer's coordinate system, not WGS84.", one.Summary());
    }
  }
}
