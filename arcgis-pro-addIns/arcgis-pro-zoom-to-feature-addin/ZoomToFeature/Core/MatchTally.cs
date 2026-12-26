using System;
using System.Collections.Generic;
using System.Linq;

namespace ZoomToFeature.Core
{
  /// <summary>One typed ID and the features that matched it.</summary>
  public sealed class IdMatch
  {
    public IdMatch(string id, IReadOnlyList<long> objectIds)
    {
      Id = id;
      ObjectIds = objectIds;
    }

    /// <summary>The ID as the user typed it.</summary>
    public string Id { get; }

    /// <summary>ObjectIDs of the matching features (more than one when the ID isn't unique).</summary>
    public IReadOnlyList<long> ObjectIds { get; }

    public int Count => ObjectIds.Count;
  }

  /// <summary>Groups the rows a search returned by the ID the user typed.</summary>
  public sealed class MatchTally
  {
    private MatchTally(IReadOnlyList<IdMatch> found, IReadOnlyList<string> notFound, IReadOnlyList<long> allObjectIds)
    {
      Found = found;
      NotFound = notFound;
      AllObjectIds = allObjectIds;
    }

    /// <summary>IDs that matched at least one feature, in the order typed.</summary>
    public IReadOnlyList<IdMatch> Found { get; }

    /// <summary>IDs that matched nothing, in the order typed.</summary>
    public IReadOnlyList<string> NotFound { get; }

    /// <summary>Every matching ObjectID, without repeats.</summary>
    public IReadOnlyList<long> AllObjectIds { get; }

    /// <summary>Typed IDs that matched more than one feature.</summary>
    public IEnumerable<IdMatch> Duplicates => Found.Where(m => m.Count > 1);

    /// <param name="query">The query that was run.</param>
    /// <param name="rows">ObjectID and comparison key (from <see cref="IdQuery.KeyForValue"/>) of each returned row.</param>
    public static MatchTally Create(IdQuery query, IEnumerable<(long ObjectId, string Key)> rows)
    {
      if (query == null) throw new ArgumentNullException(nameof(query));
      if (rows == null) throw new ArgumentNullException(nameof(rows));

      var byKey = new Dictionary<string, List<long>>(StringComparer.Ordinal);
      var all = new List<long>();
      var allSeen = new HashSet<long>();
      foreach (var (oid, key) in rows)
      {
        if (allSeen.Add(oid)) all.Add(oid);
        if (key == null) continue;
        if (!byKey.TryGetValue(key, out var list)) byKey[key] = list = new List<long>();
        if (!list.Contains(oid)) list.Add(oid);
      }

      var found = new List<IdMatch>();
      var notFound = new List<string>();
      foreach (var pair in query.Keys)
      {
        if (byKey.TryGetValue(pair.Key, out var oids)) found.Add(new IdMatch(pair.Value, oids));
        else notFound.Add(pair.Value);
      }
      return new MatchTally(found, notFound, all);
    }
  }
}
