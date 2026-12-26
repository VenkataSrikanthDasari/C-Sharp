using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using ArcGIS.Core.Data;
using ArcGIS.Core.Geometry;
using ArcGIS.Desktop.Mapping;
using GeoJsonExport.Core;

namespace GeoJsonExport
{
  /// <summary>What to export and how. Built by the pane on the UI thread, read by the exporter on the CIM thread.</summary>
  internal sealed class ExportRequest
  {
    public FeatureLayer Layer { get; set; }
    public bool SelectedOnly { get; set; }

    /// <summary>Field names to write as properties. Null writes every field that can be written.</summary>
    public IReadOnlyList<string> Fields { get; set; }

    public PropertyOptions PropertyOptions { get; set; } = new PropertyOptions();
    public GeometryOptions GeometryOptions { get; set; } = new GeometryOptions();

    /// <summary>Keep the layer's own coordinates (not standard GeoJSON) instead of projecting to WGS84.</summary>
    public bool KeepLayerCrs { get; set; }

    /// <summary>Write each feature's ObjectID as its "id".</summary>
    public bool WriteIds { get; set; } = true;

    public string OutputPath { get; set; }
  }

  /// <summary>
  /// Reads a feature layer and writes a GeoJSON file. Everything here touches the geodatabase or geometry engine,
  /// so <see cref="Run"/> must be called on ArcGIS Pro's main CIM thread (inside QueuedTask.Run).
  /// </summary>
  internal static class GeoJsonExporter
  {
    /// <summary>How often progress is reported, in features.</summary>
    public const int ProgressEvery = 250;

    /// <summary>The fields the pane lists for a layer: name and alias as the layer shows them, type, coded values, visibility.</summary>
    public static List<(FieldInfo Info, bool IsVisible)> ReadFields(FeatureLayer layer)
    {
      var codedValuesByField = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
      try
      {
        using (Table table = layer.GetTable())
        {
          foreach (Field field in table.GetDefinition().GetFields())
          {
            try
            {
              if (field.GetDomain() is CodedValueDomain cvd)
              {
                var map = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var pair in cvd.GetCodedValuePairs())
                {
                  var key = PropertyValues.CodeKey(pair.Key);
                  if (key != null && !map.ContainsKey(key)) map[key] = pair.Value;
                }
                codedValuesByField[field.Name] = map;
              }
            }
            catch (Exception)
            {
              // A field whose domain can't be read just keeps its codes.
            }
          }
        }
      }
      catch (Exception)
      {
        // Some joined or service tables don't expose a definition; export still works, without domain descriptions.
      }

      var list = new List<(FieldInfo, bool)>();
      foreach (FieldDescription fd in layer.GetFieldDescriptions())
      {
        codedValuesByField.TryGetValue(fd.Name, out var codes);
        if (codes == null)
        {
          // A joined field is named "Table.Field" by the layer but "Field" by its own table definition.
          int dot = fd.Name.LastIndexOf('.');
          if (dot > 0) codedValuesByField.TryGetValue(fd.Name.Substring(dot + 1), out codes);
        }
        list.Add((new FieldInfo(fd.Name, fd.Alias, KindOf(fd.Type), codes), fd.IsVisible));
      }
      return list;
    }

    public static FieldKind KindOf(FieldType type)
    {
      switch (type)
      {
        case FieldType.String: return FieldKind.Text;
        case FieldType.SmallInteger: return FieldKind.SmallInteger;
        case FieldType.Integer: return FieldKind.Integer;
        case FieldType.BigInteger: return FieldKind.BigInteger;
        case FieldType.Single: return FieldKind.Single;
        case FieldType.Double: return FieldKind.Double;
        case FieldType.Date: return FieldKind.Date;
        case FieldType.DateOnly: return FieldKind.DateOnly;
        case FieldType.TimeOnly: return FieldKind.TimeOnly;
        case FieldType.TimestampOffset: return FieldKind.TimestampOffset;
        case FieldType.GUID: return FieldKind.Guid;
        case FieldType.GlobalID: return FieldKind.GlobalId;
        case FieldType.OID: return FieldKind.ObjectId;
        case FieldType.Geometry: return FieldKind.Geometry;
        case FieldType.Blob: return FieldKind.Blob;
        case FieldType.Raster: return FieldKind.Raster;
        case FieldType.XML: return FieldKind.Xml;
        default: return FieldKind.Other;
      }
    }

