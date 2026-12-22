using System;
using System.Collections.Generic;
using System.Linq;
using TeklaMcp.Core.Geometry;
using TeklaMcp.Core.Models;
using TeklaMcp.Core.Structure;

namespace TeklaMcp.Core.Joints;

/// <summary>
/// tekla_notch_around: opening in a plate around a part running through it. The opening follows the crossing
/// part's own axis (tangent for a curved one), so a skew crossing keeps the gap all through the thickness.
/// </summary>
public static class NotchPlanner
{
    public static JointResult Plan(string plateGuid, string plateName, FaceSolid plate, string crossingName, FaceSolid crossing,
        PartCurveGeometry? curve, double gap, string shape, double ligament)
    {
        var r = new JointResult { Tool = "tekla_notch_around" };
        // The plate's two large faces.
        var faces = plate.Faces.Select(f => (f.Normal, f.Loops, Area: f.Loops.Max(l => SolidMath.LoopArea(l, f.Normal)))).OrderByDescending(f => f.Area).ToList();
        if (faces.Count < 2) throw new ArgumentException("The plate's solid has no faces.");
        var n = faces[0].Normal;
        var offsets = plate.Vertices.Select(v => Vec.Dot(v, n)).ToList();
        double top = offsets.Max(), bottom = offsets.Min(), thickness = top - bottom;
        var outline = faces[0].Loops.OrderByDescending(l => SolidMath.LoopArea(l, n)).First();
        if (thickness > 80 || thickness * thickness > faces[0].Area)
            throw new ArgumentException("Part " + plateName + " is not a flat plate (" + Math.Round(thickness) + " mm across its largest face).");
        var level = (top + bottom) / 2;

        var axis = n;
        Point3D at;
        var crossed = curve == null ? null : Crossing(curve, n, level, outline);
        if (crossed != null)
        {
            at = crossed.Value.At;
            axis = crossed.Value.Direction;
            if (Vec.Dot(axis, n) < 0) axis = Vec.Scale(axis, -1);
        }
        else
        {
            var mid = crossing.Section(Vec.Scale(n, level), n);
            if (mid.Count == 0) throw new ArgumentException(crossingName + " does not run through the plate " + plateName + ".");
            at = Vec.Scale(mid[0].Aggregate(new Point3D(), Vec.Add), 1.0 / mid[0].Count);
        }
        var cos = Vec.Dot(axis, n);
        if (cos < 0.17) throw new ArgumentException(crossingName + " runs nearly in the plate's plane (" + Math.Round(90 - Math.Acos(cos) * 180 / Math.PI) + "°): notch it by hand.");

        // Sections across the crossing part's axis, over the plate's thickness.
        var reach = thickness / 2 / cos;
        List<List<Point3D>>? loops = null;
        var frame = Frame2.Create(at, FitPlanner.InPlaneAxes(axis).X, axis);
        var all = new List<P2>();
        foreach (var d in new[] { 0, -reach, reach })
        {
            var cut = crossing.Section(Vec.Add(at, Vec.Scale(axis, d)), axis).Where(l => l.Min(p => Vec.Distance(p, at)) < 800).ToList();
            if (cut.Count == 0) continue;
            if (loops == null) { loops = cut; frame = PlateMath.SectionFrame(cut[0], axis); frame.O = at; }
            all.AddRange(cut[0].Select(frame.To));
        }
        if (loops == null) throw new ArgumentException(crossingName + " has no section at the plate.");
        // A curved part or a skew plate drifts across the thickness: grow the opening by that drift.
        var main = loops[0].Select(frame.To).ToList();
        var (mlo, mhi) = PlateMath.Bounds(main);
        var (alo, ahi) = PlateMath.Bounds(all);
        var drift = new[] { mlo.X - alo.X, mlo.Y - alo.Y, ahi.X - mhi.X, ahi.Y - mhi.Y }.Max();
        List<P2>? opening = null;
        if (shape == "profile")
        {
            opening = PlateMath.Offset(main, gap + Math.Max(0, drift));
            if (opening == null) r.Warnings.Add("Le contour du profil décalé du jeu se recoupe : ouverture rectangulaire à la place.");
        }
        var box = opening == null;
        if (opening == null) opening = PlateMath.Rect(new P2(alo.X - gap, alo.Y - gap), new P2(ahi.X + gap, ahi.Y + gap));

        // Plate outline seen along the crossing axis: thin strips left at an edge are opened.
        var seen = outline.Select(p => frame.To(Vec.Add(p, Vec.Scale(axis, -Vec.Dot(Vec.Sub(p, at), axis))))).ToList();
        var (olo, ohi) = PlateMath.Bounds(opening);
        var min = opening.Min(p => PlateMath.EdgeDistance(p, seen));
        var openEdge = false;
        if (min < ligament)
        {
            openEdge = true;
            // Directions in which the strip is too thin: carry the opening past the plate there.
            var (slo, shi) = PlateMath.Bounds(seen);
            double Strip(P2 from, double dx, double dy)
            {
                var far = double.MaxValue;
                for (var i = 0; i < seen.Count; i++)
                {
                    var a = seen[i];
                    var b = seen[(i + 1) % seen.Count];
                    double ex = b.X - a.X, ey = b.Y - a.Y, den = dx * ey - dy * ex;
                    if (Math.Abs(den) < 1e-9) continue;
                    double t = ((a.X - from.X) * ey - (a.Y - from.Y) * ex) / den, u = ((a.X - from.X) * dy - (a.Y - from.Y) * dx) / den;
                    if (t > -1e-6 && u >= -1e-6 && u <= 1 + 1e-6) far = Math.Min(far, t);
                }
                return far == double.MaxValue ? 0 : far;
            }
            double mx = (olo.X + ohi.X) / 2, my = (olo.Y + ohi.Y) / 2;
            double left = Strip(new P2(mx, my), -1, 0) - (mx - olo.X), right = Strip(new P2(mx, my), 1, 0) - (ohi.X - mx),
                down = Strip(new P2(mx, my), 0, -1) - (my - olo.Y), upper = Strip(new P2(mx, my), 0, 1) - (ohi.Y - my);
            var least = new[] { left, right, down, upper }.Min();
            var lo = olo;
            var hi = ohi;
            if (left < ligament && left <= least + 1) lo.X = slo.X - 50;
            else if (right < ligament && right <= least + 1) hi.X = shi.X + 50;
            else if (down < ligament && down <= least + 1) lo.Y = slo.Y - 50;
            else if (upper < ligament && upper <= least + 1) hi.Y = shi.Y + 50;
            else openEdge = false;
            if (openEdge)
            {
                opening = PlateMath.Rect(lo, hi);
                box = true;
                r.Warnings.Add("Il ne resterait que " + Math.Round(least) + " mm de matière au bord : grugeage ouvert de ce côté.");
            }
            else r.Warnings.Add("Il reste seulement " + Math.Round(min) + " mm de matière à un angle de l'ouverture.");
        }
        var span = opening.Max(p => Math.Sqrt(p.X * p.X + p.Y * p.Y));
        var body = 2 * (reach + span * Math.Sqrt(Math.Max(0, 1 - cos * cos)) / cos + 10);
        r.Plan.Origin = "mcp:notch_around";
        r.Plan.Cuts.Add(new JointCut { Target = plateGuid, ThicknessMm = Math.Ceiling(body), Contour = opening.Select(p => Vec.Round(frame.From(p), 3)).ToList() });
        var (flo, fhi) = PlateMath.Bounds(opening);
        r.Summary.Add((box ? "Ouverture rectangulaire " : "Ouverture à la forme du profil ") + Math.Round(fhi.X - flo.X) + " x " + Math.Round(fhi.Y - flo.Y) + " mm dans " + plateName +
                      " autour de " + crossingName + ", jeu " + gap + " mm" + (openEdge ? ", ouverte au bord du plat" : ""));
        r.Figures["plateThicknessMm"] = Math.Round(thickness, 1);
        r.Figures["crossingAngleDeg"] = Math.Round(Math.Acos(Math.Min(1, cos)) * 180 / Math.PI, 1);
        r.Figures["gapMm"] = gap;
        return r;
    }

    /// <summary>Where a centerline goes through the plane (nearest to the plate), and its direction there.</summary>
    private static (Point3D At, Point3D Direction)? Crossing(PartCurveGeometry g, Point3D n, double level, List<Point3D> outline)
    {
        var centre = Vec.Scale(outline.Aggregate(new Point3D(), Vec.Add), 1.0 / outline.Count);
        (Point3D, Point3D)? best = null;
        var dist = double.MaxValue;
        foreach (var s in g.Segments)
        {
            const int steps = 64;
            Point3D? before = null;
            for (var i = 0; i <= steps; i++)
            {
                // A little past the ends: a part stopping in the plate still crosses it.
                var p = CurveSplit.PointAt(s, i / (double)steps);
                if (before != null)
                {
                    double da = Vec.Dot(before, n) - level, db = Vec.Dot(p, n) - level;
                    if ((da > 0) != (db > 0))
                    {
                        var at = Vec.Add(before, Vec.Scale(Vec.Sub(p, before), da / (da - db)));
                        var d = Vec.Distance(at, centre);
                        var dir = Vec.Unit(Vec.Sub(p, before));
                        if (dir != null && d < dist) { dist = d; best = (at, dir); }
                    }
                }
                before = p;
            }
        }
        return best;
    }
}
