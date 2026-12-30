// CanalTools: Civil 3D 2026, .NET 8/10 Windows x64.
// Add alongside Commands.cs and WettedPerimeterCommands.cs.
// Command: WETTEDPERIMETER
// Uses the same section-sampling and clipping approach as WPTEST.
// Native MAPIMPORT MPolygon and closed straight-segment LWPOLYLINE soil polygons.
// Object Data read-only; require feet, no station equations.
// The source polygon topology and OD are never modified.
// References: Map\ManagedMapApi.dll and AcMPolygonMGD.dll (Copy Local=False).
//
// The command calculates the wetted component connected to the alignment.
// It never modifies source surfaces, alignment geometry, or soil boundaries.
// Optional sample lines are created in a new group, in a separate transaction.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using Autodesk.Civil.DatabaseServices;
using HostMapApplicationServices = Autodesk.Gis.Map.HostMapApplicationServices;
using MapOD = Autodesk.Gis.Map.ObjectData;
using MapConstants = Autodesk.Gis.Map.Constants;
using MapValue = Autodesk.Gis.Map.Utilities.MapValue;
using AcPolyline = Autodesk.AutoCAD.DatabaseServices.Polyline;
using CivilEntity = Autodesk.Civil.DatabaseServices.Entity;

namespace CanalTools
{
    public class SoilWettedPerimeterCommands
    {
        // Length tolerances are in the user-confirmed feet-based drawing units.
        private const double StationTolerance = 0.01;
        private const double MergeTolerance = 0.0001;
        private const double PlanarTolerance = 0.00001;
        private const double RangeTolerance = 1e-7;
        private const double OffsetTolerance = 1e-7;
        private const double DepthTolerance = 1e-7;
        private const double LinearCheckTolerance = 0.001;
        private const double DefaultSwath = 30.0;
        private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

