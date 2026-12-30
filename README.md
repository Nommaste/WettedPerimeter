# CanalTools

![Civil 3D 2026](https://img.shields.io/badge/Civil%203D-2026-blue)
![C%23](https://img.shields.io/badge/language-C%23-512BD4)
![.NET 8](https://img.shields.io/badge/.NET-8.0-512BD4)
![Platform](https://img.shields.io/badge/platform-Windows-blue)

A C# plugin for Autodesk Civil 3D that automates canal cross-sectional hydraulic calculations using TIN surfaces, alignments, and GIS soil data.

CanalTools calculates wetted perimeter at soil boundary crossings and exports hydraulic properties alongside upstream and downstream soil infiltration attributes. It supports workflows in which a long canal is divided into multiple surface drawings.

## Features

- Automated detection of soil boundary crossings along a canal alignment.
- Wetted perimeter, flow area, water width, and depth calculations.
- Upstream and downstream soil attribution using Map 3D Object Data.
- CSV exports with stationing, coordinates, and quality-control flags.
- Optional Civil 3D sample line generation for visual verification.
- Support for synchronized alignment and water surface data references.

## Commands

| Command | Description |
| --- | --- |
| `WPTEST` | Calculate wetted perimeter for a single section. |
| `WETTEDPERIMETER` | Batch-process soil boundary crossings and export hydraulic and soil data. |

> [!IMPORTANT]
> Review the development status and validate results against source data before using them in engineering calculations.

## Contents

- [Quick start](#quick-start)
- [Requirements](#requirements)
- [Installation](#installation)
- [Building from source](#building-from-source)
- [Prepare each canal drawing](#prepare-each-canal-drawing)
- [Run WETTEDPERIMETER](#run-wettedperimeter)
- [Calculation method](#calculation-method)
- [CSV output](#csv-output)
- [Optional sample lines and validation](#optional-sample-lines-and-validation)
- [Processing multiple drawings](#processing-multiple-drawings)
- [Troubleshooting](#troubleshooting)
- [Development status and limitations](#development-status-and-limitations)
- [References](#references)

## Quick start

- [ ] Install `CanalTools.bundle` (recommended), or load `CanalTools.dll` manually.
- [ ] Open a canal surface drawing.
- [ ] Synchronize the master alignment and water surface data references.
- [ ] Import the soil polygons with Object Data.
- [ ] Run `WETTEDPERIMETER` for the station range covered by the local canal TIN.
- [ ] Review the CSV and optionally verify the generated sample lines.
- [ ] For segmented canals, repeat for the remaining drawings and consolidate the results.

## Requirements

- Autodesk Civil 3D 2026 with access to AutoCAD Map 3D functionality.
- .NET 8 SDK and the `CanalTools` C# project targeting `net8.0-windows` (required only when building from source). Users of the compiled bundle do not need the SDK.
- `WettedPerimeterCommands.cs` — the working single-section `WPTEST` command.
- `SoilWettedPerimeterCommands.cs` — the automated `WETTEDPERIMETER` command.
- One continuous canal-center alignment, without station equations.
- Native or synchronized data-referenced Civil 3D TIN surfaces for the canal and water.
- Soil polygons with attached Map 3D Object Data.
- A common horizontal coordinate system and feet-based horizontal and vertical units.

The batch command reads the alignment, surfaces and soil polygons without editing their geometry. It does not require existing profiles, sample lines or section views.

---

## Installation

### Option 1: Install the prebuilt bundle (recommended)

If you have a prebuilt `CanalTools.bundle`, you do not need to build the source code or run `NETLOAD` each time Civil 3D starts.

1. Close Civil 3D.
2. Obtain the compiled bundle from the project maintainer (or a GitHub release, if published).
3. Extract it if supplied as a ZIP file. Keep the folder structure intact:

   ```text
   CanalTools.bundle/
   ├── PackageContents.xml
   └── Contents/
       └── CanalTools.dll
   ```

4. Copy the entire `CanalTools.bundle` folder into either of these Autodesk application plugin directories:

   | Scope | Installation directory |
   | --- | --- |
   | Current user | `%APPDATA%\Autodesk\ApplicationPlugins` |
   | All users (may require administrator access) | `%PROGRAMDATA%\Autodesk\ApplicationPlugins` |

   Paste the path into Windows File Explorer. Create the `ApplicationPlugins` folder if necessary. Do not install duplicate copies in both locations.

5. Start Civil 3D 2026 and enter `WPTEST` or `WETTEDPERIMETER` to confirm that the plugin loads. Follow your organization's security policy if Autodesk displays a trust prompt.

### Option 2: Load manually (no build required)

For an existing compiled DLL, enter `NETLOAD`, select `CanalTools.dll` from the bundle Contents folder, and run the desired command. Repeat after restarting Civil 3D. This is also a useful diagnostic if automatic loading fails.

---

### Updating CanalTools

Close Civil 3D, replace the installed bundle with the updated version, and restart Civil 3D.

### Uninstalling CanalTools

Close Civil 3D and remove `CanalTools.bundle` from the installation directory.

---

## Building from source

### Project source

Open the repository and locate the `CanalTools.csproj` project. Ensure the two command source files are present. If updating an existing checkout manually, replace older versions rather than keeping duplicate command classes.

Example project structure:

```text
CanalTools/
├── CanalTools.csproj
├── Commands.cs
├── WettedPerimeterCommands.cs
├── SoilWettedPerimeterCommands.cs
└── README.md
```

### Check Autodesk assembly references

The project should already reference the AutoCAD and Civil 3D assemblies, including `AcMgd`, `AcDbMgd`, `AcCoreMgd`, `AecBaseMgd` and `AeccDbMgd`.

The soil command additionally requires:

| DLL | Purpose |
| --- | --- |
| `ManagedMapApi.dll` | Read Map 3D Object Data tables and attributes. |
| `AcMPolygonMGD.dll` | Read native Map 3D polygon geometry and loops. |

Check the default installation paths in PowerShell:

```powershell
$acad = "C:\Program Files\Autodesk\AutoCAD 2026"
Test-Path "$acad\Map\ManagedMapApi.dll"
Test-Path "$acad\AcMPolygonMGD.dll"
```

Both paths should exist. If either does not, check the actual Civil 3D installation location rather than downloading a different Autodesk release's DLLs.

Add these references to the existing reference `<ItemGroup>` in `CanalTools.csproj`. The example assumes the existing `AutodeskPath` property points to the AutoCAD 2026 installation directory.

```xml
<Reference Include="ManagedMapApi">
    <HintPath>$(AutodeskPath)\Map\ManagedMapApi.dll</HintPath>
    <Private>false</Private>
</Reference>

<Reference Include="AcMPolygonMGD">
    <HintPath>$(AutodeskPath)\AcMPolygonMGD.dll</HintPath>
    <Private>false</Private>
</Reference>
```

### Build and test the DLL

1. Save your drawings and fully close Civil 3D if a previous version of the DLL is loaded.
2. Open PowerShell in the `CanalTools` project folder.
3. Build the Release configuration:

   ```powershell
   dotnet build -c Release
   ```

4. Confirm the build completes without errors.
5. Open Civil 3D and enter `NETLOAD`.
6. Select:

   ```text
   CanalTools\bin\Release\net8.0-windows\CanalTools.dll
   ```

7. Enter `WPTEST` to test a single section or `WETTEDPERIMETER` to run the batch command.

**Updating the plugin:** Closing only the drawing may not release the DLL. Fully exit Civil 3D before rebuilding the same output file.

Rebuild only after changing C# code or build configuration. Editing the XML, copying the DLL, or installing the bundle does not require rebuilding. After a successful build, copy the new DLL from the build output into the original bundle's `Contents` folder, then reinstall the bundle. The original project bundle and the installed AppData bundle are separate copies; edits to one do not update the other.

### Create a bundle from source

After building the Release configuration as described above, create the bundle structure shown above and copy the compiled `CanalTools.dll` from `bin\Release\net8.0-windows` into `Contents`. Include any additional non-Autodesk runtime dependencies if the project requires them. Do not redistribute Autodesk installation assemblies.

Use the repository's `CanalTools.bundle/PackageContents.xml` manifest. The installed manifest should target Civil 3D 2026 (`R25.1`) and reference `./Contents/CanalTools.dll`. Preserve existing package identifiers.

### Install and test the bundle

From the folder containing `CanalTools.bundle`, install or update it with Civil 3D closed:

```powershell
$destination = "$env:APPDATA\Autodesk\ApplicationPlugins"
New-Item -ItemType Directory -Path $destination -Force
Copy-Item ".\CanalTools.bundle" $destination -Recurse -Force
```

Validate the installed manifest:

```powershell
$path = "$destination\CanalTools.bundle\PackageContents.xml"
[xml](Get-Content -Raw $path)
```

A successful parse confirms XML syntax only, not Autodesk manifest compatibility. Restart Civil 3D and test both commands without `NETLOAD`. Automatic loading has not yet been confirmed.

## Prepare each canal drawing

| Object | Required setup |
| --- | --- |
| Canal TIN surface | Native local surface for that section of the canal. |
| Water TIN surface | Data reference to the continuous water surface. |
| Canal alignment | Data reference to the same continuous master alignment in every drawing. |
| Soil polygons | Native, locally selectable polygons with Map Object Data. |

### Alignment and surfaces

- [ ] Preserve the original water-surface feature line; it is not replaced by the alignment.
- [ ] Synchronize the alignment and water surface data references.
- [ ] Confirm that the alignment lies inside the wetted canal channel.
- [ ] Check that both TINs cover the anticipated channel cross sections and bank intersections.
- [ ] Identify the local canal surface's reliable starting and ending stations.
- [ ] Determine whether water flows toward increasing or decreasing alignment stations.

The station range describes the reach to process, not the flow direction. Always enter the lower numerical station first, even if the canal flows toward decreasing stations.

### Import the soil polygons

Use a soil polygon shapefile containing the required infiltration attributes. The original project uses `SoilsbyCapacity_CanalIntersects.shp`.

Keep its associated files, particularly `.shx`, `.dbf` and `.prj`, beside it with matching base filenames. The DBF contains attribute values; the PRJ describes the source coordinate system. Verify the documented infiltration units separately if they are not stated in the data.

1. Confirm that the canal drawing has the correct coordinate system.
2. Enter `MAPIMPORT` and select the ESRI shapefile.
3. In the import dialog, verify the input coordinate system and the target drawing coordinate system. Allow the appropriate coordinate transformation if they differ.
4. Assign the soil features to a dedicated layer, such as `SOIL_POLYGONS`.
5. In the **Data** settings, select **Create Object Data** and retain the necessary infiltration and soil classification fields.
6. Leave the polygon objects intact. Native Map 3D polygons (`MPOLYGON`) are preferred because their rings can retain holes and islands.
7. Import the polygons and inspect several records to confirm the geometry and attached attributes.

The tool also supports closed, straight-segment lightweight polylines (`LWPOLYLINE`) with Object Data, but only use them if the soil topology is preserved. Do not explode the polygons into individual boundary lines. Soil geometry must be planar in WCS XY at elevation zero.

**Can the soils be an Xref?** Not directly for this command. It reads native polygon entities and Object Data from the active drawing. An Xref can be useful for visual coordination, but does not replace a local import. Import the relevant soil polygons into each calculation drawing, including the polygons on both sides of crossings near the reach limits. Avoid importing duplicates on overlapping layers.

## Run WETTEDPERIMETER

Enter:

```text
WETTEDPERIMETER
```

Follow the command-line prompts in order.

| # | Prompt | What to enter |
| --- | --- | --- |
| 1 | Canal centerline alignment | Select the continuous master alignment or its data reference. |
| 2 | Canal TIN surface | Select the local ground/canal TIN. |
| 3 | Water TIN surface | Select the water TIN reference. |
| 4 | Units and CRS confirmation | Enter `Yes` only if geometry and elevations are in feet and correctly aligned spatially. |
| 5 | Soil polygons | Select the locally imported polygons, including both sides of the crossings. |
| 6 | Object Data table | Enter the number corresponding to the imported soil table. |
| 7 | Infiltration rate field | Enter the number of the correct infiltration field. |
| 8 | Soil classification field | Select a field number, or enter `0` if unavailable. |
| 9 | Infiltration units | Enter the documented units, e.g. `in/hr`, or `UNKNOWN` if unconfirmed. |
| 10 | Flow direction | Enter `Increasing` or `Decreasing` according to actual canal flow. |
| 11 | Starting station | Enter a numerical station, e.g. `12550` for 125+50.00. |
| 12 | Ending station | Enter the higher numerical station covered by the local TIN. |
| 13 | Left section width | Enter the distance from the alignment to the left end of the section. Default: 30 ft. |
| 14 | Right section width | Enter the corresponding distance on the right. Default: 30 ft. |
| 15 | Create sample lines | Enter `Yes` for visual QA or `No` for CSV only. Default: No. |
| 16 | Save CSV | Choose a new CSV filename and destination. Existing files are not overwritten. |

Left and right are relative to the alignment's increasing-station direction, not necessarily the canal's flow direction.

Choose section widths that reach past both water-to-ground intersections while keeping sufficient TIN coverage. The default widths are starting values, not verified canal dimensions.

### Example

For a hypothetical reach between stations 125+00 and 150+00 with flow toward decreasing stationing:

- Starting station: `12500`
- Ending station: `15000`
- Flow direction: `Decreasing`
- Left / right section widths: `30` ft each, if sufficient
- Sample lines: `Yes` for the first test
- CSV name: `Section_02_WettedPerimeter.csv`

The CSV will be ordered downstream, from higher to lower station, in this example. These are illustrative inputs; use actual station limits and verified field names for the project.

## Calculation method

1. Read the selected polygons and their Object Data.
2. Intersect the polygon boundary loops with the alignment.
3. Convert contacts to alignment stations and merge nearly coincident shared-boundary contacts.
4. Probe just before and after each contact, without stepping past the next known boundary, to identify adjacent soils.
5. Assign upstream and downstream soils according to the selected flow direction.
6. Generate a perpendicular cross section through the alignment.
7. Sample both TINs at their combined section breakpoints. Starting from the alignment, trace outward until ground intersects water on each side.
8. Sum the submerged canal-surface segment lengths between these two intersections. Integrate the water depth across that same interval for flow area.
9. Record results and warnings in the CSV.

The calculation measures the submerged channel connected to the alignment, not every wet depression in the section. Disconnected inundation beyond the banks is excluded. The alignment must be submerged at the calculation point; the tool cannot select a different channel automatically.

```text
           Left bank                   Right bank
               \                           /
Water surface --X-------------------------X--
                  \     FLOW AREA       /
                   \___________________/
                    < wetted perimeter >

                        ^ alignment
```

Wetted perimeter follows the submerged ground, including the bottom and side slopes; it does not include the free water surface.

## CSV output

Each row represents a unique alignment/boundary contact in the requested station range. A contact without a confirmed change in soil polygon is retained for review but its hydraulics are not calculated.

### Primary columns

| Column | Description |
| --- | --- |
| `drawing` | Source canal drawing filename. |
| `alignment` | Selected alignment name. |
| `station_label` | Civil 3D formatted station, e.g. 125+50.00. |
| `station` | Numerical alignment station in feet. |
| `center_easting`, `center_northing` | Coordinates at the alignment crossing. |
| `wetted_perimeter_ft` | Submerged channel surface length, ft. |
| `upstream_infiltration_rate`, `downstream_infiltration_rate` | Infiltration values read from the selected Object Data field on either side. |
| `upstream_soil_class`, `downstream_soil_class` | Optional soil classifications. |
| `infiltration_units` | Units entered at the prompt; no unit conversion is performed. |
| `flow_area_sqft` | Area between canal ground and water surface, ft². |
| `max_depth_ft` | Maximum depth in the connected wetted section, ft. |
| `center_depth_ft` | Depth at the alignment, ft. |
| `center_water_elevation_ft` | Water TIN elevation at the alignment, ft. |
| `water_width_ft` | Horizontal distance between waterline intersections, ft. |
| `distance_to_next_cross_section_ft` | Alignment station difference to the next non-tangent contact in downstream order within this export. |
| `status` | Overall result: `OK` or `REVIEW`. |
| `geometry_status`, `geometry_review_reason` | Hydraulic calculation status and issue details. |
| `soil_status`, `soil_review_reason` | Soil attribution status and issue details. |

Additional columns identify the chosen TIN surfaces, section widths, waterline coordinates, flow direction, Object Data table and fields, polygon handles, and boundary contact details.

### Interpreting status

| Status | Interpretation |
| --- | --- |
| `OK` | Both geometry and soil checks passed when shown in the overall status column. |
| `REVIEW` | A geometry or soil issue requires inspection. |
| `NOT_CALCULATED` | Geometry was skipped because the same soil polygon was identified on both sides of a contact. |

Unavailable hydraulic results and missing or invalid infiltration values are blank, not zero. A valid zero infiltration value remains zero. A valid wetted perimeter may still be present when soil attribution requires review. Unknown units, overlapping polygons, gaps, ambiguous records and missing classification (if selected) are flagged.

Distance to the next contact is not a guarantee that both sections are valid. The final non-tangent row has no next-section distance in that export.

## Optional sample lines and validation

When enabled, the tool attempts to create a new sample line group named `WP_Soil_<timestamp>` with sample lines named `WP-0001`, `WP-0002`, etc. Both chosen TINs are enabled as section sources. Only rows with successful hydraulic geometry are used; inspect soil warnings separately.

Sample lines are created after the CSV has been saved. If sample line creation fails, the drawing operation is rolled back and the CSV remains available. The tool does not automatically create section views; create those as needed for visual checking.

For a first run, use a small reach with three to five known crossings:

- [ ] Compare generated stations with visible soil boundaries.
- [ ] Verify stations and upstream/downstream assignments against actual flow direction.
- [ ] Check infiltration rates against the original DBF, particularly legitimate zero values and nulls that may have been changed during import.
- [ ] Create section views using both surfaces.
- [ ] Compare wetted perimeter with a hand-traced submerged ground section or the working `WPTEST` command.
- [ ] Check that the outer water surface is not causing off-channel lengths to be counted.
- [ ] Inspect questionable TIN coverage and all `REVIEW` rows.

## Processing multiple drawings

For canals divided into multiple surface drawings, repeat the same procedure for every canal TIN drawing, using the same master alignment, water model, soil schema, documented infiltration units and actual flow direction.

Use separate CSV filenames. The original 34-mile canal workflow uses six surface drawings, for example:

```text
Section_01_WettedPerimeter.csv
Section_02_WettedPerimeter.csv
Section_03_WettedPerimeter.csv
Section_04_WettedPerimeter.csv
Section_05_WettedPerimeter.csv
Section_06_WettedPerimeter.csv
```

After all runs:

1. Append the individual CSVs into one dataset, preserving the drawing and source columns.
2. Review duplicate or nearly coincident stations at overlapping drawing limits. Retain the best verified result; do not blindly average competing results.
3. Resolve coverage gaps, conflicting soil assignments and invalid rows.
4. Sort the accepted crossings in the actual downstream direction.
5. Recalculate distances between consecutive accepted cross sections for the entire canal, including drawing transitions.
6. Check soil consistency between crossings: the downstream soil at one crossing should generally agree with the upstream soil at the next crossing where no additional transition occurs.

The command does not calculate seepage losses, add reach-end cross sections automatically or merge multiple drawing exports. Those are separate analysis steps. Do not treat a soil-boundary-only export as complete reach coverage without checking endpoints and any missing crossings.

## Troubleshooting

| Symptom | Suggested action |
| --- | --- |
| Build fails because the DLL is locked | Save and exit all Civil 3D/AutoCAD sessions using the plugin; rebuild. |
| Map or MPolygon assembly not found | Confirm the two DLL paths and the Autodesk version in the project references. |
| Unknown command | For bundle installations, check the folder structure, manifest, host version, `APPAUTOLOAD` settings and security prompts. Restart Civil 3D. For manual installations, confirm `NETLOAD` loaded the latest successful build. Inspect command-line errors. |
| Reference invalid or stale | Resolve and synchronize the alignment or surface data shortcut. |
| No Object Data tables | Reimport soils with Create Object Data enabled; verify data in the active drawing. |
| Soil objects cannot be selected | Use local native polygons instead of an Xref, FDO-only display, exploded lines or unsupported geometry. |
| Polygon geometry is rejected | Correct the import; check closure, straight edges, elevation zero and WCS XY. Retain valid polygon topology. |
| No crossing stations | Check selected soils, station range, alignment and coordinate system. Header-only CSVs are possible. |
| No bank intersection found | Increase the appropriate section width if both TINs cover the extended section; inspect the local cross section. |
| Centerline is dry | Check alignment position and water TIN elevation. Do not assume a zero perimeter. |
| Incomplete TIN coverage | Inspect the canal/water surface extents and try a valid overlapping drawing or revised station range. |
| Soil gaps, overlaps or missing records | Inspect polygon coverage and Object Data and correct the source/import before rerunning. |
| Sample lines not created | Check alignment reference and section-source availability; use the saved CSV and create sample lines manually if necessary. |
| Existing CSV filename | Choose a different output filename; the tool protects existing results from overwriting. |

### Bundle loading diagnostics

If `NETLOAD` works but automatic loading fails:

1. Confirm the installed bundle contains `PackageContents.xml` and `Contents/CanalTools.dll`.
2. Check `ACADVER` (Civil 3D 2026 uses 25.1) and `APPAUTOLOAD` (normally 14; 15 enables additional diagnostic messages).
3. Run `APPAUTOLOADER`, select Reload or List as available, and inspect the F2 command history.
4. If `InvalidXml` appears, validate the installed manifest with PowerShell as shown above.
5. Inspect trusted paths using `(getvar "TRUSTEDPATHS")` in Civil 3D. If required, ask IT to approve the plugin directory. Do not disable security settings.
6. Restart and test without `NETLOAD`. If automatic loading still fails, inspect the manifest and diagnostic output before rebuilding.

## Development status and limitations

- Manual DLL loading using `NETLOAD` has been confirmed. PowerShell XML validation passed; automatic loading remains unconfirmed.
- `WPTEST` has been successfully compiled and run in Civil 3D 2026.
- The updated `WETTEDPERIMETER` source has been successfully compiled and run in Civil 3D 2026.
- The tool requires feet-based drawing units and an alignment without station equations.
- The software checks reported TIN breakpoints and intermediate elevations, but these checks are not an exhaustive validation of all surface coverage or GIS topology. Inspect coincident boundaries and very narrow or irregular polygons.
- Data-referenced alignment sample line creation should be tested before a full-canal run.
- Results should be reviewed against the source data and Civil 3D section views before use in engineering seepage-loss calculations.

## References

- [Autodesk Civil 3D / Map 3D 2026 — Import SHP files](https://help.autodesk.com/view/MAP/2026/ENU/?guid=GUID-D65473F6-0B63-4F4E-A3B7-9B8EE8217B77)
- [Autodesk — Map 3D platform DLL location](https://www.autodesk.com/support/technical/article/caas/sfdcarticles/sfdcarticles/AutoCAD-Map-3D-path-location-for-platform-DLL-files.html)
- [Autodesk Developer Blog — MPolygon managed API](https://blog.autodesk.io/create-a-mpolygon-in-autocad-using-net/)
