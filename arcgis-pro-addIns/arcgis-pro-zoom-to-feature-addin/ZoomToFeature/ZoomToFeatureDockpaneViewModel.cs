using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using ArcGIS.Core.CIM;
using ArcGIS.Core.Data;
using ArcGIS.Core.Data.Exceptions;
using ArcGIS.Core.Geometry;
using ArcGIS.Desktop.Framework;
using ArcGIS.Desktop.Framework.Contracts;
using ArcGIS.Desktop.Framework.Threading.Tasks;
using ArcGIS.Desktop.Mapping;
using ArcGIS.Desktop.Mapping.Events;
using ZoomToFeature.Core;

namespace ZoomToFeature
{
  /// <summary>A feature layer in the active map, as shown in the layer list.</summary>
  internal sealed class LayerItem
  {
    public LayerItem(FeatureLayer layer, string uri, string displayName)
    {
      Layer = layer;
      Uri = uri;
      DisplayName = displayName;
    }

    public FeatureLayer Layer { get; }
    public string Uri { get; }
    public string DisplayName { get; }
    public override string ToString() => DisplayName;
  }

  /// <summary>A field that can hold an ID (text, number, GUID or ObjectID).</summary>
  internal sealed class FieldItem
  {
    public FieldItem(string name, string alias, IdFieldKind kind, bool isObjectId)
    {
      Name = name;
      Alias = string.IsNullOrWhiteSpace(alias) ? name : alias;
      Kind = kind;
      IsObjectId = isObjectId;
    }

    public string Name { get; }
    public string Alias { get; }
    public IdFieldKind Kind { get; }
    public bool IsObjectId { get; }

    public string TypeLabel => IsObjectId ? "ObjectID" : Kind switch
    {
      IdFieldKind.Text => "text",
      IdFieldKind.Integer => "whole numbers",
      IdFieldKind.Real => "decimal numbers",
      IdFieldKind.Guid => "GUIDs",
      _ => "values"
    };

    public string DisplayName =>
      (string.Equals(Alias, Name, StringComparison.OrdinalIgnoreCase) ? Name : $"{Alias} ({Name})") + $"  [{TypeLabel}]";

    public override string ToString() => DisplayName;
  }

  /// <summary>One line in the results list: an ID that was found and its features.</summary>
  internal sealed class ResultItem
  {
    public ResultItem(IdMatch match) { Match = match; }
    public IdMatch Match { get; }
    public string Label => Match.Count == 1 ? Match.Id : $"{Match.Id}   ({Match.Count} features)";
    public override string ToString() => Label;
  }

  /// <summary>
  /// The Zoom to Feature pane: pick a feature layer and its ID field, type one or more IDs,
  /// and the pane selects, zooms to and flashes the matching features.
  /// Class name and id must match the dockPane element in Config.daml.
  /// </summary>
  internal class ZoomToFeatureDockpaneViewModel : DockPane
  {
    private const string DockPaneId = "ZoomToFeature_Dockpane";

    /// <summary>Most IDs searched at once.</summary>
    public const int MaxIds = IdListParser.DefaultMaxIds;

    /// <summary>Most features read in one search (selection, zoom and results stop there).</summary>
    public const int MaxFeatures = 10_000;

    /// <summary>Most features flashed at once, so a large result doesn't stall the view.</summary>
    public const int MaxFlash = 200;

    /// <summary>Box around the found features, as a ratio of their extent (1.25 = 25% bigger).</summary>
    public const double ExtentPadding = 1.25;

    // The ID field chosen for each layer during this ArcGIS Pro session, by layer URI.
    private readonly Dictionary<string, string> _fieldByLayer = new Dictionary<string, string>(StringComparer.Ordinal);

    protected ZoomToFeatureDockpaneViewModel()
    {
      ZoomCommand = new AsyncCommand(ZoomAsync,
        () => !IsBusy && SelectedLayer != null && SelectedField != null && !string.IsNullOrWhiteSpace(IdText));
      RefreshLayersCommand = new AsyncCommand(RefreshLayersAsync, () => !IsBusy);
      ClearCommand = new AsyncCommand(ClearAsync, () => !IsBusy);

      ActiveMapViewChangedEvent.Subscribe(OnActiveMapViewChanged);
      LayersAddedEvent.Subscribe(OnLayersChanged);
      LayersRemovedEvent.Subscribe(OnLayersChanged);
    }

