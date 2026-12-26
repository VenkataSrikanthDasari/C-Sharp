using System;
using System.Collections.Generic;
using System.Linq;

namespace ZoomToFeature.Core
{
  /// <summary>Result of splitting the text the user typed or pasted into IDs.</summary>
  public sealed class IdList
  {
    public IdList(IReadOnlyList<string> ids, int duplicatesRemoved, int totalFound)
    {
      Ids = ids;
      DuplicatesRemoved = duplicatesRemoved;
      TotalFound = totalFound;
    }

    /// <summary>Distinct IDs in the order they were typed (capped at the limit).</summary>
    public IReadOnlyList<string> Ids { get; }

    /// <summary>How many repeated IDs were dropped.</summary>
    public int DuplicatesRemoved { get; }

    /// <summary>How many distinct IDs were typed before the limit was applied.</summary>
    public int TotalFound { get; }

    /// <summary>True when more distinct IDs were typed than the limit allows.</summary>
    public bool Truncated => TotalFound > Ids.Count;
  }

  /// <summary>
  /// Splits typed or pasted text into IDs.
  /// Commas, semicolons, tabs and line breaks always separate IDs, so a column pasted from
  /// Excel works. For number and GUID fields, spaces separate IDs too ("101 102 103"),
  /// because those values can never contain a space. For text fields, spaces inside an ID
  /// are kept ("MP 12.5") and only the ends are trimmed.
  /// Surrounding quotes are removed ('A-100' or "A-100" becomes A-100).
  /// </summary>
  public static class IdListParser
  {
    public const int DefaultMaxIds = 1000;

    private static readonly char[] AlwaysSeparators = { ',', ';', '\t', '\r', '\n' };
    private static readonly char[] NumberSeparators = { ',', ';', '\t', '\r', '\n', ' ' };

    public static IdList Parse(string text, IdFieldKind kind, int maxIds = DefaultMaxIds)
    {
      if (maxIds < 1) throw new ArgumentOutOfRangeException(nameof(maxIds));
      if (string.IsNullOrWhiteSpace(text))
        return new IdList(Array.Empty<string>(), 0, 0);

      var separators = kind == IdFieldKind.Text ? AlwaysSeparators : NumberSeparators;
      var seen = new HashSet<string>(StringComparer.Ordinal);
      var ids = new List<string>();
      int duplicates = 0;
      int distinct = 0;

      foreach (var raw in text.Split(separators, StringSplitOptions.RemoveEmptyEntries))
      {
        var token = Unquote(raw.Trim());
        if (token.Length == 0) continue;
        if (!seen.Add(token)) { duplicates++; continue; }
        distinct++;
        if (ids.Count < maxIds) ids.Add(token);
      }
      return new IdList(ids, duplicates, distinct);
    }

    internal static string Unquote(string token)
    {
      if (token.Length >= 2)
      {
        char first = token[0], last = token[token.Length - 1];
        if ((first == '\'' && last == '\'') || (first == '"' && last == '"'))
          return token.Substring(1, token.Length - 2).Trim();
      }
      return token;
    }

    /// <summary>Short text for a status line, such as "101, 102, 103 and 4 more".</summary>
    public static string Summarize(IEnumerable<string> ids, int show = 10)
    {
      var list = ids.ToList();
      if (list.Count <= show) return string.Join(", ", list);
      return string.Join(", ", list.Take(show)) + $" and {list.Count - show} more";
    }
  }
}
