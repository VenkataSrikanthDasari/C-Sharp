# Zoom to Feature by ID: an ArcGIS Pro add-in (C#)

A dockpane for ArcGIS Pro 3.3 and later. Pick a feature layer in the active map, pick its ID
field, type or paste one or more IDs, and press **Zoom** (or Enter). The pane finds the matching
features, selects them, zooms to them and flashes them. It also tells you which IDs it couldn't find.

> **Status:** this has not been built or run in ArcGIS Pro yet. The ID, query and matching logic
> is covered by 40 unit tests, and the rest compiles against stand-ins for the ArcGIS Pro API.
> Build it once in Visual Studio and try it on a test map before you hand it to anyone.

## What's in the folder

```
ZoomToFeature.sln
ZoomToFeature/                          the add-in project
  ZoomToFeature.csproj
  Config.daml                           ribbon tab, button and dockpane
  Module1.cs
  ShowZoomToFeatureButton.cs            ribbon button: opens the pane
  ZoomToFeatureDockpane.xaml(.cs)       the pane (view)
  ZoomToFeatureDockpaneViewModel.cs     the pane's logic (MVVM)
  AsyncCommand.cs
  Core/                                 plain C#, no ArcGIS types (tested)
    IdListParser.cs                     splits typed or pasted text into IDs
    IdQueryBuilder.cs                   builds where clauses, matches rows to IDs
    MatchTally.cs                       groups found features by ID, lists the missing ones
    IdFieldGuesser.cs                   picks a likely ID field for each layer
    ScaleText.cs                        reads "1:1,200"
  Images/, DarkImages/                  16 and 32 px button icons (light and dark theme)
tests/ZoomToFeature.Core.Tests/         xUnit tests for Core/
```

## Prerequisites

- Windows with **ArcGIS Pro 3.3 or later** (3.3 is the first release on .NET 8).
- **Visual Studio 2022** (17.8 or later) with the **.NET desktop development** workload.
- The **ArcGIS Pro SDK for .NET** extension for Visual Studio (Extensions > Manage Extensions,
  search "ArcGIS Pro SDK"). It isn't strictly needed to build, but it gives you the templates,
  the DAML schema and the add-in debugging setup.
- The **.NET 8 SDK** (comes with Visual Studio 17.8+).

## Build

1. Open `ZoomToFeature.sln` in Visual Studio.
2. Build the `ZoomToFeature` project (Debug or Release).
   - The project finds ArcGIS Pro through the registry (`HKLM\SOFTWARE\ESRI\ArcGISPro\InstallDir`),
     falling back to `C:\Program Files\ArcGIS\Pro\`. If Pro is somewhere else, build with
     `dotnet build -p:ArcGISProFolder="D:\Apps\ArcGIS\Pro\"`.
   - The build imports `Esri.ProApp.SDK.Desktop.targets` from Pro's `bin` folder, which turns the
     output into `ZoomToFeature.esriAddinX`.
   - **No Pro on the build machine?** Build with `-p:UseEsriNuGet=true` to use Esri's
     `Esri.ArcGISPro.Extensions30` NuGet package instead. That package comes with Esri's license
     agreement, so read it before you use it.
3. The add-in file lands in `ZoomToFeature\bin\Debug\ZoomToFeature.esriAddinX` (or `Release`).

To debug: set the project's debug target to `C:\Program Files\ArcGIS\Pro\bin\ArcGISPro.exe`
(the Pro SDK template does this for you), then press F5. Building also installs the add-in into
your user's add-in folder, so Pro picks it up on start.

Run the logic tests with `dotnet test tests\ZoomToFeature.Core.Tests` (works on any OS).

## Install

- **For yourself:** double-click `ZoomToFeature.esriAddinX` and choose **Install Add-In**, then
  restart ArcGIS Pro.
- **For others:** share the `.esriAddinX`, or put it in a shared folder and add that folder in
  Pro under **Settings > Add-In Manager > Options**. If your organization only allows digitally
  signed add-ins, sign it first with the `ArcGISSignAddIn.exe` tool in Pro's `bin` folder.
- To remove it: **Settings > Add-In Manager**, select it, **Delete this Add-In**.

## What to try first

1. Open a map that has a point layer and a line layer with an ID field (for example FACILITYID).
2. Click the **Find by ID** tab on the ribbon, then **Zoom to Feature**. The pane opens beside
   the Catalog pane.
3. Pick the point layer. The pane picks a likely ID field for you; change it if it's wrong.
4. Type one ID and press Enter. The map should zoom to the point at 1:1,200, select it and flash it.
5. Paste a column of IDs from Excel (or type `A-100, A-101, A-999`) and press Enter. You should see
   "Found 2 of 3 IDs", the list of found IDs, and "Not found: A-999".