    /// <summary>Opens the pane, or brings it forward if it's already open.</summary>
    internal static void Show()
    {
      DockPane pane = FrameworkApplication.DockPaneManager.Find(DockPaneId);
      pane?.Activate();
    }

    protected override async Task InitializeAsync()
    {
      await base.InitializeAsync();
      await RefreshLayersAsync();
    }

    #region Bound properties

    public ObservableCollection<LayerItem> Layers { get; } = new ObservableCollection<LayerItem>();
    public ObservableCollection<FieldItem> Fields { get; } = new ObservableCollection<FieldItem>();
    public ObservableCollection<ResultItem> Results { get; } = new ObservableCollection<ResultItem>();

    private LayerItem _selectedLayer;
    public LayerItem SelectedLayer
    {
      get => _selectedLayer;
      set
      {
        if (ReferenceEquals(_selectedLayer, value)) return;
        SetProperty(ref _selectedLayer, value, nameof(SelectedLayer));
        _ = LoadFieldsAsync(value);
      }
    }

    private FieldItem _selectedField;
    public FieldItem SelectedField
    {
      get => _selectedField;
      set
      {
        SetProperty(ref _selectedField, value, nameof(SelectedField));
        if (value != null && SelectedLayer != null) _fieldByLayer[SelectedLayer.Uri] = value.Name;
        NotifyPropertyChanged(nameof(IdHint));
      }
    }

    private string _idText = string.Empty;
    public string IdText
    {
      get => _idText;
      set => SetProperty(ref _idText, value, nameof(IdText));
    }

    /// <summary>Shown under the ID box, so the user knows how to separate IDs for this field.</summary>
    public string IdHint => SelectedField == null || SelectedField.Kind == IdFieldKind.Text
      ? "Separate IDs with commas or new lines. Enter searches, Shift+Enter adds a line."
      : "Separate IDs with commas, spaces or new lines. Enter searches, Shift+Enter adds a line.";

    private bool _matchCase;
    public bool MatchCase
    {
      get => _matchCase;
      set => SetProperty(ref _matchCase, value, nameof(MatchCase));
    }

    private bool _selectMatches = true;
    public bool SelectMatches
    {
      get => _selectMatches;
      set => SetProperty(ref _selectMatches, value, nameof(SelectMatches));
    }

    private bool _clearOtherSelections = true;
    public bool ClearOtherSelections
    {
      get => _clearOtherSelections;
      set => SetProperty(ref _clearOtherSelections, value, nameof(ClearOtherSelections));
    }

    private bool _flashMatches = true;
    public bool FlashMatches
    {
      get => _flashMatches;
      set => SetProperty(ref _flashMatches, value, nameof(FlashMatches));
    }

    private string _pointScaleText = "1:1,200";
    /// <summary>Scale used when the result is a single point, and the closest the pane zooms in 2D.</summary>
    public string PointScaleText
    {
      get => _pointScaleText;
      set => SetProperty(ref _pointScaleText, value, nameof(PointScaleText));
    }

    private ResultItem _selectedResult;
    /// <summary>Picking a found ID in the list zooms to and flashes just its features.</summary>
    public ResultItem SelectedResult
    {
      get => _selectedResult;
      set
      {
        if (ReferenceEquals(_selectedResult, value)) return;
        SetProperty(ref _selectedResult, value, nameof(SelectedResult));
        if (value != null && !_fillingResults) _ = ZoomToResultAsync(value);
      }
    }

    private string _statusText = "Pick a layer and its ID field, type an ID, then press Zoom.";
    public string StatusText
    {
      get => _statusText;
      set => SetProperty(ref _statusText, value, nameof(StatusText));
    }

    private bool _statusIsError;
    public bool StatusIsError
    {
      get => _statusIsError;
      set => SetProperty(ref _statusIsError, value, nameof(StatusIsError));
    }

