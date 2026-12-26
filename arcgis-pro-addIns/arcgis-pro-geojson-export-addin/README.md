# Export to GeoJSON: an ArcGIS Pro add-in (C#)

A dockpane for ArcGIS Pro 3.3 and later. Pick a point, line or polygon layer in the active map,
choose **Selected features** or **All features**, tick the fields you want, and press **Export**.
You get a standard GeoJSON file (RFC 7946): coordinates in WGS84 longitude and latitude,
attributes as properties, one feature per line.

> **Status:** this has not been built or run in ArcGIS Pro yet. The GeoJSON logic (reading Pro's
> geometry JSON, ring order, multipart shapes, attributes, the file writer) is covered by 55 unit
> tests, and a sample file it wrote passes an independent GeoJSON checker. The rest compiles against
> stand-ins for the ArcGIS Pro API, not Esri's real assemblies. Build it once in Visual Studio and
> try it on a test map before you hand it to anyone.

## What's in the folder

```
GeoJsonExport.sln
GeoJsonExport/                          the add-in project
  GeoJsonExport.csproj
  Config.daml                           ribbon tab, button, right-click menu button and dockpane
  Module1.cs
  ShowExportPaneButton.cs               ribbon button and Contents right-click button
  ExportDockpane.xaml(.cs)              the pane (view)
  ExportDockpaneViewModel.cs            the pane's logic (MVVM)
  GeoJsonExporter.cs                    reads the layer on Pro's CIM thread and writes the file
  AsyncCommand.cs
  Core/                                 plain C#, no ArcGIS types (tested)
    EsriGeometry.cs                     reads the Esri JSON that Geometry.ToJson() writes
    GeoJsonGeometry.cs                  Esri geometry to GeoJSON geometry (rings, holes, multipart)
    Properties.cs                       fields to properties: aliases, domains, dates, GUIDs
    GeoJsonFeatureWriter.cs             streams the FeatureCollection to a file
    ExportHelpers.cs                    file names, defaults, ObjectID batches, the summary line
  Images/, DarkImages/                  16 and 32 px button icons (light and dark theme)
tests/GeoJsonExport.Core.Tests/         xUnit tests for Core/
```

## Prerequisites

- Windows with **ArcGIS Pro 3.3 or later** (3.3 is the first release on .NET 8).
- **Visual Studio 2022** (17.8 or later) with the **.NET desktop development** workload.
- The **ArcGIS Pro SDK for .NET** extension for Visual Studio is handy (templates, DAML schema,
  debugging setup) but not strictly needed to build.

## Build

1. Open `GeoJsonExport.sln` in Visual Studio.
2. Build the `GeoJsonExport` project (Debug or Release).
   - The project finds ArcGIS Pro through the registry (`HKLM\SOFTWARE\ESRI\ArcGISPro\InstallDir`),
     falling back to `C:\Program Files\ArcGIS\Pro\`. If Pro is somewhere else, build with
     `dotnet build -p:ArcGISProFolder="D:\Apps\ArcGIS\Pro\"`.
   - The build imports `Esri.ProApp.SDK.Desktop.targets` from Pro's `bin` folder, which turns the
     output into `GeoJsonExport.esriAddinX`.
   - **No Pro on the build machine?** Build with `-p:UseEsriNuGet=true` to use Esri's
     `Esri.ArcGISPro.Extensions30` NuGet package instead. That package comes with Esri's license
     agreement, so read it before you use it.
3. The add-in file lands in `GeoJsonExport\bin\Debug\GeoJsonExport.esriAddinX` (or `Release`).

To debug, set the project's debug target to `C:\Program Files\ArcGIS\Pro\bin\ArcGISPro.exe`, then press F5.

Run the logic tests with `dotnet test tests\GeoJsonExport.Core.Tests` (works on any OS).

## Install

- **For yourself:** double-click `GeoJsonExport.esriAddinX`, choose **Install Add-In**, and restart ArcGIS Pro.
- **For others:** share the `.esriAddinX`, or put it in a shared folder and add that folder under
  **Settings > Add-In Manager > Options**. If your organization only allows signed add-ins, sign it
  with `ArcGISSignAddIn.exe` from Pro's `bin` folder.

## What to try first

1. Open a map with a point layer, a line layer and a polygon layer (one with holes or several parts is best).
2. Click the **GeoJSON** tab, then **Export to GeoJSON**. The pane opens beside the Catalog pane.
   Or right-click a layer in Contents and choose **Export to GeoJSON** at the bottom of the menu.
