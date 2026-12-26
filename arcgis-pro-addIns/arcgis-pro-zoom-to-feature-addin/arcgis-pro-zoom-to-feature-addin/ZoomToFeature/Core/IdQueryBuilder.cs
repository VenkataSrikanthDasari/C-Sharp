using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ZoomToFeature.Core
{
  /// <summary>
  /// The where clauses for one search, plus what is needed to match returned rows
  /// back to the IDs the user typed.
  /// </summary>
  public sealed class IdQuery
  {
    internal IdQuery(string fieldName, IdFieldKind kind, bool matchCase,
                     IReadOnlyList<string> whereClauses, IReadOnlyList<string> invalidIds,
                     IReadOnlyList<KeyValuePair<string, string>> keys)
    {
      FieldName = fieldName;
      Kind = kind;
      MatchCase = matchCase;
      WhereClauses = whereClauses;
      InvalidIds = invalidIds;
      Keys = keys;
    }

    public string FieldName { get; }
    public IdFieldKind Kind { get; }
    public bool MatchCase { get; }

    /// <summary>One clause per batch of IDs (databases limit the size of an IN list).</summary>
    public IReadOnlyList<string> WhereClauses { get; }

    /// <summary>IDs that can't be a value of this field (for example "A12" on a number field).</summary>
    public IReadOnlyList<string> InvalidIds { get; }

    /// <summary>Comparison key and the ID as typed, in typed order, one entry per distinct key.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Keys { get; }

    /// <summary>The comparison key for a value read from a row, or null if it has none.</summary>
    public string KeyForValue(object value) => IdQueryBuilder.KeyForValue(value, Kind, MatchCase);
  }

  public static class IdQueryBuilder
  {
    /// <summary>Oracle refuses more than 1000 items in an IN list; 500 leaves room.</summary>
    public const int DefaultBatchSize = 500;

    public static IdQuery Build(string fieldName, IdFieldKind kind, IEnumerable<string> ids,
                                bool matchCase = false, int batchSize = DefaultBatchSize)
    {
      if (string.IsNullOrWhiteSpace(fieldName)) throw new ArgumentException("A field name is required.", nameof(fieldName));
      if (batchSize < 1) throw new ArgumentOutOfRangeException(nameof(batchSize));
      if (ids == null) throw new ArgumentNullException(nameof(ids));

      var invalid = new List<string>();
      var keys = new List<KeyValuePair<string, string>>();
      var literals = new List<string>();
      var seenKeys = new HashSet<string>(StringComparer.Ordinal);

      foreach (var id in ids)
      {
        if (!TryNormalizeInput(id, kind, matchCase, out var key, out var literal))
        {
          invalid.Add(id);
          continue;
        }
        if (!seenKeys.Add(key)) continue;   // "abc" and "ABC" when case is ignored, "7" and "7.0" on an integer field
        keys.Add(new KeyValuePair<string, string>(key, id));
        literals.Add(literal);
      }

      bool ignoreCase = kind == IdFieldKind.Text && !matchCase;
      string column = ignoreCase ? $"UPPER({fieldName})" : fieldName;
      var clauses = new List<string>();
      for (int i = 0; i < literals.Count; i += batchSize)
      {
        var batch = literals.Skip(i).Take(batchSize).ToList();
        clauses.Add(batch.Count == 1
          ? $"{column} = {batch[0]}"
          : $"{column} IN ({string.Join(",", batch)})");
      }
      return new IdQuery(fieldName, kind, matchCase, clauses, invalid, keys);
    }

    /// <summary>
    /// Turns a typed ID into the key used to match rows and the SQL literal for the where clause.
    /// Returns false when the ID can't be a value of a field of this kind.
    /// </summary>
    public static bool TryNormalizeInput(string id, IdFieldKind kind, bool matchCase, out string key, out string literal)
    {
      key = null;
      literal = null;
      if (id == null) return false;
      var text = id.Trim();
      if (text.Length == 0) return false;

      switch (kind)
      {
        case IdFieldKind.Text:
          key = matchCase ? text : text.ToUpperInvariant();
          literal = QuoteText(key);
          return true;

        case IdFieldKind.Integer:
          if (!TryParseInteger(text, out long whole)) return false;
          key = whole.ToString(CultureInfo.InvariantCulture);
          literal = key;
          return true;

        case IdFieldKind.Real:
          if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double real)
              || double.IsNaN(real) || double.IsInfinity(real)) return false;
          key = FormatReal(real);
          literal = key;
          return true;

        case IdFieldKind.Guid:
          if (!System.Guid.TryParse(text, out var guid)) return false;
          key = FormatGuid(guid);
          literal = "'" + key + "'";
          return true;

        default:
          return false;
      }
    }

    /// <summary>The comparison key for a value read from a row, or null if it has none.</summary>
    public static string KeyForValue(object value, IdFieldKind kind, bool matchCase)
    {
      if (value == null || value is DBNull) return null;
      try
      {
        switch (kind)
        {
          case IdFieldKind.Text:
            var s = Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim();
            if (string.IsNullOrEmpty(s)) return null;
            return matchCase ? s : s.ToUpperInvariant();

          case IdFieldKind.Integer:
            if (value is string si) return TryParseInteger(si.Trim(), out long parsed) ? parsed.ToString(CultureInfo.InvariantCulture) : null;
            if (value is double || value is float || value is decimal)
            {
              double d = Convert.ToDouble(value, CultureInfo.InvariantCulture);
              if (Math.Floor(d) != d) return null;
              return ((long)d).ToString(CultureInfo.InvariantCulture);
            }
            return Convert.ToInt64(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);

          case IdFieldKind.Real:
            if (value is float f) return FormatReal(double.Parse(f.ToString("R", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture));
            return FormatReal(Convert.ToDouble(value, CultureInfo.InvariantCulture));

          case IdFieldKind.Guid:
            if (value is Guid g) return FormatGuid(g);
            return System.Guid.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), out var pg) ? FormatGuid(pg) : null;
        }
      }
      catch (FormatException) { }
      catch (InvalidCastException) { }
      catch (OverflowException) { }
      return null;
    }

    public static string QuoteText(string value) => "'" + value.Replace("'", "''") + "'";

    internal static string FormatGuid(Guid guid) => guid.ToString("B").ToUpperInvariant();

    internal static string FormatReal(double value)
    {
      // "R" round-trips; a whole number stays short ("12", not "12.0"), which every SQL dialect accepts.
      return value.ToString("R", CultureInfo.InvariantCulture);
    }

    internal static bool TryParseInteger(string text, out long value)
    {
      if (long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value))
        return true;
      // Accept "12.0" or "1e3" when it is a whole number, since IDs are often copied from spreadsheets.
      if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)
          && !double.IsNaN(d) && !double.IsInfinity(d) && Math.Floor(d) == d
          && d >= long.MinValue && d <= long.MaxValue)
      {
        value = (long)d;
        return true;
      }
      value = 0;
      return false;
    }
  }
}