    private string _notFoundText = string.Empty;
    public string NotFoundText
    {
      get => _notFoundText;
      set { SetProperty(ref _notFoundText, value, nameof(NotFoundText)); NotifyPropertyChanged(nameof(HasNotFound)); }
    }
    public bool HasNotFound => !string.IsNullOrEmpty(NotFoundText);

    public bool HasResults => Results.Count > 0;

    private bool _isBusy;
    public bool IsBusy
    {
      get => _isBusy;
      set
      {
        SetProperty(ref _isBusy, value, nameof(IsBusy));
        CommandManager.InvalidateRequerySuggested();
      }
    }

    public ICommand ZoomCommand { get; }
    public ICommand RefreshLayersCommand { get; }
    public ICommand ClearCommand { get; }

    #endregion

    #region Layers and fields

    private void OnActiveMapViewChanged(ActiveMapViewChangedEventArgs args)
    {
      // When a layout or table becomes active there is no map view; keep the list as it is.
      if (args.IncomingView == null) return;
      OnUiThread(() => _ = RefreshLayersAsync());
    }

    private void OnLayersChanged(LayerEventsArgs args) => OnUiThread(() => _ = RefreshLayersAsync());

    private static void OnUiThread(Action action)
    {
      var dispatcher = System.Windows.Application.Current?.Dispatcher;
      if (dispatcher == null || dispatcher.CheckAccess()) action();
      else dispatcher.BeginInvoke(action);
    }

    private async Task RefreshLayersAsync()
    {
      var mapView = MapView.Active;
      if (mapView?.Map == null)
      {
        if (Layers.Count == 0) SetStatus("Open a map view, then press Refresh to list its feature layers.", false);
        return;
      }

      var map = mapView.Map;
      List<LayerItem> items;
      string contentsSelectionUri;
      try
      {
        (items, contentsSelectionUri) = await QueuedTask.Run(() =>
        {
          var list = map.GetLayersAsFlattenedList()
                        .OfType<FeatureLayer>()
                        .Select(l => new LayerItem(l, l.URI, DisplayNameFor(l)))
                        .ToList();
          var picked = mapView.GetSelectedLayers().OfType<FeatureLayer>().FirstOrDefault()?.URI;
          return (list, picked);
        });
      }
      catch (Exception ex)
      {
        SetStatus("Couldn't read the map's layers: " + ex.Message, true);
        return;
      }

      var previousUri = SelectedLayer?.Uri;
      Layers.Clear();
      foreach (var item in items) Layers.Add(item);

      SelectedLayer =
        Layers.FirstOrDefault(l => l.Uri == previousUri) ??
        Layers.FirstOrDefault(l => l.Uri == contentsSelectionUri) ??
        Layers.FirstOrDefault();

      if (Layers.Count == 0) SetStatus($"The map {map.Name} has no feature layers.", true);
      else if (StatusIsError) SetStatus("Pick a layer and its ID field, type an ID, then press Zoom.", false);
    }

    /// <summary>"Group / Sub group / Layer", so two layers with the same name can be told apart.</summary>
    private static string DisplayNameFor(Layer layer)
    {
      var parts = new List<string> { layer.Name };
      ILayerContainer parent = layer.Parent;
      while (parent is Layer parentLayer)
      {
        parts.Insert(0, parentLayer.Name);
        parent = parentLayer.Parent;
      }
      return string.Join(" / ", parts);
    }

    private async Task LoadFieldsAsync(LayerItem item)
    {
      Fields.Clear();
      SelectedField = null;
      if (item == null) return;

      List<FieldItem> fields;
      try
      {
        fields = await QueuedTask.Run(() =>
          item.Layer.GetFieldDescriptions()
                    .Select(ToFieldItem)
                    .Where(f => f != null)
                    .ToList());
      }
      catch (Exception ex)
      {
        SetStatus($"Couldn't read the fields of {item.DisplayName}: {ex.Message}", true);
        return;
      }

      if (!ReferenceEquals(SelectedLayer, item)) return;   // the user picked another layer meanwhile
      foreach (var f in fields) Fields.Add(f);

      string remembered = _fieldByLayer.TryGetValue(item.Uri, out var name) ? name : null;
      string guess = remembered ?? IdFieldGuesser.Guess(fields.Select(f => (f.Name, f.IsObjectId)));
      SelectedField = Fields.FirstOrDefault(f => f.Name == guess) ?? Fields.FirstOrDefault();

      if (Fields.Count == 0)
        SetStatus($"{item.DisplayName} has no text, number or GUID fields to search.", true);
    }