    /// <summary>Selected features in the layer.</summary>
    public static long SelectedCount(FeatureLayer layer) => Convert.ToInt64(layer.SelectionCount);

    /// <summary>Features the layer shows (its definition query applied), or -1 when the count can't be read.</summary>
    public static long TotalCount(FeatureLayer layer)
    {
      try
      {
        using (Table table = layer.GetTable())
        {
          var filter = new QueryFilter { WhereClause = layer.DefinitionQuery ?? string.Empty };
          return Convert.ToInt64(table.GetCount(filter));
        }
      }
      catch (Exception)
      {
        return -1;
      }
    }

    /// <summary>True when the layer's coordinate system is geographic (degrees).</summary>
    public static bool IsGeographic(FeatureLayer layer) => layer.GetSpatialReference()?.IsGeographic ?? false;

    public static ExportResult Run(ExportRequest request, IProgress<int> progress, CancellationToken cancel)
    {
      if (request?.Layer == null) throw new ArgumentException("Pick a layer to export.");
      if (string.IsNullOrWhiteSpace(request.OutputPath)) throw new ArgumentException("Choose where to save the file.");

      FeatureLayer layer = request.Layer;
      SpatialReference layerSr = layer.GetSpatialReference();

      ProjectionTransformation toWgs84 = null;
      if (!request.KeepLayerCrs)
      {
        if (layerSr == null || layerSr.IsUnknown)
        {
          throw new InvalidOperationException(
            $"{layer.Name} has no coordinate system, so it can't be projected to WGS84. " +
            "Define its projection, or tick \"Keep the layer's coordinate system\".");
        }
        if (layerSr.Wkid != 4326 && layerSr.LatestWkid != 4326)
        {
          // Uses ArcGIS Pro's default geographic transformation between the two systems.
          toWgs84 = ProjectionTransformation.Create(layerSr, SpatialReferences.WGS84);
        }
      }

      double curveDeviation = CoordinateDefaults.CurveDeviation(
        layerSr?.IsGeographic ?? false,
        layerSr?.Unit?.ConversionFactor ?? 1.0);

      List<PropertyColumn> columns = PropertyPlanner.Plan(
        ReadFields(layer).Select(f => f.Info), request.Fields, request.PropertyOptions);

      var result = new ExportResult
      {
        OutputPath = request.OutputPath,
        SelectedOnly = request.SelectedOnly,
        KeptLayerCrs = request.KeepLayerCrs
      };

      string crsName = null;
      if (request.KeepLayerCrs && layerSr != null)
      {
        crsName = CoordinateDefaults.CrsUrn(layerSr.LatestWkid > 0 ? layerSr.LatestWkid : layerSr.Wkid);
      }

      string folder = Path.GetDirectoryName(request.OutputPath);
      if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);
      string partialPath = ExportPaths.PartialPath(request.OutputPath);