        [CommandMethod("WETTEDPERIMETER")]
        public void CalculateSoilBoundaryPerimeters()
        {
            var doc = Application.DocumentManager.MdiActiveDocument;
            if (doc == null)
                return;

            Editor ed = doc.Editor;
            Database db = doc.Database;

            try
            {
                ed.WriteMessage("\nWETTEDPERIMETER - canal soil boundary cross sections.");
                ed.WriteMessage("\nUse the canal-center alignment and synchronized TIN references.");

                ObjectId alignmentId = SelectEntity<Alignment>(
                    ed, "\nSelect canal centerline alignment: ", "Select a Civil 3D alignment.");
                if (alignmentId.IsNull) return;

                ObjectId canalId = SelectEntity<TinSurface>(
                    ed, "\nSelect canal TIN surface: ", "Select a Civil 3D TIN surface.");
                if (canalId.IsNull) return;
                ObjectId waterId = SelectEntity<TinSurface>(
                    ed, "\nSelect water TIN surface: ", "Select a Civil 3D TIN surface.");
                if (waterId.IsNull) return;
                if (canalId == waterId)
                    throw new InvalidOperationException("Select two different TIN surfaces.");

                if (AskYesNo(ed, "\nConfirm alignment and both TINs use feet horizontally and vertically, and all objects share the correct drawing CRS", false) != true)
                {
                    ed.WriteMessage("\nConfirm drawing units and coordinate transformation before running.");
                    return;
                }

                var selectionOptions = new PromptSelectionOptions
                {
                    MessageForAdding = "\nSelect imported soil polygons (include both sides of all crossings): "
                };
                var filter = new SelectionFilter(new[]
                {
                    new TypedValue((int)DxfCode.Start, "MPOLYGON,LWPOLYLINE")
                });
                PromptSelectionResult selected = ed.GetSelection(selectionOptions, filter);
                if (selected.Status != PromptStatus.OK) return;
                ObjectId[] boundaryIds = selected.Value.GetObjectIds().Distinct().ToArray();
                if (boundaryIds.Length == 0) return;

                MapOD.Tables tables = HostMapApplicationServices.Application.ActiveProject.ODTables;
                SoilSchema? schema = ChooseSchema(ed, tables);
                if (schema == null) return;
                bool? increasing = AskFlowDirection(ed);
                if (!increasing.HasValue) return;

                string alignmentName;
                string canalName;
                string waterName;
                double alignmentStart;
                double alignmentEnd;

                using (var tr = db.TransactionManager.StartTransaction())
                {
                    var alignment = (Alignment)tr.GetObject(alignmentId, OpenMode.ForRead);
                    var canal = (TinSurface)tr.GetObject(canalId, OpenMode.ForRead);
                    var water = (TinSurface)tr.GetObject(waterId, OpenMode.ForRead);

                    EnsureReferenceReady(alignment);
                    EnsureReferenceReady(canal);
                    EnsureReferenceReady(water);

                    // The project uses a new master alignment. This version deliberately rejects station equations to prevent
                    // ambiguity in station-range inputs, deduplication and labels.
                    if (alignment.StationEquations.Count > 0)
                        throw new InvalidOperationException(
                            "This version requires an alignment with no station equations.");

                    alignmentName = alignment.Name;
                    canalName = canal.Name;
                    waterName = water.Name;
                    alignmentStart = alignment.StartingStation;
                    alignmentEnd = alignment.EndingStation;
                    tr.Commit();
                }

                if (!double.IsFinite(alignmentStart) ||
                    !double.IsFinite(alignmentEnd) ||
                    alignmentEnd <= alignmentStart)
                    throw new InvalidOperationException("The alignment station range is invalid.");

                ed.WriteMessage($"\nAlignment: {alignmentName}");
                ed.WriteMessage($"\nAvailable station range: {N(alignmentStart)} to {N(alignmentEnd)}.");
                ed.WriteMessage("\nEnter stations as numbers without a plus sign, in drawing units.");

                double? startIn = AskDouble(ed, "\nStarting station", alignmentStart, false);
                if (!startIn.HasValue) return;
                double? endIn = AskDouble(ed, "\nEnding station", alignmentEnd, false);
                if (!endIn.HasValue) return;

                double start = startIn.Value;
                double end = endIn.Value;
                if (start < alignmentStart || end > alignmentEnd || end <= start)
                    throw new InvalidOperationException(
                        "Enter a valid increasing station range within the alignment extents.");

                // Both sides must reach beyond their waterlines while remaining
                // within both TINs. User-set widths work for all six canal DWGs.
                double? leftIn = AskDouble(ed, "\nLeft section width", DefaultSwath, true);
                if (!leftIn.HasValue) return;
                double? rightIn = AskDouble(ed, "\nRight section width", DefaultSwath, true);
                if (!rightIn.HasValue) return;
                double leftWidth = leftIn.Value;
                double rightWidth = rightIn.Value;

                bool? createLines = AskYesNo(
                    ed, "\nCreate sample lines for sections with valid hydraulics", false);
                if (!createLines.HasValue) return;

                string? csvPath = AskCsvPath(ed);
                if (csvPath == null) return;

                var rows = new List<BatchRow>();
                int rawHitCount;
                int uniqueCount;

                // Calculation uses a single read-only transaction. No surface
                // rebuild, Boolean, volume surface, or full TIN export is needed.
                using (var tr = db.TransactionManager.StartTransaction())
                {
                    var alignment = (Alignment)tr.GetObject(alignmentId, OpenMode.ForRead);
                    var canal = (TinSurface)tr.GetObject(canalId, OpenMode.ForRead);
                    var water = (TinSurface)tr.GetObject(waterId, OpenMode.ForRead);

                    ed.WriteMessage("\nReading selected soil polygons and Object Data...");
                    using MapOD.Table table = tables[schema.TableName];
                    List<SoilPolygon> polygons = ReadPolygons(tr, boundaryIds, table, schema);
                    ed.WriteMessage($"\n{polygons.Count} soil polygons read. Finding alignment contacts...");
                    // Collect all selected polygon contacts, including beyond the requested
                    // reach, so adjacent-soil probes do not step over a nearby boundary.
                    var hits = FindBoundaryHits(alignment, polygons);
                    rawHitCount = hits.Count;
                    List<Crossing> crossings = MergeCrossings(hits);
                    var inRange = crossings.Select((c, i) => (c, i))
                        .Where(x => x.c.Station >= start - RangeTolerance &&
                                    x.c.Station <= end + RangeTolerance).ToList();
                    uniqueCount = inRange.Count;
                    ed.WriteMessage($"\n{rawHitCount} raw contacts across selection; {uniqueCount} unique stations in range.");
                    if (uniqueCount == 0)
                        ed.WriteMessage("\nNo crossings in range. Check soil coverage, station range and CRS. A header-only CSV will be saved.");

                    // Probe immediately adjacent to the contact, limited by the
                    // next known boundary so narrow polygons are not skipped.
                    // Polygon attributes and bounding boxes are already cached.
                    SoilSide Adjacent(int i, int direction)
                    {
                        double station = crossings[i].Station;
                        const double maxProbe = 1.0;
                        double lo = direction < 0
                            ? Math.Max(station - maxProbe, i == 0 ? alignmentStart : crossings[i - 1].Station)
                            : station;
                        double hi = direction > 0
                            ? Math.Min(station + maxProbe, i == crossings.Count - 1 ? alignmentEnd : crossings[i + 1].Station)
                            : station;
                        return ProbeInterval(alignment, polygons, lo, hi);
                    }

                    int index = 0;
                    foreach (var item in inRange)
                    {
                        index++;
                        Crossing crossing = item.c;
                        var row = new BatchRow(crossing);
                        rows.Add(row);
                        row.StationLabel = alignment.GetStationStringWithEquations(crossing.Station);

                        SoilSide before = Adjacent(item.i, -1);
                        SoilSide after = Adjacent(item.i, 1);
                        row.Upstream = increasing.Value ? before : after;
                        row.Downstream = increasing.Value ? after : before;
                        row.SoilReason = JoinIssues(
                            row.Upstream.Issue.Length == 0 ? "" : "Upstream: " + row.Upstream.Issue,
                            row.Downstream.Issue.Length == 0 ? "" : "Downstream: " + row.Downstream.Issue);
                        bool samePolygon = before.Polygon != null &&
                            after.Polygon != null && before.Polygon.Handle == after.Polygon.Handle;
                        if (samePolygon)
                        {
                            row.SoilReason = JoinIssues(row.SoilReason, "No soil transition (tangency or duplicate contact)");
                            row.GeometryStatus = "NOT_CALCULATED";
                            row.Reason = "Same polygon on both sides; not a confirmed crossing.";
                            continue;
                        }

                        // TIN/surface failures remain rows with blank hydraulics.
                        try
                        {
                            row.Geometry = BuildSection(alignment, crossing.Station, leftWidth, rightWidth);
                            row.Measurement = Measure(canal, water, row.Geometry);
                            row.GeometryStatus = "OK";
                            ed.WriteMessage($"\n[{index}/{uniqueCount}] {row.StationLabel}: WP {N(row.Measurement.Perimeter)} ft" +
                                (row.SoilReason.Length > 0 ? " (soil REVIEW)" : ""));
                        }
                        catch (System.Exception ex)
                        {
                            row.GeometryStatus = "REVIEW";
                            row.Reason = ex.Message;
                            row.Measurement = null;
                            ed.WriteMessage($"\n[{index}/{uniqueCount}] {row.StationLabel}: REVIEW - {row.Reason}");
                        }
                    }
                    // Order downstream, preserving actual alignment station values.
                    if (!increasing.Value) rows.Reverse();
                    // Next exported confirmed/non-tangent contact in this drawing only.
                    BatchRow? next = null;
                    for (int i = rows.Count - 1; i >= 0; i--)
                    {
                        if (rows[i].GeometryStatus == "NOT_CALCULATED") continue;
                        if (next != null)
                            rows[i].DistanceToNext = Math.Abs(next.Crossing.Station - rows[i].Crossing.Station);
                        next = rows[i];
                    }

                    tr.Commit();
                }

                int validCount = rows.Count(r => r.GeometryStatus == "OK");
                int reviewCount = rows.Count(r => r.Status != "OK");
                ed.WriteMessage(
                    $"\n\nWETTEDPERIMETER complete: {validCount} hydraulic calculations, {reviewCount} rows requiring review.");

                // Write CSV before optional drawing changes. A failed save or
                // existing destination cannot produce a partially written file.
                if (csvPath != null)
                {
                    try
                    {
                        WriteCsv(csvPath, Path.GetFileName(doc.Name), alignmentName,
                            canalName, waterName, leftWidth, rightWidth, schema, increasing.Value, rows);
                        ed.WriteMessage($"\nCSV saved: {csvPath}");
                    }
                    catch (System.Exception ex)
                    {
                        ed.WriteMessage($"\nCSV NOT SAVED: {ex.Message}");
                        ed.WriteMessage("\nNo sample lines were created. Correct the output path and rerun.");
                        return;
                    }
                }

                // All optional sample lines are created together. If anything
                // fails (e.g., a reference or style issue), the transaction rolls
                // back without changing the calculation or saved CSV.
                if (createLines.Value && validCount > 0)
                {
                    try
                    {
                        string name = CreateSampleLines(
                            db, alignmentId, canalId, waterId, rows);
                        ed.WriteMessage(
                            $"\nCreated {validCount} sample lines in group: {name}");
                        ed.WriteMessage(
                            "\nBoth selected TIN surfaces are enabled as section sources.");
                    }
                    catch (System.Exception ex)
                    {
                        ed.WriteMessage(
                            $"\nSAMPLE LINES NOT CREATED: {ex.Message}");
                        ed.WriteMessage(
                            "\nThe calculation and any saved CSV are still available.");
                    }
                }
                else if (createLines.Value)
                {
                    ed.WriteMessage("\nNo sample lines created because no section passed the checks.");
                }

                ed.WriteMessage(
                    "\nReview flagged stations and spot-check results against Civil 3D section views.");
                ed.WriteMessage(
                    "\nReported lengths and elevations use the confirmed feet-based drawing units.");
            }
            catch (System.Exception ex)
            {
                ed.WriteMessage($"\nWETTEDPERIMETER stopped: {ex.Message}");
            }
        }

