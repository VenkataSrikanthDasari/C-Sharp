using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace GeoJsonExport.Core
{
  /// <summary>File names and paths for the output.</summary>
  public static class ExportPaths
  {
    private static readonly HashSet<string> ReservedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
      "CON", "PRN", "AUX", "NUL",
      "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
      "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private const string BadChars = "\\/:*?\"<>|";

    /// <summary>A layer name made safe for a Windows file name: bad characters become _, no trailing dots or spaces.</summary>
    public static string SafeFileName(string layerName)
    {
      var sb = new StringBuilder();
      foreach (char c in (layerName ?? string.Empty).Trim())
      {
        sb.Append(c < 32 || BadChars.IndexOf(c) >= 0 ? '_' : c);
      }
      string name = sb.ToString().TrimEnd('.', ' ').TrimStart(' ');
      if (name.Length > 100) name = name.Substring(0, 100).TrimEnd('.', ' ');
      if (name.Length == 0 || name.All(ch => ch == '_')) name = "layer";
      if (ReservedNames.Contains(name)) name += "_";
      return name;
    }

    /// <summary>"Pipelines_20261226.geojson".</summary>
    public static string DefaultFileName(string layerName, DateTime date) =>
      SafeFileName(layerName) + "_" + date.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".geojson";

    /// <summary>Adds .geojson when the path has no extension. .json and any other extension the user typed are kept.</summary>
    public static string WithGeoJsonExtension(string path)
    {
      if (string.IsNullOrWhiteSpace(path)) return path;
      path = path.Trim().Trim('"');
      return string.IsNullOrEmpty(Path.GetExtension(path)) ? path + ".geojson" : path;
    }

    /// <summary>The temporary file written first, then moved over the real one when the export finishes.</summary>
    public static string PartialPath(string outputPath) => outputPath + ".partial";
  }

  /// <summary>Defaults that depend on the coordinate system.</summary>
  public static class CoordinateDefaults
  {
    /// <summary>Decimal places: 6 for degrees (about 10 cm), 3 for feet or meters (a millimeter or so).</summary>
    public static int Precision(bool outputIsGeographic) => outputIsGeographic ? 6 : 3;

    /// <summary>
    /// How far a densified curve may stray from the true arc, in the units of the layer's coordinate system:
    /// about 1 cm. <paramref name="metersPerUnit"/> is the linear unit's size (0.3048006096 for US survey feet).
    /// </summary>
    public static double CurveDeviation(bool sourceIsGeographic, double metersPerUnit)
    {
      const double targetMeters = 0.01;
      if (sourceIsGeographic) return targetMeters / 111_320.0; // meters per degree at the equator
      if (!(metersPerUnit > 0) || double.IsInfinity(metersPerUnit)) return targetMeters;
      return targetMeters / metersPerUnit;
    }

    /// <summary>"urn:ogc:def:crs:EPSG::2278", or null when there is no usable WKID.</summary>
    public static string CrsUrn(int wkid) => wkid > 0 ? "urn:ogc:def:crs:EPSG::" + wkid.ToString(CultureInfo.InvariantCulture) : null;
  }

  /// <summary>Splits ObjectIDs into batches for queries (some databases refuse more than 1,000 in one IN list).</summary>
  public static class Batches
  {
    public const int DefaultSize = 1000;

    public static IEnumerable<List<long>> Of(IEnumerable<long> ids, int size = DefaultSize)
    {
      if (size < 1) throw new ArgumentOutOfRangeException(nameof(size));
      var batch = new List<long>(size);
      foreach (var id in ids ?? Enumerable.Empty<long>())
      {
        batch.Add(id);
        if (batch.Count == size)
        {
          yield return batch;
          batch = new List<long>(size);
        }
      }
      if (batch.Count > 0) yield return batch;
    }
  }

  /// <summary>What happened during an export, and the sentence the pane shows.</summary>
  public sealed class ExportResult
  {
    public string OutputPath { get; set; }
    public int FeatureCount { get; set; }
    public int NullGeometryCount { get; set; }
    public int DensifiedCount { get; set; }
    public int FlattenedCurveCount { get; set; }
    public int UnconvertedCount { get; set; }
    public bool SelectedOnly { get; set; }
    public bool KeptLayerCrs { get; set; }
    public long FileBytes { get; set; }

    public string Summary()
    {
      var c = CultureInfo.InvariantCulture;
      string what = SelectedOnly ? (FeatureCount == 1 ? "selected feature" : "selected features")
                                 : (FeatureCount == 1 ? "feature" : "features");
      var sb = new StringBuilder();
      sb.Append("Exported ").Append(FeatureCount.ToString("N0", c)).Append(' ').Append(what)
        .Append(" to ").Append(FileNameOf(OutputPath))
        .Append(" (").Append(SizeText(FileBytes)).Append(").");
      if (KeptLayerCrs) sb.Append(" Coordinates are in the layer's coordinate system, not WGS84.");
      int noShape = NullGeometryCount - UnconvertedCount;
      if (noShape > 0)
        sb.Append(' ').Append(Plural(noShape, "feature had", "features had")).Append(" no shape, so ")
          .Append(noShape == 1 ? "its" : "their").Append(" geometry is null.");
      if (UnconvertedCount > 0)
        sb.Append(' ').Append(Plural(UnconvertedCount, "shape", "shapes")).Append(" couldn't be converted, so ")
          .Append(UnconvertedCount == 1 ? "its" : "their").Append(" geometry is null.");
      if (DensifiedCount > 0)
        sb.Append(' ').Append(Plural(DensifiedCount, "shape with curves was", "shapes with curves were"))
          .Append(" densified into short straight segments.");
      if (FlattenedCurveCount > 0)
        sb.Append(' ').Append(Plural(FlattenedCurveCount, "curve", "curves")).Append(" couldn't be densified and ")
          .Append(FlattenedCurveCount == 1 ? "was" : "were").Append(" replaced by a straight line.");
      return sb.ToString();
    }

    /// <summary>The file name after the last \ or /, whichever system the path came from.</summary>
    private static string FileNameOf(string path)
    {
      if (string.IsNullOrEmpty(path)) return string.Empty;
      int cut = Math.Max(path.LastIndexOf('\\'), path.LastIndexOf('/'));
      return cut >= 0 ? path.Substring(cut + 1) : path;
    }

    private static string Plural(int n, string one, string many) =>
      n.ToString("N0", CultureInfo.InvariantCulture) + " " + (n == 1 ? one : many);

    public static string SizeText(long bytes)
    {
      var c = CultureInfo.InvariantCulture;
      if (bytes < 1024) return bytes.ToString(c) + " bytes";
      if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("0.#", c) + " KB";
      if (bytes < 1024L * 1024 * 1024) return (bytes / (1024.0 * 1024)).ToString("0.#", c) + " MB";
      return (bytes / (1024.0 * 1024 * 1024)).ToString("0.##", c) + " GB";
    }
  }
}
