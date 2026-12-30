using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using Autodesk.Civil.DatabaseServices;

namespace CanalTools
{
    /// <summary>
    /// First-stage, read-only wetted perimeter test for two TIN surfaces.
    /// Does not create sample lines, alter either surface, or export CSV.
    /// </summary>
    public class WettedPerimeterCommands
    {
        private const double OffsetTolerance = 1e-7;
        private const double DepthTolerance = 1e-7;
        private const double LinearCheckTolerance = 0.001;

        [CommandMethod("WPTEST")]
        public void TestWettedPerimeter()
        {
            var doc = Application.DocumentManager.MdiActiveDocument;
            if (doc == null)
                return;

            Editor ed = doc.Editor;

            try
            {
                ObjectId canalId = SelectTin(ed, "\nSelect canal TIN surface: ");
                if (canalId.IsNull)
                    return;

                ObjectId waterId = SelectTin(ed, "\nSelect water TIN surface: ");
                if (waterId.IsNull)
                    return;

                if (canalId == waterId)
                {
                    ed.WriteMessage("\nSelect two different TIN surfaces.");
                    return;
                }

                var left = ed.GetPoint("\nPick left end of cross section, beyond bank and within both TIN extents: ");
                if (left.Status != PromptStatus.OK)
                    return;

                var right = ed.GetPoint(new PromptPointOptions(
                    "\nPick right end of cross section, beyond bank and within both TIN extents: ")
                {
                    UseBasePoint = true,
                    BasePoint = left.Value
                });
                if (right.Status != PromptStatus.OK)
                    return;

                var seed = ed.GetPoint("\nPick a point in the main wetted canal, near the cross-section center: ");
                if (seed.Status != PromptStatus.OK)
                    return;

                // Convert picks to WCS and work only in the horizontal plane.
                Matrix3d ucs = ed.CurrentUserCoordinateSystem;
                var a = left.Value.TransformBy(ucs);
                var b = right.Value.TransformBy(ucs);
                var c = seed.Value.TransformBy(ucs);
                var section = new SectionLine(a, b);
                double seedOffset = section.Project(c);

                if (seedOffset <= OffsetTolerance ||
                    seedOffset >= section.Length - OffsetTolerance)
                {
                    ed.WriteMessage("\nThe selected wetted point must project between the two section ends.");
                    return;
                }

                using var tr = doc.Database.TransactionManager.StartTransaction();
                var canal = (TinSurface)tr.GetObject(canalId, OpenMode.ForRead);
                var water = (TinSurface)tr.GetObject(waterId, OpenMode.ForRead);

                ed.WriteMessage("\nSampling TIN surfaces along the selected cross section...");

                // Include every reported TIN break along either surface.
                // The union is necessary: the two triangulations differ.
                var offsets = GetOffsets(canal, water, section, seedOffset);
                int seedIndex = offsets.IndexOf(seedOffset);

                if (seedIndex < 0)
                    throw new InvalidOperationException("Unable to locate the projected canal point.");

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

                ElevationPair seedElevations = At(seedOffset);
                if (seedElevations.Depth <= DepthTolerance)
                {
                    ed.WriteMessage(
                        "\nNO RESULT: The selected canal point is dry or on the waterline. " +
                        "Pick a point within the main wetted channel.");
                    return;
                }

                BankResult leftBank = WalkToBank(offsets, seedIndex, -1, At);
                BankResult rightBank = WalkToBank(offsets, seedIndex, 1, At);
                double perimeter = leftBank.Length + rightBank.Length;
                double topWidth = rightBank.Offset - leftBank.Offset;
                Point3d lp = section.PointAt(leftBank.Offset);
                Point3d rp = section.PointAt(rightBank.Offset);

                ed.WriteMessage("\n\nWETTED PERIMETER TEST");
                ed.WriteMessage($"\nCanal surface: {canal.Name}");
                ed.WriteMessage($"\nWater surface: {water.Name}");
                ed.WriteMessage($"\nSelected channel-point depth: {seedElevations.Depth:F3}");
                ed.WriteMessage($"\nWetted perimeter: {perimeter:F3} drawing units");
                ed.WriteMessage($"\nWater top width: {topWidth:F3} drawing units");
                ed.WriteMessage($"\nLeft waterline WCS XY: {lp.X:F3}, {lp.Y:F3}");
                ed.WriteMessage($"\nRight waterline WCS XY: {rp.X:F3}, {rp.Y:F3}");
                ed.WriteMessage("\nNo drawing geometry or surfaces were changed. Verify this test against a section view.");
                tr.Commit();
            }
            catch (System.Exception ex)
            {
                // Surface sampling can fail outside visible TIN coverage or
                // where the chosen section cannot be evaluated. Do not issue
                // a partial result that might be mistaken for a full perimeter.
                ed.WriteMessage($"\nWPTEST - NO RESULT: {ex.Message}");
                ed.WriteMessage(
                    "\nCheck the section width, TIN coverage, and selected wetted point. " +
                    "Use a cross section that extends beyond both banks within both TINs.");
            }
        }

        private static ObjectId SelectTin(Editor ed, string prompt)
        {
            var options = new PromptEntityOptions(prompt);
            options.SetRejectMessage("\nSelect a Civil 3D TIN surface.");
            options.AddAllowedClass(typeof(TinSurface), true);
            PromptEntityResult result = ed.GetEntity(options);
            return result.Status == PromptStatus.OK
                ? result.ObjectId
                : ObjectId.Null;
        }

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
            string side = direction < 0 ? "left" : "right";
            double innerOffset = offsets[seedIndex];
            ElevationPair inner = at(innerOffset);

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
                    double bankOffset = innerOffset + fraction * (outerOffset - innerOffset);
                    return new BankResult(bankOffset, length);
                }

                length += segmentLength;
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

        private readonly record struct BankResult(double Offset, double Length);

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