        private static ObjectId SelectEntity<T>(Editor ed, string prompt, string reject)
            where T : Autodesk.AutoCAD.DatabaseServices.Entity
        {
            var options = new PromptEntityOptions(prompt);
            options.SetRejectMessage("\n" + reject);
            options.AddAllowedClass(typeof(T), true);
            var result = ed.GetEntity(options);
            return result.Status == PromptStatus.OK ? result.ObjectId : ObjectId.Null;
        }

        private static void EnsureReferenceReady(CivilEntity entity)
        {
            if (entity.IsReferenceObject &&
                (!entity.IsReferenceValid || entity.IsReferenceStale))
            {
                throw new InvalidOperationException(
                    $"The referenced object '{entity.Name}' is invalid or stale. " +
                    "Resolve and synchronize the Civil 3D data reference before running.");
            }
        }

        private static double? AskDouble(
            Editor ed, string prompt, double defaultValue, bool positive)
        {
            var options = new PromptDoubleOptions(prompt + ": ")
            {
                AllowNone = true,
                AllowZero = !positive,
                AllowNegative = !positive,
                DefaultValue = defaultValue,
                UseDefaultValue = true
            };
            PromptDoubleResult result = ed.GetDouble(options);
            if (result.Status == PromptStatus.None)
                return defaultValue;
            if (result.Status != PromptStatus.OK)
                return null;

            if (!double.IsFinite(result.Value) || (positive && result.Value <= OffsetTolerance))
                throw new InvalidOperationException("Enter a finite, valid numeric value.");
            return result.Value;
        }

        private static bool? AskYesNo(Editor ed, string prompt, bool defaultYes)
        {
            var options = new PromptKeywordOptions(prompt)
            {
                AllowNone = true
            };
            options.Keywords.Add("Yes");
            options.Keywords.Add("No");
            options.Keywords.Default = defaultYes ? "Yes" : "No";
            PromptResult result = ed.GetKeywords(options);
            if (result.Status == PromptStatus.None)
                return defaultYes;
            if (result.Status != PromptStatus.OK)
                return null;
            return string.Equals(result.StringResult, "Yes", StringComparison.OrdinalIgnoreCase);
        }

        private static string? AskCsvPath(Editor ed)
        {
            while (true)
            {
                var options = new PromptSaveFileOptions("\nSave wetted perimeter CSV: ")
                {
                    Filter = "CSV files (*.csv)|*.csv"
                };
                PromptFileNameResult result = ed.GetFileNameForSave(options);
                if (result.Status != PromptStatus.OK)
                    return null;

                string path = Path.GetFullPath(result.StringResult);
                if (!string.Equals(Path.GetExtension(path), ".csv", StringComparison.OrdinalIgnoreCase))
                    path = Path.ChangeExtension(path, ".csv");

                if (File.Exists(path))
                {
                    ed.WriteMessage("\nChoose a new CSV filename. Existing result files are not overwritten.");
                    continue;
                }

                string? folder = Path.GetDirectoryName(path);
                if (folder == null || !Directory.Exists(folder))
                    throw new InvalidOperationException("The selected output folder does not exist.");

                return path;
            }
        }

        private sealed record SoilSchema(string TableName, int RateIndex, string RateField,
            int ClassIndex, string ClassField, string Units);

        private static SoilSchema? ChooseSchema(Editor ed, MapOD.Tables tables)
        {
            var names = new List<string>();
            foreach (string name in tables.GetTableNames()) names.Add(name);
            if (names.Count == 0)
                throw new InvalidOperationException("No Map Object Data tables. MAPIMPORT with Create Object Data enabled.");
            names.Sort(StringComparer.OrdinalIgnoreCase);
            ed.WriteMessage("\nObject Data tables:");
            for (int i = 0; i < names.Count; i++) ed.WriteMessage($"\n  {i + 1}: {names[i]}");
            int? tableNumber = AskIndex(ed, "\nSelect Object Data table number", names.Count, false);
            if (!tableNumber.HasValue) return null;
            string nameChosen = names[tableNumber.Value - 1];
            using MapOD.Table table = tables[nameChosen];
            MapOD.FieldDefinitions fields = table.FieldDefinitions;
            var fieldNames = new List<string>();
            ed.WriteMessage($"\nFields in {nameChosen}:");
            for (int i = 0; i < fields.Count; i++)
            {
                string name = fields[i].Name;
                fieldNames.Add(name);
                ed.WriteMessage($"\n  {i + 1}: {name}");
            }
            if (fieldNames.Count == 0) throw new InvalidOperationException("Object Data table has no fields.");
            int? rate = AskIndex(ed, "\nSelect infiltration rate field number", fieldNames.Count, false);
            if (!rate.HasValue) return null;
            int? classification = AskIndex(ed, "\nSelect soil classification field number (0 = none)", fieldNames.Count, true);
            if (!classification.HasValue) return null;
            var unitsPrompt = new PromptStringOptions("\nEnter infiltration rate units exactly as documented (e.g. in/hr; UNKNOWN if unconfirmed): ")
            { AllowSpaces = true };
            var u = ed.GetString(unitsPrompt);
            if (u.Status != PromptStatus.OK) return null;
            string units = u.StringResult.Trim();
            if (units.Length == 0) units = "UNKNOWN";
            return new SoilSchema(nameChosen, rate.Value - 1, fieldNames[rate.Value - 1],
                classification.Value - 1, classification.Value == 0 ? "" : fieldNames[classification.Value - 1], units);
        }

