using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace GeoJsonExport.Core
{
  public sealed class GeoJsonWriterOptions
  {
    /// <summary>Written as the collection's "name" member (a common extension). Null leaves it out.</summary>
    public string Name { get; set; }

    /// <summary>
    /// Written as the old GeoJSON 2008 "crs" member, e.g. "urn:ogc:def:crs:EPSG::2278", for files kept in the layer's
    /// coordinate system. RFC 7946 has no "crs" member, so leave this null for standard WGS84 output.
    /// </summary>
    public string CrsName { get; set; }

    /// <summary>Write a "bbox" member around every feature (2D).</summary>
    public bool WriteBbox { get; set; } = true;
  }

  /// <summary>
  /// Streams a GeoJSON FeatureCollection to a stream, one feature per line, so a large export never sits in memory.
  /// The "bbox" member is written after "features", since it's only known at the end (member order doesn't matter in JSON).
  /// </summary>
  public sealed class GeoJsonFeatureWriter : IDisposable
  {
    private static readonly byte[] NewLine = { (byte)'\n' };
    private static readonly byte[] CommaNewLine = { (byte)',', (byte)'\n' };

    private readonly Stream _stream;
    private readonly GeoJsonWriterOptions _options;
    private readonly ArrayBufferWriter<byte> _buffer = new ArrayBufferWriter<byte>(4096);
    private readonly Utf8JsonWriter _json;
    private double[] _bbox;
    private bool _started;
    private bool _finished;

    private static readonly JsonWriterOptions JsonOptions = new JsonWriterOptions
    {
      // Keeps é, ñ, ° and the like readable; JSON-special characters are still escaped.
      Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
      Indented = false,
      SkipValidation = false
    };

    public GeoJsonFeatureWriter(Stream stream, GeoJsonWriterOptions options = null)
    {
      _stream = stream ?? throw new ArgumentNullException(nameof(stream));
      _options = options ?? new GeoJsonWriterOptions();
      _json = new Utf8JsonWriter(_buffer, JsonOptions);
    }

    public int FeatureCount { get; private set; }
    public int NullGeometryCount { get; private set; }

    /// <summary>[west, south, east, north] of everything written, or null when no feature had a geometry.</summary>
    public double[] Bbox => _bbox == null ? null : (double[])_bbox.Clone();

    private void Start()
    {
      if (_started) return;
      _started = true;
      _json.Reset();
      _buffer.Clear();
      // The opening, written by hand so features can go one per line after it.
      var sb = new StringBuilder("{\"type\":\"FeatureCollection\"");
      if (!string.IsNullOrEmpty(_options.Name)) sb.Append(",\"name\":").Append(Quote(_options.Name));
      if (!string.IsNullOrEmpty(_options.CrsName))
      {
        sb.Append(",\"crs\":{\"type\":\"name\",\"properties\":{\"name\":").Append(Quote(_options.CrsName)).Append("}}");
      }
      sb.Append(",\"features\":[");
      var bytes = Encoding.UTF8.GetBytes(sb.ToString());
      _stream.Write(bytes, 0, bytes.Length);
    }

    private static string Quote(string s) => "\"" + JsonEncodedText.Encode(s, JavaScriptEncoder.UnsafeRelaxedJsonEscaping).ToString() + "\"";

    /// <summary>
    /// Writes one feature. <paramref name="id"/> may be null (left out), a whole number or a string.
    /// <paramref name="geometry"/> null writes "geometry": null. Property values must come from <see cref="PropertyValues.ToJsonValue"/>.
    /// </summary>
    public void WriteFeature(object id, GeoJsonGeometry geometry, IReadOnlyList<KeyValuePair<string, object>> properties)
    {
      if (_finished) throw new InvalidOperationException("The collection is already finished.");
      Start();

      _buffer.Clear();
      _json.Reset(_buffer);
      _json.WriteStartObject();
      _json.WriteString("type", "Feature");
      if (id != null)
      {
        _json.WritePropertyName("id");
        WriteValue(id);
      }
      _json.WritePropertyName("geometry");
      if (geometry == null)
      {
        _json.WriteNullValue();
        NullGeometryCount++;
      }
      else
      {
        _json.WriteStartObject();
        _json.WriteString("type", geometry.Type);
        _json.WritePropertyName("coordinates");
        WriteCoordinates(geometry.Coordinates);
        _json.WriteEndObject();
      }
      _json.WritePropertyName("properties");
      if (properties == null) _json.WriteNullValue();
      else
      {
        _json.WriteStartObject();
        foreach (var kv in properties)
        {
          _json.WritePropertyName(kv.Key);
          WriteValue(kv.Value);
        }
        _json.WriteEndObject();
      }
      _json.WriteEndObject();
      _json.Flush();

      _stream.Write(FeatureCount == 0 ? NewLine : CommaNewLine);
      _stream.Write(_buffer.WrittenSpan);
      FeatureCount++;
    }

    private void WriteValue(object v)
    {
      switch (v)
      {
        case null: _json.WriteNullValue(); break;
        case string s: _json.WriteStringValue(s); break;
        case bool b: _json.WriteBooleanValue(b); break;
        case long l: _json.WriteNumberValue(l); break;
        case int i: _json.WriteNumberValue(i); break;
        case short sh: _json.WriteNumberValue(sh); break;
        case double d:
          if (double.IsNaN(d) || double.IsInfinity(d)) _json.WriteNullValue();
          else _json.WriteNumberValue(d);
          break;
        case float f:
          if (float.IsNaN(f) || float.IsInfinity(f)) _json.WriteNullValue();
          else _json.WriteNumberValue((double)f);
          break;
        case decimal m: _json.WriteNumberValue(m); break;
        default: _json.WriteStringValue(Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture)); break;
      }
    }

    private void WriteCoordinates(object coords)
    {
      switch (coords)
      {
        case double[] p:
          _json.WriteStartArray();
          foreach (var c in p) _json.WriteNumberValue(c);
          _json.WriteEndArray();
          ExtendBbox(p);
          break;
        case System.Collections.IEnumerable list:
          _json.WriteStartArray();
          foreach (var item in list) WriteCoordinates(item);
          _json.WriteEndArray();
          break;
        default:
          throw new ArgumentException("Unexpected coordinate value: " + coords?.GetType().Name);
      }
    }

    private void ExtendBbox(double[] p)
    {
      if (!_options.WriteBbox) return;
      if (_bbox == null) _bbox = new[] { p[0], p[1], p[0], p[1] };
      else
      {
        if (p[0] < _bbox[0]) _bbox[0] = p[0];
        if (p[1] < _bbox[1]) _bbox[1] = p[1];
        if (p[0] > _bbox[2]) _bbox[2] = p[0];
        if (p[1] > _bbox[3]) _bbox[3] = p[1];
      }
    }

    /// <summary>Closes the features array and the collection. Call once, after the last feature.</summary>
    public void Finish()
    {
      if (_finished) return;
      Start();
      _finished = true;
      var sb = new StringBuilder(FeatureCount == 0 ? "]" : "\n]");
      if (_options.WriteBbox && _bbox != null)
      {
        _buffer.Clear();
        _json.Reset(_buffer);
        _json.WriteStartArray();
        foreach (var c in _bbox) _json.WriteNumberValue(c);
        _json.WriteEndArray();
        _json.Flush();
        sb.Append(",\"bbox\":").Append(Encoding.UTF8.GetString(_buffer.WrittenSpan));
      }
      sb.Append("}\n");
      var bytes = Encoding.UTF8.GetBytes(sb.ToString());
      _stream.Write(bytes, 0, bytes.Length);
      _stream.Flush();
    }

    public void Dispose() => _json.Dispose();
  }
}
