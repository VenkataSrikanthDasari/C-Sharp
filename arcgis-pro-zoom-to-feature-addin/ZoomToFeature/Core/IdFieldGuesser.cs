using System;
using System.Collections.Generic;
using System.Linq;

namespace ZoomToFeature.Core
{
  /// <summary>Picks the field most likely to hold the ID a user types, so they rarely have to change it.</summary>
  public static class IdFieldGuesser
  {
    /// <summary>Names checked first, in order (case, underscores and spaces ignored).</summary>
    public static readonly IReadOnlyList<string> PreferredNames = new[]
    {
      "FACILITYID", "ASSETID", "FEATUREID", "PIPELINEID", "LINEID", "ROUTEID", "SEGMENTID",
      "VALVEID", "STATIONID", "SITEID", "EVENTID", "TAGNUMBER", "TAGID", "TAG", "UNIQUEID", "ID"
    };

    private static readonly string[] NotIdNames =
    {
      "OBJECTID", "FID", "OID", "GLOBALID", "SHAPE", "CREATEDUSER", "LASTEDITEDUSER", "CREATORID", "EDITORID"
    };

    /// <param name="fields">Field name and whether it is the ObjectID field, in layer order.</param>
    /// <returns>The chosen field name, or null if the list is empty.</returns>
    public static string Guess(IEnumerable<(string Name, bool IsObjectId)> fields)
    {
      var list = fields?.ToList() ?? new List<(string Name, bool IsObjectId)>();
      if (list.Count == 0) return null;

      var normalized = list.Select(f => (f.Name, f.IsObjectId, Key: Normalize(f.Name))).ToList();

      foreach (var preferred in PreferredNames)
      {
        var hit = normalized.FirstOrDefault(f => !f.IsObjectId && f.Key == preferred);
        if (hit.Name != null) return hit.Name;
      }

      // Then any field whose name ends in ID ("WELL_ID", "MeterId"), skipping system fields.
      var endsWithId = normalized.FirstOrDefault(f =>
        !f.IsObjectId && f.Key.EndsWith("ID", StringComparison.Ordinal) && f.Key.Length > 2
        && !NotIdNames.Contains(f.Key) && !f.Key.EndsWith("GLOBALID", StringComparison.Ordinal));
      if (endsWithId.Name != null) return endsWithId.Name;

      var oid = normalized.FirstOrDefault(f => f.IsObjectId);
      return oid.Name ?? list[0].Name;
    }

    internal static string Normalize(string name)
    {
      if (string.IsNullOrEmpty(name)) return string.Empty;
      // Joined layers qualify names ("Pipes.FACILITYID"); look at the last part.
      int dot = name.LastIndexOf('.');
      var shortName = dot >= 0 ? name.Substring(dot + 1) : name;
      return new string(shortName.Where(c => c != '_' && c != ' ').ToArray()).ToUpperInvariant();
    }
  }
}