    private static FieldItem ToFieldItem(FieldDescription fd)
    {
      IdFieldKind kind;
      switch (fd.Type)
      {
        case FieldType.String:
          kind = IdFieldKind.Text; break;
        case FieldType.SmallInteger:
        case FieldType.Integer:
        case FieldType.BigInteger:
        case FieldType.OID:
          kind = IdFieldKind.Integer; break;
        case FieldType.Single:
        case FieldType.Double:
          kind = IdFieldKind.Real; break;
        case FieldType.GUID:
        case FieldType.GlobalID:
          kind = IdFieldKind.Guid; break;
        default:
          return null;   // dates, shape, blobs and rasters can't hold an ID
      }
      return new FieldItem(fd.Name, fd.Alias, kind, fd.Type == FieldType.OID);
    }

    #endregion

    #region Zoom

    private sealed class SearchResult
    {
      public List<(long ObjectId, string Key)> Rows { get; } = new List<(long ObjectId, string Key)>();
      public Envelope Extent { get; set; }
      public bool Truncated { get; set; }
    }

    private async Task ZoomAsync()
    {
      var layerItem = SelectedLayer;
      var field = SelectedField;
      if (layerItem == null || field == null)
      {
        SetStatus("Pick a layer and an ID field first.", true);
        return;
      }

      var mapView = MapView.Active;
      if (mapView?.Map == null)
      {
        SetStatus("Click into the map view that holds this layer, then try again.", true);
        return;
      }

      if (!ScaleText.TryParse(PointScaleText, out double pointScale))
      {
        SetStatus("The point zoom scale should be a number such as 1:1,200.", true);
        return;
      }

      var ids = IdListParser.Parse(IdText, field.Kind, MaxIds);
      if (ids.Ids.Count == 0)
      {
        SetStatus("Type at least one ID.", true);
        return;
      }

      var query = IdQueryBuilder.Build(field.Name, field.Kind, ids.Ids, MatchCase);
      if (query.WhereClauses.Count == 0)
      {
        SetStatus($"{field.Name} holds {field.TypeLabel}, and none of these fit: {IdListParser.Summarize(query.InvalidIds)}.", true);
        return;
      }

      bool select = SelectMatches, clearOthers = ClearOtherSelections, flash = FlashMatches;
      ClearResults();
      IsBusy = true;
      SetStatus($"Searching {layerItem.DisplayName}…", false);

      try
      {
        var (tally, truncated) = await QueuedTask.Run(() =>
        {
          var layer = layerItem.Layer;
          if (layer.Map == null || layer.Map.URI != mapView.Map.URI)
            throw new InvalidOperationException("The active map doesn't hold this layer. Click into the map that holds it, or press Refresh.");

          var search = SearchFeatures(layer, field, query, mapView.Map.SpatialReference);
          var result = MatchTally.Create(query, search.Rows);
          if (result.AllObjectIds.Count > 0)
          {
            if (select) SelectFeatures(mapView, layer, result.AllObjectIds, clearOthers);
            ZoomToExtent(mapView, search.Extent, pointScale);
            if (flash) FlashFeatures(mapView, layer, result.AllObjectIds);
          }
          return (result, search.Truncated);
        });

        ShowOutcome(layerItem, field, ids, query, tally, truncated, select);
      }
      catch (Exception ex)
      {
        SetStatus(DescribeError(ex, field), true);
      }
      finally
      {
        IsBusy = false;
      }
    }

