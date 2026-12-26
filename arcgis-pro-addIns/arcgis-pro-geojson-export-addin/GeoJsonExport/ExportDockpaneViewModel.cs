using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using ArcGIS.Core.CIM;
using ArcGIS.Desktop.Core;
using ArcGIS.Desktop.Framework;
using ArcGIS.Desktop.Framework.Contracts;
using ArcGIS.Desktop.Framework.Threading.Tasks;
using ArcGIS.Desktop.Mapping;
using ArcGIS.Desktop.Mapping.Events;
using GeoJsonExport.Core;
using MessageBox = ArcGIS.Desktop.Framework.Dialogs.MessageBox;

namespace GeoJsonExport
{
  /// <summary>A point, multipoint, line or polygon layer in the active map, as shown in the layer list.</summary>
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

  /// <summary>One field in the field list, with its tick box.</summary>
  internal sealed class FieldItem : INotifyPropertyChanged
  {
    public FieldItem(FieldInfo info, bool isVisible)
    {
      Info = info;
      IsVisible = isVisible;
      _isChecked = info.IsExportable && isVisible;
    }

    public FieldInfo Info { get; }
    public string Name => Info.Name;
    public bool IsVisible { get; }

    public string DisplayName
    {
      get
      {
        string alias = Info.Alias;
        string text = string.IsNullOrWhiteSpace(alias) || string.Equals(alias, Info.Name, StringComparison.OrdinalIgnoreCase)
          ? Info.Name
          : $"{alias} ({Info.Name})";
        return IsVisible ? text : text + "  [hidden in layer]";
      }
    }