3. Select a few features on the map. The pane switches to **Selected features (3)**.
4. Leave the file name it suggests (`{layer}_{date}.geojson` in the project's home folder) and press **Export**.
   The status line reads something like "Exported 3 selected features to Valves_20261226.geojson (1.2 KB)."
5. Press **Open folder**, then drag the file onto https://geojson.io or back into Pro
   (**JSON To Features** tool) to check it lands in the right place.
6. Pick **All features** on a large layer and try **Cancel** partway: no file is left behind, and an
   existing file with that name is not touched.

## How it works

- **Layers:** point, multipoint, line and polygon layers in the active map, shown as "Group / Layer".
  Multipatch layers aren't listed. The list follows map switches and added or removed layers.
- **Which features:** **Selected features** reads the layer's selection, in batches of 1,000 ObjectIDs.
  **All features** reads every feature the layer shows, so the **definition query is respected** either way.
  The option follows the map's selection until you pick one yourself.
- **Coordinates:** projected to WGS84 with ArcGIS Pro's default geographic transformation for the
  layer's coordinate system, then rounded to 6 decimals (about 10 cm). Z is kept (at least 3 decimals); M is dropped.
- **Curves:** GeoJSON has no arcs, so true curves (parametric arcs, Béziers) are densified first,
  staying within about 1 cm of the real curve.
- **Polygons:** rings are rewritten in GeoJSON order (outer rings counterclockwise, holes clockwise),
  each hole goes under the smallest outer ring that holds it, and a polygon with several outer rings
  becomes a MultiPolygon. A multipoint with one point becomes a Point, a one-path line a LineString.
- **Attributes:** every visible field is ticked; fields hidden in the layer are listed but unticked.
  Shapes, blobs, rasters and XML can't be written. Dates are ISO 8601 text (no time zone added when
  the field has none); date-only, time-only and timestamp-offset fields keep their own form. GUIDs
  are written as `{0A1B...}`. Empty values are `null`.
- **Feature ids:** each feature's ObjectID is its `id`.
- **The file:** one `FeatureCollection` with the layer's name as `name` and a `bbox` around everything.
  It's written to `name.geojson.partial` first and moved into place only when the export finishes.
  Features with no shape are written with `"geometry": null`, which GeoJSON allows, and counted in the summary.

## Defaults I picked (all easy to change)

| Setting | Default | Where |
|---|---|---|
| Lowest Pro version | 3.3 (`desktopVersion="3.3.52636"`) | `Config.daml` |
| Ribbon | Own tab "GeoJSON", group "Export", one large button | `Config.daml` |
| Right-click menu | Button at the bottom of a feature layer's menu in Contents | `Config.daml` (`updateModule`) |
| Pane docks with | The Catalog pane | `Config.daml` (`dockWith`) |
| Which features | Selected if the layer has a selection, else all | `LoadLayerAsync` |
| Fields | Visible fields ticked, hidden ones unticked | `FieldItem` |
| Coordinate system | WGS84 (standard) | `KeepLayerCrs` off |
| Decimal places | 6 (3 when you keep a projected coordinate system) | `CoordinateDefaults.Precision` |
| Z values | Kept | `KeepZ` |
| Property names | Field names (aliases optional) | `UseAliases` |
| Coded values | Codes (descriptions optional) | `DecodeDomains` |
| Dates | ISO 8601 text (epoch milliseconds optional) | `DatesAsEpoch` |
| Feature ids | ObjectIDs | `WriteIds` |
| Curve tolerance | About 1 cm | `CoordinateDefaults.CurveDeviation` |
| File name | `{layer}_{yyyyMMdd}.geojson` in the project home folder | `SuggestOutputPath` |
| ObjectIDs per query | 1,000 | `Batches.DefaultSize` |

## Things to know

- **Keep the layer's coordinate system** writes the layer's own coordinates (State Plane feet, for
  example) with an old-style `crs` member naming its EPSG code. That isn't standard GeoJSON: many
  tools ignore `crs` and assume WGS84, so use it only for tools you know read it.
- The default datum transformation is Pro's choice for the two coordinate systems. For NAD 1983 data
  the difference between transformations is around a meter. If you need a specific one, that's a
  small change in `GeoJsonExporter.Run`.
- `Shape_Length` and `Shape_Area` fields are written as stored, in the layer's units, not WGS84.
- Joined fields come out with their qualified names (`Table.Field`) unless you use aliases.
- Subtype descriptions aren't decoded, only coded value domains.
- Annotation and dimension layers aren't meant for this; standalone tables aren't listed.
- Big exports run on Pro's main CIM thread, like other Pro tools; the pane stays usable and Cancel
  stops between features.

## Ideas for later

- Export several layers at once (one file each).
- Newline-delimited GeoJSON (GeoJSONSeq) for very large layers.
- A "features in the current view" option.
- Remember the options between Pro sessions.

## What was checked, and what wasn't

- **Checked:** 55 xUnit tests on `Core/`; a sample file with points, a 3D point, measured and
  multipart lines, a polygon with a hole plus a second part, a multipoint and a null shape passed
  `@placemarkio/check-geojson`; the add-in's C# compiles with warnings as errors against my own
  stand-ins for the Pro API and WPF's reference assemblies; XAML bindings and DAML class names and
  refIDs were checked by script.
- **Not checked:** it hasn't been compiled against Esri's real SDK assemblies or run in ArcGIS Pro.
  The XAML wasn't compiled (no Windows build tools here). The Pro API calls I'm least sure of:
  `ProjectionTransformation.Create`, `GeometryEngine.DensifyByDeviation` and `ProjectEx`,
  `SpatialReference.IsUnknown`, `FieldDescription.Type` and `IsVisible`, `BasicFeatureLayer.SelectionCount`
  and `DefinitionQuery`, and the menu id `esri_mapping_layerContextMenu`.