    private void ShowOutcome(LayerItem layerItem, FieldItem field, IdList ids, IdQuery query,
                             MatchTally tally, bool truncated, bool selected)
    {
      _fillingResults = true;
      try
      {
        foreach (var match in tally.Found) Results.Add(new ResultItem(match));
      }
      finally { _fillingResults = false; }
      NotifyPropertyChanged(nameof(HasResults));

      var notes = new List<string>();
      if (tally.NotFound.Count > 0) notes.Add("Not found: " + IdListParser.Summarize(tally.NotFound, 20) + ".");
      if (query.InvalidIds.Count > 0)
        notes.Add($"Skipped because {field.Name} holds {field.TypeLabel}: {IdListParser.Summarize(query.InvalidIds, 20)}.");
      NotFoundText = string.Join(Environment.NewLine, notes);

      if (tally.Found.Count == 0)
      {
        var hint = field.Kind == IdFieldKind.Text && MatchCase ? " Try again with Match case off." : string.Empty;
        SetStatus($"No feature in {layerItem.DisplayName} has {field.Name} = {IdListParser.Summarize(query.Keys.Select(k => k.Value), 5)}.{hint}", true);
        return;
      }

      int typed = query.Keys.Count;
      int features = tally.AllObjectIds.Count;
      string text = typed == 1
        ? $"Found {Plural(features, "feature")}"
        : $"Found {tally.Found.Count} of {typed} IDs ({Plural(features, "feature")})";
      text += selected ? ", selected and zoomed to." : ", zoomed to.";

      int repeated = tally.Duplicates.Count();
      if (repeated > 0)
        text += repeated == 1 && typed == 1
          ? " This ID isn't unique, so every match is shown."
          : $" {Plural(repeated, "ID")} matched more than one feature; pick one in the list to zoom to it.";
      if (truncated) text += $" Stopped at {MaxFeatures:N0} features.";
      if (ids.Truncated) text += $" Only the first {MaxIds:N0} IDs were searched.";
      SetStatus(text, false);
    }

    private static string Plural(int n, string word) =>
      n.ToString("N0", CultureInfo.CurrentCulture) + " " + word + (n == 1 ? string.Empty : "s");

    private static string DescribeError(Exception ex, FieldItem field)
    {
      var message = ex is InvalidOperationException ? ex.Message : "The search didn't run: " + ex.Message;
      if (ex is GeodatabaseException && field.Kind == IdFieldKind.Text)
        message += " If the data source doesn't support UPPER(), turn on Match case and try again.";
      return message;
    }

    // Runs on the MCT.
    private static SearchResult SearchFeatures(FeatureLayer layer, FieldItem field, IdQuery query, SpatialReference outSr)
    {
      var result = new SearchResult();
      foreach (var where in query.WhereClauses)
      {
        // Layer-level Search honors the layer's definition query, so hidden features aren't returned.
        var filter = new QueryFilter { WhereClause = where, OutputSpatialReference = outSr };
        using (RowCursor cursor = layer.Search(filter))
        {
          while (cursor.MoveNext())
          {
            using (Row row = cursor.Current)
            {
              if (result.Rows.Count >= MaxFeatures) { result.Truncated = true; break; }
              result.Rows.Add((row.GetObjectID(), query.KeyForValue(row[field.Name])));
              if (row is Feature feature) result.Extent = Union(result.Extent, feature.GetShape());
            }
          }
        }
        if (result.Truncated) break;
      }
      return result;
    }

    // Runs on the MCT.
    private static Envelope ExtentOf(FeatureLayer layer, IReadOnlyList<long> objectIds, SpatialReference outSr)
    {
      Envelope extent = null;
      var filter = new QueryFilter { ObjectIDs = objectIds.ToList(), OutputSpatialReference = outSr };
      using (RowCursor cursor = layer.Search(filter))
      {
        while (cursor.MoveNext())
        {
          using (Row row = cursor.Current)
          {
            if (row is Feature feature) extent = Union(extent, feature.GetShape());
          }
        }
      }
      return extent;
    }

    private static Envelope Union(Envelope extent, Geometry shape)
    {
      if (shape == null || shape.IsEmpty) return extent;
      var e = shape.Extent;
      return extent == null ? e : extent.Union(e);
    }