        private static int? AskIndex(Editor ed, string prompt, int max, bool allowZero)
        {
            var options = new PromptIntegerOptions(prompt + ": ")
            { AllowNone = false, AllowNegative = false, AllowZero = allowZero,
                LowerLimit = allowZero ? 0 : 1, UpperLimit = max };
            PromptIntegerResult result = ed.GetInteger(options);
            return result.Status == PromptStatus.OK ? result.Value : null;
        }

        private static bool? AskFlowDirection(Editor ed)
        {
            var options = new PromptKeywordOptions("\nActual canal flow direction relative to alignment stations")
            { AllowNone = false };
            options.Keywords.Add("Increasing");
            options.Keywords.Add("Decreasing");
            var result = ed.GetKeywords(options);
            return result.Status == PromptStatus.OK
                ? string.Equals(result.StringResult, "Increasing", StringComparison.OrdinalIgnoreCase) : null;
        }

        private sealed record SoilPolygon(string Handle, string Layer, List<Point2d[]> Rings,
            double MinX, double MinY, double MaxX, double MaxY,
            double? Rate, string? Classification, string AttributeIssue);
        private sealed record SoilSide(SoilPolygon? Polygon, string Issue);

        private static string JoinIssues(params string[] issues) =>
            string.Join("; ", issues.Where(x => !string.IsNullOrWhiteSpace(x)));

        private static List<SoilPolygon> ReadPolygons(Transaction tr, ObjectId[] ids,
            MapOD.Table table, SoilSchema schema)
        {
            var result = new List<SoilPolygon>();
            foreach (var id in ids)
            {
                var entity = (Autodesk.AutoCAD.DatabaseServices.Entity)tr.GetObject(id, OpenMode.ForRead);
                string handle = entity.Handle.ToString();
                var rings = new List<Point2d[]>();
                // Only GIS straight-edged planar polygons in WCS XY are accepted.
                // Preserve original MPOLYGON loops (including holes and islands).
                if (entity is MPolygon mp)
                {
                    ValidatePlane(mp.Normal, mp.Elevation, handle);
                    for (int j = 0; j < mp.NumMPolygonLoops; j++)
                    {
                        MPolygonLoop loop = mp.GetMPolygonLoopAt(j);
                        var vertices = new List<Point2d>();
                        for (int k = 0; k < loop.Count; k++)
                        {
                            BulgeVertex v = loop[k];
                            if (Math.Abs(v.Bulge) > 1e-12)
                                throw new InvalidOperationException($"Soil polygon {handle} contains curved edges.");
                            vertices.Add(v.Vertex);
                        }
                        rings.Add(CleanRing(vertices, handle));
                    }
                }
                else if (entity is AcPolyline pl)
                {
                    ValidatePlane(pl.Normal, pl.Elevation, handle);
                    if (!pl.Closed) throw new InvalidOperationException($"Soil polyline {handle} is open.");
                    var vertices = new List<Point2d>();
                    for (int j = 0; j < pl.NumberOfVertices; j++)
                    {
                        if (Math.Abs(pl.GetBulgeAt(j)) > 1e-12)
                            throw new InvalidOperationException($"Soil polygon {handle} contains curved edges.");
                        vertices.Add(pl.GetPoint2dAt(j));
                    }
                    rings.Add(CleanRing(vertices, handle));
                }
                else throw new InvalidOperationException($"Unsupported soil object {handle}.");

                if (rings.Count == 0) throw new InvalidOperationException($"Soil polygon {handle} has no rings.");
                var points = rings.SelectMany(r => r).ToArray();
                double minX = points.Min(q => q.X), maxX = points.Max(q => q.X);
                double minY = points.Min(q => q.Y), maxY = points.Max(q => q.Y);
                // Verify the extracted ring coordinates against actual entity extents
                // to catch OCS offsets, unexpected transforms or invalid polygon geometry.
                Extents3d ext = entity.GeometricExtents;
                if (Math.Abs(ext.MinPoint.X - minX) > StationTolerance ||
                    Math.Abs(ext.MaxPoint.X - maxX) > StationTolerance ||
                    Math.Abs(ext.MinPoint.Y - minY) > StationTolerance ||
                    Math.Abs(ext.MaxPoint.Y - maxY) > StationTolerance)
                    throw new InvalidOperationException($"Soil polygon {handle} ring coordinates do not match entity extents. Check native planar import.");

                double? rate = null;
                string? classification = null;
                string issue = "";
                try
                {
                    using MapOD.Records records = table.GetObjectTableRecords(0u, id,
                        MapConstants.OpenMode.OpenForRead, true);
                    if (records.Count != 1)
                        issue = records.Count == 0 ? "No Object Data record on polygon" :
                            $"Ambiguous Object Data: {records.Count} records on polygon";
                    else
                    {
                        MapOD.Record record = records[0];
                        if (schema.RateIndex >= record.Count ||
                            (schema.ClassIndex >= 0 && schema.ClassIndex >= record.Count))
                            issue = "Object Data record does not match selected schema";
                        else
                        {
                            string? raw = ReadMapValue(record[schema.RateIndex]);
                            if (double.TryParse(raw, NumberStyles.Float, Invariant, out double value)
                                && double.IsFinite(value) && value >= 0)
                                rate = value;
                            else issue = "Missing, nonnumeric, negative or unsupported infiltration rate";
                            if (schema.ClassIndex >= 0)
                            {
                                classification = ReadMapValue(record[schema.ClassIndex]);
                                if (string.IsNullOrWhiteSpace(classification))
                                    issue = JoinIssues(issue, "Missing soil classification");
                            }
                        }
                    }
                }
                catch (System.Exception ex)
                {
                    rate = null; classification = null;
                    issue = "Object Data read failed: " + ex.Message;
                }
                if (string.Equals(schema.Units, "UNKNOWN", StringComparison.OrdinalIgnoreCase))
                    issue = JoinIssues(issue, "Infiltration units not confirmed");
                result.Add(new SoilPolygon(handle, entity.Layer, rings, minX, minY, maxX, maxY, rate, classification, issue));
            }
            return result;
        }

