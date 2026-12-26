using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace GeoJsonExport.Core
{
  /// <summary>Field types as the exporter sees them (mapped from ArcGIS Pro's FieldType by the add-in).</summary>
  public enum FieldKind
  {
    Text, SmallInteger, Integer, BigInteger, Single, Double, Date, DateOnly, TimeOnly, TimestampOffset,
    Guid, GlobalId, ObjectId, Geometry, Blob, Raster, Xml, Other
  }

  /// <summary>A layer field: name as the cursor returns it, alias as the layer shows it, and its coded values if any.</summary>
  public sealed class FieldInfo
  {
    public FieldInfo(string name, string alias, FieldKind kind, IReadOnlyDictionary<string, string> codedValues = null)
    {
      Name = name;
      Alias = alias;
      Kind = kind;
      CodedValues = codedValues;
    }

    public string Name { get; }
    public string Alias { get; }
    public FieldKind Kind { get; }

    /// <summary>Coded value domain: code (as <see cref="PropertyValues.CodeKey"/> writes it) to description.</summary>
    public IReadOnlyDictionary<string, string> CodedValues { get; }

    /// <summary>Shapes, blobs, rasters and XML can't go into GeoJSON properties.</summary>
    public bool IsExportable => !string.IsNullOrEmpty(Name) &&
      Kind != FieldKind.Geometry && Kind != FieldKind.Blob && Kind != FieldKind.Raster && Kind != FieldKind.Xml;
  }

  public enum DateStyle
  {
    /// <summary>ISO 8601 text: 2026-12-25T10:11:12 (no zone when the field has none).</summary>
    Iso,
    /// <summary>Milliseconds since 1970-01-01, reading dates without a zone as UTC.</summary>
    EpochMilliseconds
  }

  public sealed class PropertyOptions
  {
    /// <summary>Property names from field aliases instead of field names.</summary>
    public bool UseAliases { get; set; }

    /// <summary>Write coded value domain descriptions instead of the stored codes.</summary>
    public bool DecodeDomains { get; set; }

    public DateStyle Dates { get; set; } = DateStyle.Iso;
  }

  /// <summary>One property in the output: which field it reads and the name it's written under.</summary>
  public sealed class PropertyColumn
  {
    public PropertyColumn(string fieldName, string key, FieldKind kind, IReadOnlyDictionary<string, string> codes)
    {
      FieldName = fieldName;
      Key = key;
      Kind = kind;
      Codes = codes;
    }

    public string FieldName { get; }
    public string Key { get; }
    public FieldKind Kind { get; }

    /// <summary>Set only when domain descriptions are written.</summary>
    public IReadOnlyDictionary<string, string> Codes { get; }
  }

  public static class PropertyPlanner
  {
    /// <summary>
    /// Works out the properties once per export, in field order.
    /// <paramref name="chosen"/> null means every exportable field; names match case-insensitively.
    /// Aliases that are empty fall back to the field name. Names that repeat (an alias used twice, or the same
    /// field name from two joined tables) fall back to the field name, then get _2, _3, so no column is lost.
    /// </summary>
    public static List<PropertyColumn> Plan(IEnumerable<FieldInfo> fields, IEnumerable<string> chosen, PropertyOptions opts)
    {
      opts ??= new PropertyOptions();
      var wanted = chosen == null ? null : new HashSet<string>(chosen, StringComparer.OrdinalIgnoreCase);
      var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      var columns = new List<PropertyColumn>();
      foreach (var f in fields ?? Enumerable.Empty<FieldInfo>())
      {
        if (f == null || !f.IsExportable) continue;
        if (wanted != null && !wanted.Contains(f.Name)) continue;

        string key = opts.UseAliases && !string.IsNullOrWhiteSpace(f.Alias) ? f.Alias.Trim() : f.Name;
        if (used.Contains(key))
        {
          if (key != f.Name && !used.Contains(f.Name)) key = f.Name;
          string baseKey = key;
          int n = 2;
          while (used.Contains(key)) key = baseKey + "_" + n++;
        }
        used.Add(key);

        var codes = opts.DecodeDomains && f.CodedValues != null && f.CodedValues.Count > 0 ? f.CodedValues : null;
        columns.Add(new PropertyColumn(f.Name, key, f.Kind, codes));
      }
      return columns;
    }
  }

  /// <summary>Turns field values into values the GeoJSON writer can write (null, string, bool, long, double, decimal).</summary>
  public static class PropertyValues
  {
    /// <summary>
    /// The text a coded value is looked up by, so 1 (short), 1 (int) and 1.0 (double) all match the code 1.
    /// </summary>
    public static string CodeKey(object code)
    {
      switch (code)
      {
        case null: return null;
        case DBNull _: return null;
        case string s: return s;
        case sbyte _: case byte _: case short _: case ushort _: case int _: case uint _: case long _: case ulong _:
          return System.Convert.ToDecimal(code, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
        case float f: return NumberKey(f);
        case double d: return NumberKey(d);
        case decimal m: return (m / 1.0000000000000000000000000000m).ToString(CultureInfo.InvariantCulture); // drops trailing zeros
        case Guid g: return g.ToString("B").ToUpperInvariant();
        default: return System.Convert.ToString(code, CultureInfo.InvariantCulture);
      }
    }

    private static string NumberKey(double d)
    {
      if (double.IsNaN(d) || double.IsInfinity(d)) return d.ToString(CultureInfo.InvariantCulture);
      if (d == Math.Floor(d) && Math.Abs(d) < 1e15) return ((long)d).ToString(CultureInfo.InvariantCulture);
      return d.ToString("R", CultureInfo.InvariantCulture);
    }

    public static object ToJsonValue(object raw, PropertyColumn column, PropertyOptions opts)
    {
      if (raw == null || raw is DBNull) return null;
      opts ??= new PropertyOptions();

      if (column?.Codes != null)
      {
        var key = CodeKey(raw);
        if (key != null && column.Codes.TryGetValue(key, out var label)) return label;
      }

      switch (raw)
      {
        case string s: return s;
        case bool b: return b;
        case sbyte _: case byte _: case short _: case ushort _: case int _: case uint _: case long _:
          return System.Convert.ToInt64(raw, CultureInfo.InvariantCulture);
        case ulong ul: return ul <= long.MaxValue ? (object)(long)ul : (decimal)ul;
        case float f: return Finite(f);
        case double d: return Finite(d);
        case decimal m: return m;
        case DateTime dt: return DateValue(dt, opts.Dates);
        case DateTimeOffset dto:
          return opts.Dates == DateStyle.EpochMilliseconds
            ? (object)dto.ToUnixTimeMilliseconds()
            : dto.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture);
        case DateOnly date:
          return opts.Dates == DateStyle.EpochMilliseconds
            ? (object)new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).ToUnixTimeMilliseconds()
            : date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        case TimeOnly time:
          // A time of day has no epoch; it's always written as text.
          return time.ToString(time.Millisecond == 0 ? "HH:mm:ss" : "HH:mm:ss.fff", CultureInfo.InvariantCulture);
        case Guid g: return g.ToString("B").ToUpperInvariant();
        case byte[] _: return null;
        default: return System.Convert.ToString(raw, CultureInfo.InvariantCulture);
      }
    }

    private static object Finite(double d) => double.IsNaN(d) || double.IsInfinity(d) ? null : (object)d;

    private static object DateValue(DateTime dt, DateStyle style)
    {
      if (style == DateStyle.EpochMilliseconds)
      {
        var utc = dt.Kind == DateTimeKind.Local ? dt.ToUniversalTime() : DateTime.SpecifyKind(dt, DateTimeKind.Utc);
        return new DateTimeOffset(utc).ToUnixTimeMilliseconds();
      }
      string text = dt.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture);
      if (dt.Kind == DateTimeKind.Utc) text += "Z";
      else if (dt.Kind == DateTimeKind.Local) text = dt.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture);
      return text;
    }
  }
}
