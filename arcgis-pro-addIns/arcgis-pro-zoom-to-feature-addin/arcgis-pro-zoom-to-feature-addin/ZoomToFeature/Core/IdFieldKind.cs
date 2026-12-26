namespace ZoomToFeature.Core
{
  /// <summary>
  /// How an ID field's values are written in a where clause and compared.
  /// Kept free of ArcGIS types so the logic can be unit tested without ArcGIS Pro.
  /// </summary>
  public enum IdFieldKind
  {
    /// <summary>Text field: values are quoted, optionally compared without case.</summary>
    Text,
    /// <summary>Short, long, big integer or ObjectID field.</summary>
    Integer,
    /// <summary>Float or double field.</summary>
    Real,
    /// <summary>GUID or GlobalID field: values are written as '{XXXXXXXX-...}'.</summary>
    Guid
  }
}