        private static string? ReadMapValue(MapValue value)
        {
            // Use the actual OD value type, not an assumed DBF schema.
            return value.Type switch
            {
                MapConstants.DataType.Integer => value.Int32Value.ToString(Invariant),
                MapConstants.DataType.Real => value.DoubleValue.ToString("G17", Invariant),
                MapConstants.DataType.Character => value.StrValue?.Trim(),
                _ => null
            };
        }

        private static void ValidatePlane(Vector3d normal, double elevation, string handle)
        {
            if (Math.Abs(elevation) > PlanarTolerance || Math.Abs(normal.X) > PlanarTolerance ||
                Math.Abs(normal.Y) > PlanarTolerance || Math.Abs(normal.Z - 1) > PlanarTolerance)
                throw new InvalidOperationException($"Soil polygon {handle} is not in the WCS XY plane at elevation zero.");
        }

        private static Point2d[] CleanRing(List<Point2d> vertices, string handle)
        {
            var clean = new List<Point2d>();
            foreach (Point2d q in vertices)
            {
                if (!double.IsFinite(q.X) || !double.IsFinite(q.Y))
                    throw new InvalidOperationException($"Soil polygon {handle} has non-finite coordinates.");
                if (clean.Count == 0 || q.GetDistanceTo(clean[^1]) > PlanarTolerance) clean.Add(q);
            }
            if (clean.Count > 1 && clean[0].GetDistanceTo(clean[^1]) <= PlanarTolerance)
                clean.RemoveAt(clean.Count - 1);
            if (clean.Count < 3) throw new InvalidOperationException($"Soil polygon {handle} has a degenerate ring.");
            return clean.ToArray();
        }

        private static List<BoundaryHit> FindBoundaryHits(Alignment alignment, List<SoilPolygon> polygons)
        {
            var hits = new List<BoundaryHit>();
            foreach (SoilPolygon polygon in polygons)
            {
                foreach (Point2d[] ring in polygon.Rings)
                {
                    // Transient closed 2D curve for exact native alignment intersection.
                    // It is never added to the database; MPOLYGON and OD remain intact.
                    using var boundary = new AcPolyline(ring.Length);
                    for (int i = 0; i < ring.Length; i++)
                        boundary.AddVertexAt(i, ring[i], 0, 0, 0);
                    boundary.Closed = true;
                    var intersections = new Point3dCollection();
                    try
                    {
                        alignment.IntersectWith(boundary, Intersect.OnBothOperands,
                            intersections, IntPtr.Zero, IntPtr.Zero);
                    }
                    catch (System.Exception ex)
                    {
                        throw new InvalidOperationException($"Cannot intersect soil polygon {polygon.Handle}: {ex.Message}", ex);
                    }
                    foreach (Point3d point in intersections)
                    {
                        if (!double.IsFinite(point.X) || !double.IsFinite(point.Y))
                            throw new InvalidOperationException($"Non-finite intersection on polygon {polygon.Handle}.");
                        double station = 0.0, offset = 0.0;
                        alignment.StationOffset(point.X, point.Y, ref station, ref offset);
                        if (!double.IsFinite(station) || !double.IsFinite(offset) || Math.Abs(offset) > StationTolerance)
                            throw new InvalidOperationException($"Intersection did not resolve on alignment for polygon {polygon.Handle}.");
                        if (station < alignment.StartingStation && alignment.StartingStation - station <= StationTolerance)
                            station = alignment.StartingStation;
                        if (station > alignment.EndingStation && station - alignment.EndingStation <= StationTolerance)
                            station = alignment.EndingStation;
                        if (station < alignment.StartingStation || station > alignment.EndingStation)
                            throw new InvalidOperationException($"Intersection outside alignment extents for polygon {polygon.Handle}.");
                        Point3d center = AtStation(alignment, station, 0);
                        if (HorizontalDistance(center, point) > StationTolerance ||
                            HorizontalDistance(boundary.GetClosestPointTo(center, false), center) > StationTolerance)
                            throw new InvalidOperationException($"Intersection verification failed on polygon {polygon.Handle}.");
                        // True tangencies and boundary-running intervals are checked
                        // separately using both adjacent interval probes.
                        hits.Add(new BoundaryHit(station, center, polygon.Handle, polygon.Layer));
                    }
                }
            }
            return hits;
        }

        private static SoilSide ProbeInterval(Alignment alignment, List<SoilPolygon> polygons,
            double lo, double hi)
        {
            double span = hi - lo;
            if (span <= MergeTolerance)
                return new SoilSide(null, "No sufficient alignment interval for adjacent soil");
            // All boundary contacts are included before reach filtering. Sample
            // three interior positions in the adjacent interval (at most 1 ft).
            // Invalid topology, gaps, overlaps, or running along an edge are flagged.
            SoilPolygon? chosen = null;
            foreach (double f in new[] { 0.2, 0.5, 0.8 })
            {
                Point3d point = AtStation(alignment, lo + span * f, 0);
                var matches = new List<SoilPolygon>();
                foreach (SoilPolygon polygon in polygons)
                {
                    if (point.X < polygon.MinX - PlanarTolerance || point.X > polygon.MaxX + PlanarTolerance ||
                        point.Y < polygon.MinY - PlanarTolerance || point.Y > polygon.MaxY + PlanarTolerance)
                        continue;
                    int state = Contains(polygon, point.X, point.Y);
                    if (state == -1) return new SoilSide(null, "Alignment follows or touches a soil boundary within probe interval");
                    if (state == 1) matches.Add(polygon);
                }
                if (matches.Count == 0)
                    return new SoilSide(null, "No selected soil polygon covers the adjacent interval");
                if (matches.Count > 1)
                    return new SoilSide(null, "Overlapping soil polygons: " + string.Join(";", matches.Select(p => p.Handle)));
                if (chosen != null && chosen.Handle != matches[0].Handle)
                    return new SoilSide(null, "Inconsistent soil across interval; check missing contacts/topology");
                chosen = matches[0];
            }
            return new SoilSide(chosen, chosen?.AttributeIssue ?? "No soil polygon identified");
        }