    private bool _isChecked;
    public bool IsChecked
    {
      get => _isChecked;
      set
      {
        if (_isChecked == value) return;
        _isChecked = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChecked)));
      }
    }

    public event PropertyChangedEventHandler PropertyChanged;
  }

  /// <summary>
  /// The Export to GeoJSON pane: pick a layer, selected or all features, the fields and options,
  /// and where to save. Class name and id must match the dockPane element in Config.daml.
  /// </summary>
  internal class ExportDockpaneViewModel : DockPane
  {
    private const string DockPaneId = "GeoJsonExport_Dockpane";
    private const string ReadyText = "Pick a layer and where to save, then press Export.";

    private CancellationTokenSource _cancel;
    private bool _scopeChosenByUser;
    private string _autoFileName;
    private string _overwriteConfirmedFor;
    private int _loadVersion;

    protected ExportDockpaneViewModel()
    {
      RefreshLayersCommand = new AsyncCommand(RefreshLayersAsync, () => !IsBusy);
      CheckAllFieldsCommand = new AsyncCommand(() => { SetAllFields(true); return Task.CompletedTask; }, () => !IsBusy && Fields.Count > 0);
      CheckNoFieldsCommand = new AsyncCommand(() => { SetAllFields(false); return Task.CompletedTask; }, () => !IsBusy && Fields.Count > 0);
      BrowseCommand = new AsyncCommand(() => { Browse(); return Task.CompletedTask; }, () => !IsBusy);
      ExportCommand = new AsyncCommand(ExportAsync, () => !IsBusy && SelectedLayer != null && !string.IsNullOrWhiteSpace(OutputPath));
      CancelCommand = new AsyncCommand(() => { _cancel?.Cancel(); return Task.CompletedTask; }, () => IsBusy);
      OpenFolderCommand = new AsyncCommand(() => { OpenFolder(); return Task.CompletedTask; }, () => HasLastOutput);

      ActiveMapViewChangedEvent.Subscribe(OnActiveMapViewChanged);
      LayersAddedEvent.Subscribe(OnLayersChanged);
      LayersRemovedEvent.Subscribe(OnLayersChanged);
      MapSelectionChangedEvent.Subscribe(OnMapSelectionChanged);
    }

    /// <summary>Opens the pane, or brings it forward if it's already open.</summary>
    internal static void Show()
    {
      DockPane pane = FrameworkApplication.DockPaneManager.Find(DockPaneId);
      pane?.Activate();
    }

    /// <summary>Opens the pane with the layer that's selected in Contents.</summary>
    internal static void ShowForContentsSelection()
    {
      var pane = FrameworkApplication.DockPaneManager.Find(DockPaneId) as ExportDockpaneViewModel;
      if (pane == null) return;
      pane.Activate();
      _ = pane.PickContentsLayerAsync();
    }

    protected override async Task InitializeAsync()
    {
      await base.InitializeAsync();
      await RefreshLayersAsync();
    }

    #region Bound properties

    public ObservableCollection<LayerItem> Layers { get; } = new ObservableCollection<LayerItem>();
    public ObservableCollection<FieldItem> Fields { get; } = new ObservableCollection<FieldItem>();

    private LayerItem _selectedLayer;
    public LayerItem SelectedLayer
    {
      get => _selectedLayer;
      set
      {
        if (ReferenceEquals(_selectedLayer, value)) return;
        SetProperty(ref _selectedLayer, value, nameof(SelectedLayer));
        _scopeChosenByUser = false;
        _ = LoadLayerAsync(value);
      }
    }

    private long _selectedCount;
    public long SelectedCount
    {
      get => _selectedCount;
      set
      {
        SetProperty(ref _selectedCount, value, nameof(SelectedCount));
        NotifyPropertyChanged(nameof(SelectedLabel));
        NotifyPropertyChanged(nameof(HasSelection));
      }
    }

    private long _totalCount = -1;
    public long TotalCount
    {
      get => _totalCount;
      set
      {
        SetProperty(ref _totalCount, value, nameof(TotalCount));
        NotifyPropertyChanged(nameof(AllLabel));
      }
    }

    public bool HasSelection => SelectedCount > 0;
    public string SelectedLabel => $"Selected features ({SelectedCount.ToString("N0", CultureInfo.CurrentCulture)})";
    public string AllLabel => TotalCount >= 0
      ? $"All features ({TotalCount.ToString("N0", CultureInfo.CurrentCulture)})"
      : "All features";

    private bool _exportSelectedOnly;
    /// <summary>Bound to the "Selected features" option; <see cref="ExportAll"/> is its pair.</summary>
    public bool ExportSelectedOnly
    {
      get => _exportSelectedOnly;
      set
      {
        if (_exportSelectedOnly == value) return;
        _exportSelectedOnly = value;
        _scopeChosenByUser = true;
        NotifyPropertyChanged(nameof(ExportSelectedOnly));
        NotifyPropertyChanged(nameof(ExportAll));
      }
    }

    public bool ExportAll
    {
      get => !_exportSelectedOnly;
      set => ExportSelectedOnly = !value;
    }

    private bool _useAliases;
    public bool UseAliases { get => _useAliases; set => SetProperty(ref _useAliases, value, nameof(UseAliases)); }

    private bool _decodeDomains;
    public bool DecodeDomains { get => _decodeDomains; set => SetProperty(ref _decodeDomains, value, nameof(DecodeDomains)); }

    private bool _writeIds = true;
    public bool WriteIds { get => _writeIds; set => SetProperty(ref _writeIds, value, nameof(WriteIds)); }

    private bool _keepZ = true;
    public bool KeepZ { get => _keepZ; set => SetProperty(ref _keepZ, value, nameof(KeepZ)); }

    private bool _datesAsEpoch;
    public bool DatesAsEpoch { get => _datesAsEpoch; set => SetProperty(ref _datesAsEpoch, value, nameof(DatesAsEpoch)); }

    private bool _keepLayerCrs;
    /// <summary>Writes the layer's own coordinates instead of WGS84. Not standard GeoJSON, so off by default.</summary>
    public bool KeepLayerCrs
    {
      get => _keepLayerCrs;
      set
      {
        if (_keepLayerCrs == value) return;
        SetProperty(ref _keepLayerCrs, value, nameof(KeepLayerCrs));
        _ = UpdateDefaultPrecisionAsync();
      }
    }

    private string _decimalPlacesText = "6";
    public string DecimalPlacesText
    {
      get => _decimalPlacesText;
      set => SetProperty(ref _decimalPlacesText, value, nameof(DecimalPlacesText));
    }

    private string _outputPath = string.Empty;
    public string OutputPath
    {
      get => _outputPath;
      set => SetProperty(ref _outputPath, value, nameof(OutputPath));
    }

    private string _statusText = ReadyText;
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

    private bool _isBusy;
    public bool IsBusy
    {
      get => _isBusy;
      set
      {
        SetProperty(ref _isBusy, value, nameof(IsBusy));
        NotifyPropertyChanged(nameof(IsIdle));
        CommandManager.InvalidateRequerySuggested();
      }
    }

    public bool IsIdle => !IsBusy;

    private double _progressValue;
    public double ProgressValue { get => _progressValue; set => SetProperty(ref _progressValue, value, nameof(ProgressValue)); }

    private double _progressMaximum = 1;
    public double ProgressMaximum { get => _progressMaximum; set => SetProperty(ref _progressMaximum, value, nameof(ProgressMaximum)); }

    private bool _progressIsIndeterminate;
    public bool ProgressIsIndeterminate
    {
      get => _progressIsIndeterminate;
      set => SetProperty(ref _progressIsIndeterminate, value, nameof(ProgressIsIndeterminate));
    }

    private string _lastOutputPath;
    public string LastOutputPath
    {
      get => _lastOutputPath;
      set
      {
        SetProperty(ref _lastOutputPath, value, nameof(LastOutputPath));
        NotifyPropertyChanged(nameof(HasLastOutput));
      }
    }

    public bool HasLastOutput => !string.IsNullOrEmpty(LastOutputPath) && File.Exists(LastOutputPath);

    public ICommand RefreshLayersCommand { get; }
    public ICommand CheckAllFieldsCommand { get; }
    public ICommand CheckNoFieldsCommand { get; }
    public ICommand BrowseCommand { get; }
    public ICommand ExportCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand OpenFolderCommand { get; }

    #endregion

    #region Layers, fields and counts

    private void OnActiveMapViewChanged(ActiveMapViewChangedEventArgs args)
    {
      // When a layout or table becomes active there is no map view; keep the list as it is.
      if (args.IncomingView == null) return;
      OnUiThread(() => _ = RefreshLayersAsync());
    }

    private void OnLayersChanged(LayerEventsArgs args) => OnUiThread(() => _ = RefreshLayersAsync());

    private void OnMapSelectionChanged(MapSelectionChangedEventArgs args)
    {
      if (IsBusy) return;
      OnUiThread(() => _ = RefreshCountsAsync());
    }

    private static void OnUiThread(Action action)
    {
      var dispatcher = Application.Current?.Dispatcher;
      if (dispatcher == null || dispatcher.CheckAccess()) action();
      else dispatcher.BeginInvoke(action);
    }

    private static bool IsExportableShape(FeatureLayer layer)
    {
      switch (layer.ShapeType)
      {
        case esriGeometryType.esriGeometryPoint:
        case esriGeometryType.esriGeometryMultipoint:
        case esriGeometryType.esriGeometryPolyline:
        case esriGeometryType.esriGeometryPolygon:
          return true;
        default:
          return false; // multipatch and anything else GeoJSON can't hold
      }
    }

    private async Task RefreshLayersAsync()
    {
      var mapView = MapView.Active;
      if (mapView?.Map == null)
      {
        if (Layers.Count == 0) SetStatus("Open a map view, then press Refresh to list its layers.", false);
        return;
      }

      var map = mapView.Map;
      List<LayerItem> items;
      string contentsUri;
      try
      {
        (items, contentsUri) = await QueuedTask.Run(() =>
        {
          var list = map.GetLayersAsFlattenedList()
                        .OfType<FeatureLayer>()
                        .Where(IsExportableShape)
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
        Layers.FirstOrDefault(l => l.Uri == contentsUri) ??
        Layers.FirstOrDefault();

      if (Layers.Count == 0) SetStatus($"The map {map.Name} has no point, line or polygon layers.", true);
      else if (StatusIsError) SetStatus(ReadyText, false);
    }

    /// <summary>Picks the layer that's selected in Contents (used by the right-click menu button).</summary>
    private async Task PickContentsLayerAsync()
    {
      var mapView = MapView.Active;
      if (mapView == null) return;
      string uri;
      try
      {
        uri = await QueuedTask.Run(() => mapView.GetSelectedLayers().OfType<FeatureLayer>().FirstOrDefault()?.URI);
      }
      catch (Exception)
      {
        return;
      }
      if (uri == null) return;
      if (Layers.All(l => l.Uri != uri)) await RefreshLayersAsync();
      var item = Layers.FirstOrDefault(l => l.Uri == uri);
      if (item != null) SelectedLayer = item;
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

    private async Task LoadLayerAsync(LayerItem item)
    {
      int version = ++_loadVersion;
      Fields.Clear();
      if (item == null) return;

      List<(FieldInfo Info, bool IsVisible)> fields;
      long selected, total;
      bool geographic;
      try
      {
        (fields, selected, total, geographic) = await QueuedTask.Run(() => (
          GeoJsonExporter.ReadFields(item.Layer),
          GeoJsonExporter.SelectedCount(item.Layer),
          GeoJsonExporter.TotalCount(item.Layer),
          GeoJsonExporter.IsGeographic(item.Layer)));
      }
      catch (Exception ex)
      {
        if (version == _loadVersion) SetStatus($"Couldn't read {item.Layer.Name}: {ex.Message}", true);
        return;
      }
      if (version != _loadVersion) return; // another layer was picked meanwhile

      foreach (var f in fields.Where(f => f.Info.IsExportable)) Fields.Add(new FieldItem(f.Info, f.IsVisible));
      SelectedCount = selected;
      TotalCount = total;
      SetScope(selected > 0);
      _scopeChosenByUser = false;
      DecimalPlacesText = CoordinateDefaults.Precision(!KeepLayerCrs || geographic).ToString(CultureInfo.InvariantCulture);
      SuggestOutputPath(item.Layer.Name);
      if (StatusIsError) SetStatus(ReadyText, false);
      CommandManager.InvalidateRequerySuggested();
    }

    private async Task RefreshCountsAsync()
    {
      var item = SelectedLayer;
      if (item == null) return;
      long selected, total;
      try
      {
        (selected, total) = await QueuedTask.Run(() => (GeoJsonExporter.SelectedCount(item.Layer), GeoJsonExporter.TotalCount(item.Layer)));
      }
      catch (Exception)
      {
        return;
      }
      if (!ReferenceEquals(item, SelectedLayer)) return;
      SelectedCount = selected;
      TotalCount = total;
      // Follow the selection until the user picks an option: features selected means "Selected features".
      if (!_scopeChosenByUser || (selected == 0 && ExportSelectedOnly)) SetScope(selected > 0);
    }

    private void SetScope(bool selectedOnly)
    {
      bool chosen = _scopeChosenByUser;
      ExportSelectedOnly = selectedOnly;
      _scopeChosenByUser = chosen;
    }

    private async Task UpdateDefaultPrecisionAsync()
    {
      var item = SelectedLayer;
      if (item == null) return;
      bool geographic;
      try
      {
        geographic = await QueuedTask.Run(() => GeoJsonExporter.IsGeographic(item.Layer));
      }
      catch (Exception)
      {
        return;
      }
      DecimalPlacesText = CoordinateDefaults.Precision(!KeepLayerCrs || geographic).ToString(CultureInfo.InvariantCulture);
    }

    private void SetAllFields(bool isChecked)
    {
      foreach (var f in Fields) f.IsChecked = isChecked;
    }

    /// <summary>
    /// Suggests "{layer}_{date}.geojson" in the project's home folder, or in the folder already in the box.
    /// A file name the user typed or browsed to is left alone.
    /// </summary>
    private void SuggestOutputPath(string layerName)
    {
      string current = OutputPath?.Trim() ?? string.Empty;
      bool userNamed = current.Length > 0 && !string.Equals(Path.GetFileName(current), _autoFileName, StringComparison.OrdinalIgnoreCase);
      if (userNamed) return;

      string folder = current.Length > 0 ? Path.GetDirectoryName(current) : null;
      if (string.IsNullOrEmpty(folder))
      {
        try { folder = Project.Current?.HomeFolderPath; } catch (Exception) { folder = null; }
      }
      if (string.IsNullOrEmpty(folder)) folder = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

      _autoFileName = ExportPaths.DefaultFileName(layerName, DateTime.Today);
      OutputPath = Path.Combine(folder, _autoFileName);
    }

    #endregion

    #region Browse, export, open folder

    private void Browse()
    {
      string current = ExportPaths.WithGeoJsonExtension(OutputPath);
      var dialog = new Microsoft.Win32.SaveFileDialog
      {
        Title = "Save GeoJSON",
        Filter = "GeoJSON (*.geojson)|*.geojson|JSON (*.json)|*.json|All files (*.*)|*.*",
        DefaultExt = ".geojson",
        AddExtension = true,
        OverwritePrompt = true
      };
      if (!string.IsNullOrWhiteSpace(current))
      {
        try
        {
          string folder = Path.GetDirectoryName(current);
          if (!string.IsNullOrEmpty(folder) && Directory.Exists(folder)) dialog.InitialDirectory = folder;
          dialog.FileName = Path.GetFileName(current);
        }
        catch (ArgumentException)
        {
          // A path with bad characters: start the dialog without it.
        }
      }
      if (dialog.ShowDialog() == true)
      {
        OutputPath = dialog.FileName;
        _overwriteConfirmedFor = dialog.FileName; // the dialog already asked
      }
    }

    private async Task ExportAsync()
    {
      var item = SelectedLayer;
      if (item == null) return;

      if (!int.TryParse(DecimalPlacesText?.Trim(), NumberStyles.Integer, CultureInfo.CurrentCulture, out int decimals) ||
          decimals < 0 || decimals > 15)
      {
        SetStatus("Decimal places must be a whole number from 0 to 15.", true);
        return;
      }

      string path = ExportPaths.WithGeoJsonExtension(OutputPath);
      try
      {
        if (!Path.IsPathRooted(path)) throw new ArgumentException();
        path = Path.GetFullPath(path);
      }
      catch (Exception)
      {
        SetStatus("Enter a full path for the file, such as C:\\Data\\valves.geojson, or press Browse.", true);
        return;
      }
      OutputPath = path;

      if (File.Exists(path) && !string.Equals(path, _overwriteConfirmedFor, StringComparison.OrdinalIgnoreCase))
      {
        var answer = MessageBox.Show($"{Path.GetFileName(path)} already exists. Replace it?", "Export to GeoJSON",
                                     MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;
      }

      bool selectedOnly = ExportSelectedOnly;
      if (selectedOnly && SelectedCount == 0)
      {
        SetStatus($"No features are selected in {item.Layer.Name}. Select some, or pick All features.", true);
        return;
      }

      var checkedFields = Fields.Where(f => f.IsChecked).Select(f => f.Name).ToList();
      var request = new ExportRequest
      {
        Layer = item.Layer,
        SelectedOnly = selectedOnly,
        Fields = checkedFields,
        PropertyOptions = new PropertyOptions
        {
          UseAliases = UseAliases,
          DecodeDomains = DecodeDomains,
          Dates = DatesAsEpoch ? DateStyle.EpochMilliseconds : DateStyle.Iso
        },
        GeometryOptions = new GeometryOptions { Precision = decimals, KeepZ = KeepZ },
        KeepLayerCrs = KeepLayerCrs,
        WriteIds = WriteIds,
        OutputPath = path
      };

      long expected = selectedOnly ? SelectedCount : TotalCount;
      ProgressIsIndeterminate = expected <= 0;
      ProgressMaximum = expected > 0 ? expected : 1;
      ProgressValue = 0;

      var progress = new Progress<int>(n =>
      {
        ProgressValue = n;
        StatusText = $"Exporting {n.ToString("N0", CultureInfo.CurrentCulture)}" +
                     (expected > 0 ? $" of {expected.ToString("N0", CultureInfo.CurrentCulture)}" : string.Empty) + " features…";
      });

      _cancel = new CancellationTokenSource();
      CancellationToken token = _cancel.Token;
      IsBusy = true;
      SetStatus($"Exporting {item.Layer.Name}…", false);
      try
      {
        ExportResult result = await QueuedTask.Run(() => GeoJsonExporter.Run(request, progress, token));
        _overwriteConfirmedFor = path;
        LastOutputPath = path;
        SetStatus(result.Summary(), false);
      }
      catch (OperationCanceledException)
      {
        SetStatus("Export cancelled. No file was written" +
                  (File.Exists(path) ? ", and the existing file was left as it was." : "."), false);
      }
      catch (Exception ex)
      {
        SetStatus("The export failed: " + ex.Message, true);
      }
      finally
      {
        _cancel.Dispose();
        _cancel = null;
        IsBusy = false;
        ProgressIsIndeterminate = false;
      }
    }

    private void OpenFolder()
    {
      if (!HasLastOutput) return;
      try
      {
        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{LastOutputPath}\"") { UseShellExecute = true });
      }
      catch (Exception ex)
      {
        SetStatus("Couldn't open the folder: " + ex.Message, true);
      }
    }

    private void SetStatus(string text, bool isError)
    {
      StatusText = text;
      StatusIsError = isError;
    }

    #endregion
  }
}