      try
      {
        using (var stream = new FileStream(partialPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
        using (var writer = new GeoJsonFeatureWriter(stream, new GeoJsonWriterOptions { Name = layer.Name, CrsName = crsName }))
        {
          int[] fieldIndexes = null;
          var props = new List<KeyValuePair<string, object>>(columns.Count);

          foreach (QueryFilter filter in Filters(layer, request.SelectedOnly))
          {
            cancel.ThrowIfCancellationRequested();
            using (RowCursor cursor = layer.Search(filter))
            {
              while (cursor.MoveNext())
              {
                cancel.ThrowIfCancellationRequested();
                using (Row row = cursor.Current)
                {
                  fieldIndexes ??= columns.Select(c => row.FindField(c.FieldName)).ToArray();

                  props.Clear();
                  for (int i = 0; i < columns.Count; i++)
                  {
                    object raw = fieldIndexes[i] >= 0 ? row[fieldIndexes[i]] : null;
                    props.Add(new KeyValuePair<string, object>(columns[i].Key, PropertyValues.ToJsonValue(raw, columns[i], request.PropertyOptions)));
                  }

                  GeoJsonGeometry geometry = null;
                  if (row is Feature feature)
                  {
                    geometry = ConvertShape(feature.GetShape(), toWgs84, curveDeviation, request.GeometryOptions, result);
                  }

                  object id = request.WriteIds ? (object)row.GetObjectID() : null;
                  writer.WriteFeature(id, geometry, props);

                  if (writer.FeatureCount % ProgressEvery == 0) progress?.Report(writer.FeatureCount);
                }
              }
            }
          }

          writer.Finish();
          result.FeatureCount = writer.FeatureCount;
          result.NullGeometryCount = writer.NullGeometryCount;
        }

        File.Move(partialPath, request.OutputPath, overwrite: true);
        result.FileBytes = new FileInfo(request.OutputPath).Length;
        progress?.Report(result.FeatureCount);
        return result;
      }
      catch
      {
        TryDelete(partialPath);
        throw;
      }
    }

    /// <summary>
    /// One filter for all features, or the selection's ObjectIDs in batches of 1,000.
    /// Searching through the layer means its definition query is respected either way.
    /// </summary>
    private static IEnumerable<QueryFilter> Filters(FeatureLayer layer, bool selectedOnly)
    {
      if (!selectedOnly)
      {
        yield return new QueryFilter();
        yield break;
      }

      List<long> ids;
      using (Selection selection = layer.GetSelection())
      {
        ids = selection.GetObjectIDs().Select(id => Convert.ToInt64(id)).ToList();
      }
      if (ids.Count == 0) throw new InvalidOperationException($"No features are selected in {layer.Name}.");
      ids.Sort();
      foreach (var batch in Batches.Of(ids)) yield return new QueryFilter { ObjectIDs = batch };
    }

    private static GeoJsonGeometry ConvertShape(Geometry shape, ProjectionTransformation toWgs84, double curveDeviation,
                                                GeometryOptions options, ExportResult result)
    {
      if (shape == null || shape.IsEmpty) return null;
      try
      {
        // GeoJSON has no true curves: replace arcs and Béziers with short straight segments (about 1 cm off at most),
        // in the layer's own units, before projecting.
        if (shape is Multipart multipart && multipart.HasCurves)
        {
          shape = GeometryEngine.Instance.DensifyByDeviation(shape, curveDeviation);
          result.DensifiedCount++;
        }

        if (toWgs84 != null) shape = GeometryEngine.Instance.ProjectEx(shape, toWgs84);
        if (shape == null || shape.IsEmpty)
        {
          result.UnconvertedCount++;
          return null;
        }

        EsriGeometry esri = EsriGeometry.Parse(shape.ToJson());
        result.FlattenedCurveCount += esri.FlattenedCurves;
        GeoJsonGeometry geometry = GeoJsonConverter.Convert(esri, options);
        if (geometry == null) result.UnconvertedCount++;
        return geometry;
      }
      catch (Exception ex) when (!(ex is OperationCanceledException))
      {
        result.UnconvertedCount++;
        return null;
      }
    }

    private static void TryDelete(string path)
    {
      try
      {
        if (File.Exists(path)) File.Delete(path);
      }
      catch (Exception)
      {
        // Leave it; the next export to the same path overwrites it.
      }
    }
  }
}