        // 0 outside, 1 inside, -1 on edge. Even/odd parity retains valid GIS holes/islands.
        private static int Contains(SoilPolygon polygon, double x, double y)
        {
            bool inside = false;
            foreach (Point2d[] ring in polygon.Rings)
            {
                for (int i = 0, j = ring.Length - 1; i < ring.Length; j = i++)
                {
                    Point2d a = ring[j], b = ring[i];
                    double dx = b.X - a.X, dy = b.Y - a.Y;
                    double len2 = dx * dx + dy * dy;
                    if (len2 > 0)
                    {
                        double t = Math.Clamp(((x - a.X) * dx + (y - a.Y) * dy) / len2, 0, 1);
                        double ex = x - a.X - t * dx, ey = y - a.Y - t * dy;
                        if (ex * ex + ey * ey <= PlanarTolerance * PlanarTolerance) return -1;
                    }
                    if ((a.Y > y) != (b.Y > y) && x < a.X + (y - a.Y) * dx / dy)
                        inside = !inside;
                }
            }
            return inside ? 1 : 0;
        }

        private static List<Crossing> MergeCrossings(List<BoundaryHit> hits)
        {
            var result = new List<Crossing>();
            foreach (BoundaryHit hit in hits.OrderBy(h => h.Station))
            {
                Crossing? current = result.Count == 0 ? null : result[result.Count - 1];

                // A shared polygon edge is normally returned twice. Merge only
                // contacts within the stated station tolerance of the first
                // station in the group, retaining every source handle/layer.
                if (current == null ||
                    Math.Abs(hit.Station - current.Station) > MergeTolerance)
                {
                    current = new Crossing(hit.Station, hit.Center);
                    result.Add(current);
                }
                else if (HorizontalDistance(hit.Center, current.Center) > 2.0 * StationTolerance)
                {
                    throw new InvalidOperationException(
                        $"Ambiguous contacts near station {N(hit.Station)}.");
                }

                current.Handles.Add(hit.Handle);
                current.Layers.Add(hit.Layer);
                current.ContactCount++;
            }
            return result;
        }

        private static Point3d AtStation(Alignment alignment, double station, double offset)
        {
            double x = 0.0;
            double y = 0.0;
            alignment.PointLocation(station, offset, ref x, ref y);
            if (!double.IsFinite(x) || !double.IsFinite(y))
                throw new InvalidOperationException("The alignment returned non-finite coordinates.");
            return new Point3d(x, y, 0.0);
        }

        private static double HorizontalDistance(Point3d a, Point3d b)
        {
            double dx = a.X - b.X;
            double dy = a.Y - b.Y;
            return Math.Sqrt(dx * dx + dy * dy);
        }

        private static SectionGeometry BuildSection(
            Alignment alignment, double station, double leftWidth, double rightWidth)
        {
            Point3d left = AtStation(alignment, station, -leftWidth);
            Point3d center = AtStation(alignment, station, 0.0);
            Point3d right = AtStation(alignment, station, rightWidth);
            var line = new SectionLine(left, right);
            double seed = line.Project(center);

            // Ensure the alignment produced a true straight cross section
            // through the center at the requested left/right offset.
            // Sharp PI geometry or ambiguous alignment points are flagged.
            if (seed <= OffsetTolerance ||
                seed >= line.Length - OffsetTolerance ||
                HorizontalDistance(line.PointAt(seed), center) > StationTolerance ||
                Math.Abs(seed - leftWidth) > StationTolerance ||
                Math.Abs(line.Length - seed - rightWidth) > StationTolerance)
            {
                throw new InvalidOperationException(
                    "The alignment offsets did not form a straight cross section at this station.");
            }

            return new SectionGeometry(left, center, right, line, seed);
        }

        private static Measurement Measure(TinSurface canal, TinSurface water, SectionGeometry geometry)
        {
            SectionLine section = geometry.Line;
            double seedOffset = geometry.SeedOffset;
            List<double> offsets = GetOffsets(canal, water, section, seedOffset);
            int seedIndex = offsets.IndexOf(seedOffset);
            if (seedIndex < 0)
                throw new InvalidOperationException("Unable to locate the canal center on the sampled section.");

            var cache = new Dictionary<double, ElevationPair>();
            ElevationPair At(double offset)
            {
                if (cache.TryGetValue(offset, out ElevationPair found))
                    return found;

                Point3d p = section.PointAt(offset);
                var value = new ElevationPair(
                    canal.FindElevationAtXY(p.X, p.Y),
                    water.FindElevationAtXY(p.X, p.Y));

                if (!double.IsFinite(value.Ground) || !double.IsFinite(value.Water))
                    throw new InvalidOperationException("A TIN returned a non-finite elevation.");

                cache[offset] = value;
                return value;
            }

            ElevationPair center = At(seedOffset);
            if (center.Depth <= DepthTolerance)
                throw new InvalidOperationException(
                    "The alignment center is dry or on the waterline. Check the alignment and water elevation.");

            BankResult leftBank = WalkToBank(offsets, seedIndex, -1, At);
            BankResult rightBank = WalkToBank(offsets, seedIndex, 1, At);
            double perimeter = leftBank.Length + rightBank.Length;
            double topWidth = rightBank.Offset - leftBank.Offset;

            if (!double.IsFinite(perimeter) || !double.IsFinite(topWidth) ||
                perimeter <= 0.0 || topWidth <= 0.0)
                throw new InvalidOperationException("The section calculation returned an invalid length.");

            // Any connected 3D cross-section perimeter must be no shorter
            // than its horizontal top width.
            if (perimeter + LinearCheckTolerance < topWidth)
                throw new InvalidOperationException("Calculated perimeter is shorter than its top width.");

            if (!double.IsFinite(leftBank.Area + rightBank.Area))
                throw new InvalidOperationException("Non-finite cross-sectional flow area.");
            return new Measurement(
                perimeter, topWidth, center.Depth,
                leftBank.Area + rightBank.Area,
                Math.Max(leftBank.MaxDepth, rightBank.MaxDepth), center.Water,
                section.PointAt(leftBank.Offset), section.PointAt(rightBank.Offset));
        }

        private static string CreateSampleLines(
            Database db, ObjectId alignmentId, ObjectId canalId, ObjectId waterId,
            List<BatchRow> rows)
        {
            string groupName = "WP_Soil_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff", Invariant);
            using var tr = db.TransactionManager.StartTransaction();

