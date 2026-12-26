using ArcGIS.Desktop.Framework.Contracts;

namespace GeoJsonExport
{
  /// <summary>Ribbon button that opens (or brings forward) the Export to GeoJSON pane.</summary>
  internal class ShowExportPaneButton : Button
  {
    protected override void OnClick() => ExportDockpaneViewModel.Show();
  }

  /// <summary>
  /// "Export to GeoJSON" on a feature layer's right-click menu in Contents:
  /// opens the pane with that layer picked.
  /// </summary>
  internal class ExportLayerFromContentsButton : Button
  {
    protected override void OnClick() => ExportDockpaneViewModel.ShowForContentsSelection();
  }
}