    // Runs on the MCT.
    private static void SelectFeatures(MapView mapView, FeatureLayer layer, IReadOnlyList<long> objectIds, bool clearOthers)
    {
      var oids = objectIds.ToList();
      if (clearOthers)
      {
        var set = SelectionSet.FromDictionary(new Dictionary<MapMember, List<long>> { { layer, oids } });
        mapView.Map.SetSelection(set, SelectionCombinationMethod.New);
      }
      else
      {
        // Replace this layer's selection and leave other layers' selections alone.
        using (layer.Select(new QueryFilter { ObjectIDs = oids }, SelectionCombinationMethod.New)) { }
      }
    }

    // Runs on the MCT. Zooms without animation so the flash lands on the final view.
    private static void ZoomToExtent(MapView mapView, Envelope extent, double pointScale)
    {
      if (extent == null || extent.IsEmpty) return;
      bool is2D = mapView.ViewingMode == MapViewingMode.Map;

      if (extent.Width <= 0 && extent.Height <= 0)
      {
        // A single point, or several points at the same spot.
        var center = extent.Center;
        if (is2D)
        {
          var camera = mapView.Camera;
          camera.X = center.X;
          camera.Y = center.Y;
          camera.Scale = pointScale;
          mapView.ZoomTo(camera, TimeSpan.Zero);
        }
        else
        {
          mapView.PanTo(center, TimeSpan.Zero);
        }
        return;
      }

      var padded = GeometryEngine.Instance.Expand(extent, ExtentPadding, ExtentPadding, true) as Envelope ?? extent;
      mapView.ZoomTo(padded, TimeSpan.Zero);

      if (is2D)
      {
        // Don't zoom closer than the point scale on a very short line or a tiny polygon.
        var camera = mapView.Camera;
        if (camera.Scale < pointScale)
        {
          camera.Scale = pointScale;
          mapView.ZoomTo(camera, TimeSpan.Zero);
        }
      }
    }

    // Runs on the MCT.
    private static void FlashFeatures(MapView mapView, FeatureLayer layer, IReadOnlyList<long> objectIds)
    {
      var oids = objectIds.Take(MaxFlash).ToList();
      if (oids.Count == 0) return;
      mapView.FlashFeature(SelectionSet.FromDictionary(new Dictionary<MapMember, List<long>> { { layer, oids } }));
    }

    private bool _fillingResults;

    private async Task ZoomToResultAsync(ResultItem item)
    {
      var layerItem = SelectedLayer;
      var mapView = MapView.Active;
      if (layerItem == null || mapView?.Map == null || IsBusy) return;
      if (!ScaleText.TryParse(PointScaleText, out double pointScale)) pointScale = 1200;
      bool flash = FlashMatches;

      try
      {
        await QueuedTask.Run(() =>
        {
          var layer = layerItem.Layer;
          if (layer.Map == null || layer.Map.URI != mapView.Map.URI) return;
          var extent = ExtentOf(layer, item.Match.ObjectIds, mapView.Map.SpatialReference);
          ZoomToExtent(mapView, extent, pointScale);
          if (flash) FlashFeatures(mapView, layer, item.Match.ObjectIds);
        });
      }
      catch (Exception ex)
      {
        SetStatus("Couldn't zoom to " + item.Match.Id + ": " + ex.Message, true);
      }
    }

    private async Task ClearAsync()
    {
      IdText = string.Empty;
      ClearResults();
      SetStatus("Pick a layer and its ID field, type an ID, then press Zoom.", false);

      var layerItem = SelectedLayer;
      if (layerItem == null || !SelectMatches) return;
      try
      {
        await QueuedTask.Run(() => layerItem.Layer.ClearSelection());
      }
      catch (Exception ex)
      {
        SetStatus("Couldn't clear the selection: " + ex.Message, true);
      }
    }

    private void ClearResults()
    {
      _fillingResults = true;
      try
      {
        SelectedResult = null;
        Results.Clear();
      }
      finally { _fillingResults = false; }
      NotFoundText = string.Empty;
      NotifyPropertyChanged(nameof(HasResults));
    }

    private void SetStatus(string text, bool isError)
    {
      StatusText = text;
      StatusIsError = isError;
    }

    #endregion
  }
}
