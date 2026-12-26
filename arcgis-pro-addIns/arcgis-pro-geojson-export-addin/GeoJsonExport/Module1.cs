using ArcGIS.Desktop.Framework;
using ArcGIS.Desktop.Framework.Contracts;

namespace GeoJsonExport
{
  /// <summary>The add-in's module. Its id must match insertModule id in Config.daml.</summary>
  internal class Module1 : Module
  {
    private static Module1 _this;

    public static Module1 Current =>
      _this ??= (Module1)FrameworkApplication.FindModule("GeoJsonExport_Module");

    protected override bool CanUnload() => true;
  }
}