            // Create a local child group. Never edit alignment geometry or
            // try to upgrade a read-only data reference for write.
            _ = (Alignment)tr.GetObject(alignmentId, OpenMode.ForRead);
            ObjectId groupId = SampleLineGroup.Create(groupName, alignmentId);
            var group = (SampleLineGroup)tr.GetObject(groupId, OpenMode.ForWrite);

            int index = 0;
            foreach (BatchRow row in rows)
            {
                if (row.GeometryStatus != "OK" || row.Geometry == null)
                    continue;

                index++;
                SectionGeometry g = row.Geometry;
                var points = new Point2dCollection();
                points.Add(new Point2d(g.Left.X, g.Left.Y));
                points.Add(new Point2d(g.Right.X, g.Right.Y));
                ObjectId lineId = SampleLine.Create(
                    $"WP-{index:D4}", groupId, points);
                var sampleLine = (SampleLine)tr.GetObject(lineId, OpenMode.ForRead);
                if (Math.Abs(sampleLine.Station - row.Crossing.Station) > StationTolerance)
                {
                    throw new InvalidOperationException(
                        $"Sample line station did not match calculated station {N(row.Crossing.Station)}.");
                }
            }

            bool foundCanal = false;
            bool foundWater = false;
            foreach (SectionSource source in group.GetSectionSources())
            {
                bool isCanal = source.SourceId == canalId;
                bool isWater = source.SourceId == waterId;
                bool use = isCanal || isWater;
                if (source.IsSampled != use)
                    source.IsSampled = use;

                foundCanal |= isCanal;
                foundWater |= isWater;
            }

            if (!foundCanal || !foundWater)
                throw new InvalidOperationException(
                    "Both selected TIN surfaces must be available as local section sources.");

            tr.Commit();
            return groupName;
        }

