using ArcGIS.Desktop.Framework.Contracts;

namespace ZoomToFeature
{
  /// <summary>Ribbon button that opens (or brings forward) the Zoom to Feature pane.</summary>
  internal class ShowZoomToFeatureButton : Button
  {
    protected override void OnClick() => ZoomToFeatureDockpaneViewModel.Show();
  }
}