6. Click an ID in the **Found** list. The map zooms to and flashes just that feature.
7. Try an ID that two features share: both are selected, and the list shows "(2 features)".
8. Switch to the line layer and an integer field, and type `12 13 14` (spaces work for numbers).

## How it works

- **Layers:** every feature layer in the active map, shown as "Group / Layer" so two layers with
  the same name are easy to tell apart. The list refreshes when you switch maps or add or remove
  layers. **Refresh** reads it again. It starts on the layer you've selected in Contents.
- **ID field:** text, short, long, big integer, ObjectID, float, double, GUID and GlobalID fields.
  It guesses in this order: FACILITYID, ASSETID, FEATUREID, PIPELINEID, LINEID, ROUTEID,
  SEGMENTID, VALVEID, STATIONID, SITEID, EVENTID, TAGNUMBER, TAGID, TAG, UNIQUEID, ID, then any
  field ending in "ID", then ObjectID. The field you pick is remembered for each layer until you
  close Pro.
- **Typing IDs:** commas, semicolons, tabs and new lines separate IDs, so a pasted Excel column
  works. For number and GUID fields, spaces separate IDs too. For text fields, spaces inside an
  ID are kept ("MP 12.5"). Quotes around an ID are removed and repeated IDs are dropped.
  **Enter** searches; **Shift+Enter** adds a new line.
- **The query:** all work against the data runs on Pro's main CIM thread (`QueuedTask.Run`).
  - Text: `UPPER(FIELD) IN ('A-100','A-101')` when Match case is off (the default), or
    `FIELD IN ('a-100')` when it's on. Single quotes inside an ID are doubled, so an ID can't
    break the SQL.
  - Numbers: `FIELD IN (12,13)`. An ID that isn't a number is skipped and listed as skipped.
    "12.0" counts as 12 on an integer field.
  - GUIDs: written as `'{0A1B2C3D-...}'`, which is the form geodatabases expect.
  - IDs go in batches of 500 per query (Oracle refuses more than 1,000 in one IN list).
  - The search goes through the layer, so the layer's **definition query is respected**.
- **Results:** found features are selected, the map zooms to all of them, and up to 200 of them
  flash. Features come back in the map's coordinate system, so a layer in another projection
  zooms to the right place.
- **Zoom rules:** the box around the found features is padded by 25%. A single point (or several
  at the same spot) zooms to the **Scale for points** (default 1:1,200). In a 2D map, the pane
  never zooms closer than that scale, so a 10 ft line doesn't fill the screen. In a 3D scene a
  single point is panned to instead. Zooming is instant (no animation) so the flash lands on the
  final view.

## Defaults I picked (all easy to change)

| Setting | Default | Where |
|---|---|---|
| Lowest Pro version | 3.3 (`desktopVersion="3.3.52636"`) | `Config.daml` |
| Ribbon | Own tab "Find by ID", group "Navigate", one large button | `Config.daml` |
| Button enabled | Only while a map view is active (`esri_mapping_mapPane`) | `Config.daml` |
| Pane docks with | The Catalog pane | `Config.daml` (`dockWith`) |
| Match case | Off | pane / `_matchCase` |
| Select matches | On | pane / `_selectMatches` |
| Clear selections on other layers | On | pane / `_clearOtherSelections` |
| Flash matches | On, up to 200 features | pane / `MaxFlash` |
| Scale for points, and closest 2D zoom | 1:1,200 | pane / `_pointScaleText` |
| Padding around the found features | 25% | `ExtentPadding` |
| Most IDs per search | 1,000 | `IdListParser.DefaultMaxIds` |
| Most features read per search | 10,000 | `MaxFeatures` |
| IDs per query batch | 500 | `IdQueryBuilder.DefaultBatchSize` |
| Clear button | Empties the box and results, and clears the layer's selection when Select matches is on | `ClearAsync` |
| Options remembered | Only until Pro closes | view model |

## Things to know

- Hidden layers and layers outside their visible scale range are still searched and zoomed to,
  but you won't see the features until the layer is visible at that scale. The pane doesn't
  change layer visibility.
- If a data source doesn't support `UPPER()` (rare), the pane says so; turn on **Match case**
  and search again.
- Text values stored with trailing spaces won't match unless you type the spaces too.
- On float fields, an exact match can miss values that were stored with rounding.
- Standalone tables aren't listed, since they have nothing to zoom to.

## Ideas for later

- Pan only (keep the current scale) as an option.
- Remember the options between Pro sessions.
- Open the attribute table filtered to the matches.
- A "starts with" or "contains" search for partial IDs.