        private static void WriteCsv(
            string path, string drawing, string alignment, string canal, string water,
            double leftWidth, double rightWidth, SoilSchema schema, bool increasing, List<BatchRow> rows)
        {
            // Write beside the destination, then move into place without
            // overwriting another file. Delete only our private temporary file.
            string folder = Path.GetDirectoryName(path)
                ?? throw new InvalidOperationException("CSV output folder is invalid.");
            string temp = Path.Combine(folder, ".wp_" + Guid.NewGuid().ToString("N") + ".tmp");

            bool madeTemp = false;
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
                {
                    madeTemp = true;
                    using var writer = new StreamWriter(stream, new UTF8Encoding(true));
                    writer.WriteLine(
                        "drawing,alignment,canal_surface,water_surface,station_label,station," +
                        "center_easting,center_northing,wetted_perimeter_ft," +
                        "upstream_infiltration_rate,downstream_infiltration_rate," +
                        "upstream_soil_class,downstream_soil_class,infiltration_units," +
                        "status,geometry_status,geometry_review_reason,soil_status,soil_review_reason," +
                        "flow_area_sqft,max_depth_ft,center_water_elevation_ft,water_width_ft," +
                        "distance_to_next_cross_section_ft,center_depth_ft," +
                        "left_waterline_easting,left_waterline_northing,right_waterline_easting,right_waterline_northing," +
                        "left_section_width_ft,right_section_width_ft,flow_direction," +
                        "od_table,infiltration_field,classification_field,upstream_polygon_handle,downstream_polygon_handle," +
                        "boundary_contact_count,boundary_handles,boundary_layers");
                    foreach (BatchRow row in rows)
                    {
                        Crossing c = row.Crossing;
                        Measurement? m = row.Measurement;
                        writer.WriteLine(string.Join(",", new[]
                        {
                            Txt(drawing), Txt(alignment), Txt(canal), Txt(water), Txt(row.StationLabel), N(c.Station),
                            N(c.Center.X), N(c.Center.Y), N(m?.Perimeter),
                            Rate(row.Upstream.Polygon?.Rate), Rate(row.Downstream.Polygon?.Rate),
                            Txt(row.Upstream.Polygon?.Classification), Txt(row.Downstream.Polygon?.Classification),
                            Txt(schema.Units), Txt(row.Status), Txt(row.GeometryStatus), Txt(row.Reason),
                            Txt(row.SoilReason.Length == 0 ? "OK" : "REVIEW"), Txt(row.SoilReason),
                            N(m?.Area), N(m?.MaxDepth), N(m?.CenterWaterElevation), N(m?.TopWidth),
                            N(row.DistanceToNext), N(m?.CenterDepth),
                            N(m?.LeftWaterline.X), N(m?.LeftWaterline.Y), N(m?.RightWaterline.X), N(m?.RightWaterline.Y),
                            N(leftWidth), N(rightWidth), Txt(increasing ? "Increasing station" : "Decreasing station"),
                            Txt(schema.TableName), Txt(schema.RateField), Txt(schema.ClassField),
                            Txt(row.Upstream.Polygon?.Handle), Txt(row.Downstream.Polygon?.Handle),
                            c.ContactCount.ToString(Invariant), Txt(string.Join(";", c.Handles)), Txt(string.Join(";", c.Layers))
                        }));
                    }
                }

                File.Move(temp, path, false);
                madeTemp = false;
            }
            finally
            {
                if (madeTemp && File.Exists(temp))
                {
                    try { File.Delete(temp); }
                    catch (System.Exception) { /* Preserve the original error. */ }
                }
            }
        }

        private static string Rate(double? value) =>
            value.HasValue ? value.Value.ToString("G17", Invariant) : "";

        private static string N(double value) =>
            value.ToString("0.000", Invariant);

        private static string N(double? value) =>
            value.HasValue ? N(value.Value) : "";

        private static string Txt(string? value)
        {
            string text = value ?? "";
            // Protect spreadsheet imports from accidental formula interpretation
            // of drawing names, layer names and other text supplied by CAD.
            string trimmed = text.TrimStart();
            if ((trimmed.Length > 0 && "=+-@".Contains(trimmed[0])) ||
                (text.Length > 0 && (text[0] == '\t' || text[0] == '\r' || text[0] == '\n')))
                text = "'" + text;

            return "\"" + text.Replace("\"", "\"\"") + "\"";
        }

        private sealed record BoundaryHit(
            double Station, Point3d Center, string Handle, string Layer);

        private sealed class Crossing
        {
            public double Station { get; }
            public Point3d Center { get; }
            public SortedSet<string> Handles { get; } = new(StringComparer.Ordinal);
            public SortedSet<string> Layers { get; } = new(StringComparer.OrdinalIgnoreCase);
            public int ContactCount { get; set; }

            public Crossing(double station, Point3d center)
            {
                Station = station;
                Center = center;
            }
        }

        private sealed class BatchRow
        {
            public Crossing Crossing { get; }
            public string StationLabel { get; set; } = "";
            public string GeometryStatus { get; set; } = "REVIEW";
            public string SoilReason { get; set; } = "";
            public string Status => GeometryStatus == "OK" && SoilReason.Length == 0 ? "OK" : "REVIEW";
            public SoilSide Upstream { get; set; } = new(null, "Not evaluated");
            public SoilSide Downstream { get; set; } = new(null, "Not evaluated");
            public double? DistanceToNext { get; set; }
            public string Reason { get; set; } = "";
            public SectionGeometry? Geometry { get; set; }
            public Measurement? Measurement { get; set; }

            public BatchRow(Crossing crossing) => Crossing = crossing;
        }

        private sealed record SectionGeometry(
            Point3d Left, Point3d Center, Point3d Right, SectionLine Line, double SeedOffset);

        private sealed record Measurement(
            double Perimeter, double TopWidth, double CenterDepth,
            double Area, double MaxDepth, double CenterWaterElevation,
            Point3d LeftWaterline, Point3d RightWaterline);

        // Calculation helpers below are carried forward from WPTEST.
        private static List<double> GetOffsets(
            TinSurface canal,
            TinSurface water,
            SectionLine section,
            double seedOffset)
        {
            var candidates = new List<double> { 0.0, seedOffset, section.Length };

            void AddSamples(TinSurface surface)
            {
                Point3dCollection points = surface.SampleElevations(
                    section.PointAt(0.0), section.PointAt(section.Length));

                if (points == null || points.Count == 0)
                    throw new InvalidOperationException(
                        $"No cross-section sample points were returned by {surface.Name}.");

                foreach (Point3d point in points)
                {
                    double s = section.Project(point);
                    if (double.IsFinite(s) &&
                        s >= -OffsetTolerance &&
                        s <= section.Length + OffsetTolerance)
                    {
                        candidates.Add(Math.Clamp(s, 0.0, section.Length));
                    }
                }
            }

            AddSamples(canal);
            AddSamples(water);
            candidates.Sort();

            // Deduplicate coincident TIN breaks without losing the seed point.
            // Treat sub-tolerance distances as numerical duplicates.
            var distinct = new List<double> { 0.0, seedOffset, section.Length };
            foreach (double s in candidates)
            {
                if (Math.Abs(s) <= OffsetTolerance ||
                    Math.Abs(s - seedOffset) <= OffsetTolerance ||
                    Math.Abs(s - section.Length) <= OffsetTolerance)
                    continue;

                // Candidates are already sorted; preserve only the first
                // candidate in a cluster of nearly coincident breakpoints.
                if (distinct.Count == 3 || s - distinct[distinct.Count - 1] > OffsetTolerance)
                    distinct.Add(s);
            }

            distinct.Sort();
            return distinct;
        }

        private static BankResult WalkToBank(
            IReadOnlyList<double> offsets,
            int seedIndex,
            int direction,
            Func<double, ElevationPair> at)
        {
            double length = 0.0;
            double area = 0.0;
            string side = direction < 0 ? "left" : "right";
            double innerOffset = offsets[seedIndex];
            ElevationPair inner = at(innerOffset);
            double maxDepth = inner.Depth;

            for (int i = seedIndex + direction;
                 i >= 0 && i < offsets.Count;
                 i += direction)
            {
                double outerOffset = offsets[i];
                ElevationPair outer = at(outerOffset);
                ElevationPair middle = at((innerOffset + outerOffset) / 2.0);

                // The TIN profiles must be piecewise linear between reported
                // breaks. Also verifies that both TINs exist at the midpoint.
                // This is a QA check, not an exhaustive proof of TIN coverage.
                if (Math.Abs(middle.Ground - (inner.Ground + outer.Ground) / 2.0) > LinearCheckTolerance ||
                    Math.Abs(middle.Water - (inner.Water + outer.Water) / 2.0) > LinearCheckTolerance)
                {
                    throw new InvalidOperationException(
                        $"Unexpected non-linear or incomplete TIN interval on the {side} side.");
                }

                double dx = Math.Abs(outerOffset - innerOffset);
                double dz = outer.Ground - inner.Ground;
                double segmentLength = Math.Sqrt(dx * dx + dz * dz);

                if (outer.Depth <= 0.0)
                {
                    // Depth varies linearly over this combined TIN interval.
                    double fraction = inner.Depth / (inner.Depth - outer.Depth);
                    fraction = Math.Clamp(fraction, 0.0, 1.0);
                    length += fraction * segmentLength;
                    area += 0.5 * inner.Depth * dx * fraction;
                    double bankOffset = innerOffset + fraction * (outerOffset - innerOffset);
                    return new BankResult(bankOffset, length, area, maxDepth);
                }

                length += segmentLength;
                area += 0.5 * (inner.Depth + outer.Depth) * dx;
                maxDepth = Math.Max(maxDepth, outer.Depth);
                innerOffset = outerOffset;
                inner = outer;
            }

            throw new InvalidOperationException(
                $"The {side} water-to-ground intersection was not found. " +
                "Extend the selected section beyond that bank.");
        }

        private readonly record struct ElevationPair(double Ground, double Water)
        {
            public double Depth => Water - Ground;
        }

        private readonly record struct BankResult(double Offset, double Length, double Area, double MaxDepth);

        private sealed class SectionLine
        {
            private readonly Point3d _start;
            private readonly double _ux;
            private readonly double _uy;
            public double Length { get; }

            public SectionLine(Point3d a, Point3d b)
            {
                _start = new Point3d(a.X, a.Y, 0.0);
                double dx = b.X - a.X;
                double dy = b.Y - a.Y;
                Length = Math.Sqrt(dx * dx + dy * dy);

                if (!double.IsFinite(Length) || Length <= OffsetTolerance)
                    throw new InvalidOperationException("The section ends are coincident.");

                _ux = dx / Length;
                _uy = dy / Length;
            }

            public double Project(Point3d p) =>
                (p.X - _start.X) * _ux + (p.Y - _start.Y) * _uy;

            public Point3d PointAt(double offset) =>
                new Point3d(_start.X + _ux * offset, _start.Y + _uy * offset, 0.0);
        }
    }
}
